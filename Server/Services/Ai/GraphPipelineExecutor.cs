using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Server.Data;
using Server.Hubs;
using Server.Models;
using Server.Services.Ai.Handlers;
using Server.Services.Instagram;
using Server.Services.ProviderAccounts;
using Server.Services.Usage;
using Server.Services.Telegram;

namespace Server.Services.Ai;

/// <summary>
/// Executes project modules as a dependency graph. Nodes become runnable when all
/// connected input ports have received data.
/// </summary>
public class GraphPipelineExecutor : IPipelineExecutor
{
    private readonly IReadOnlyDictionary<string, IModuleHandler> _handlers;
    private readonly IExecutionLogger _baseLogger;
    private readonly CoreDbContext _coreDb;
    private readonly ITenantDbContextFactory _tenantFactory;
    private readonly TelegramService _telegram;
    private readonly BufferService _buffer;
    private readonly BufferImagePoolService _bufferPool;
    private readonly IConfiguration _configuration;
    private readonly IAiProviderRegistry _registry;
    private readonly ProviderAccountService _accounts;
    private readonly string _mediaRoot;
    private IExecutionLogger _logger;

    private static readonly JsonSerializerOptions JsonOptions = AiJson.Compact;

    public GraphPipelineExecutor(
        IEnumerable<IModuleHandler> handlers,
        IExecutionLogger logger,
        CoreDbContext coreDb,
        ITenantDbContextFactory tenantFactory,
        TelegramService telegram,
        BufferService buffer,
        BufferImagePoolService bufferPool,
        IConfiguration configuration,
        IWebHostEnvironment env,
        IAiProviderRegistry registry,
        ProviderAccountService accounts)
    {
        _accounts = accounts;
        _handlers = handlers.ToDictionary(h => h.ModuleType, StringComparer.OrdinalIgnoreCase);
        _baseLogger = logger;
        _logger = logger;
        _coreDb = coreDb;
        _tenantFactory = tenantFactory;
        _telegram = telegram;
        _buffer = buffer;
        _bufferPool = bufferPool;
        _configuration = configuration;
        _registry = registry;
        _mediaRoot = Path.Combine(env.ContentRootPath, "GeneratedMedia");
    }

    private string ResolveWorkspacePath(string storedPath) =>
        Path.IsPathRooted(storedPath) ? storedPath : Path.Combine(_mediaRoot, storedPath);

    public async Task<ProjectExecution> ExecuteAsync(
        Guid projectId,
        string? userInput,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default,
        bool useHistory = true,
        IReadOnlyDictionary<string, string>? variableValues = null,
        IReadOnlyList<ProducedFile>? inputFiles = null,
        string? outputContract = null)
    {
        _logger = _baseLogger.WithTenant(_tenantFactory, tenantDbName);

        var project = await LoadProjectAsync(projectId, db, ct);
        if (project.ProjectModules.Count == 0)
            throw new InvalidOperationException("El proyecto no tiene modulos asignados");

        var startModules = project.ProjectModules.Count(pm => pm.IsActive && pm.AiModule.ModuleType == "Start");
        if (startModules == 0)
            throw new InvalidOperationException("El pipeline necesita un modulo de Inicio. Anadelo desde el editor.");
        if (startModules > 1)
            throw new InvalidOperationException("El pipeline solo puede tener un modulo de Inicio.");

        // Las variables del pipeline ("tematica", "keyword"...) se fijan aqui, una
        // sola vez: se guardan en la ejecucion para que reintentos y reanudaciones
        // usen exactamente los mismos valores.
        var variables = await LoadVariablesAsync(db, projectId, variableValues, ct);

        var executionId = Guid.NewGuid();
        var relativeWorkspace = Path.Combine(tenantDbName, projectId.ToString(), executionId.ToString());
        var workspacePath = Path.Combine(_mediaRoot, relativeWorkspace);
        Directory.CreateDirectory(workspacePath);

        var execution = new ProjectExecution
        {
            Id = executionId,
            ProjectId = projectId,
            Status = "Running",
            WorkspacePath = relativeWorkspace,
            CreatedAt = DateTime.UtcNow,
            UserInput = userInput,
            VariablesJson = ExecutionVariables.Serialize(variables.Values),
        };

        db.ProjectExecutions.Add(execution);
        await db.SaveChangesAsync(ct);

        var connections = await LoadConnectionsAsync(projectId, db, ct);
        var modules = project.ProjectModules.Where(pm => pm.IsActive).ToList();
        var graph = BuildGraph(projectId, execution, userInput, modules, connections);
        graph.InputFiles = inputFiles ?? [];
        graph.OutputContract = outputContract;
        variables.ApplyTo(graph);
        await LogVariablesAsync(projectId, executionId, variables);
        await LoadRulesIntoGraphAsync(db, graph, ct);
        graph.ActiveLearningsJson = await LoadActiveLearningsAsync(db, graph.ProjectId, ct);
        graph.MarkInitialReadyNodes();
        var previousSummaryContext = useHistory
            ? await BuildPreviousSummaryContextAsync(db, projectId, executionId, ct)
            : null;

        if (previousSummaryContext is not null)
        {
            await _logger.LogAsync(projectId, executionId, "info",
                $"[No repetir tematicas] Resumen de ejecuciones anteriores enviado al modelo:\n{previousSummaryContext}");
        }
        else if (!useHistory)
        {
            await _logger.LogAsync(projectId, executionId, "info",
                "[No repetir tematicas] Desactivado: se omite el historial de ejecuciones anteriores.");
        }
        else
        {
            await _logger.LogAsync(projectId, executionId, "info",
                "[No repetir tematicas] Activado pero no hay ejecuciones anteriores completadas con resumen.");
        }

        await _logger.LogAsync(projectId, executionId, "info",
            $"Iniciando grafo con {graph.Nodes.Count} modulo(s)");

        var filePaths = new Dictionary<Guid, string>();
        await RunGraphAsync(graph, project, execution, db, tenantDbName, workspacePath, previousSummaryContext, filePaths, ct);

        return execution;
    }

    public async Task<ProjectExecution> RetryFromModuleAsync(
        Guid executionId,
        Guid moduleId,
        string? comment,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default)
    {
        _logger = _baseLogger.WithTenant(_tenantFactory, tenantDbName);

        var execution = await LoadExecutionAsync(executionId, db, ct);
        var project = await LoadProjectAsync(execution.ProjectId, db, ct);
        var modules = project.ProjectModules.Where(pm => pm.IsActive).ToList();
        var target = modules.FirstOrDefault(pm => pm.Id == moduleId)
            ?? throw new InvalidOperationException("Modulo no encontrado para reintento");

        var connections = await LoadConnectionsAsync(project.Id, db, ct);
        var graph = BuildGraph(project.Id, execution, execution.UserInput, modules, connections);
        var retryVariables = await LoadVariablesAsync(
            db, project.Id, ExecutionVariables.Parse(execution.VariablesJson), ct);
        retryVariables.ApplyTo(graph);
        await LoadRulesIntoGraphAsync(db, graph, ct);
        graph.ActiveLearningsJson = await LoadActiveLearningsAsync(db, graph.ProjectId, ct);
        var workspacePath = ResolveWorkspacePath(execution.WorkspacePath);
        Directory.CreateDirectory(workspacePath);

        var oldSteps = await db.StepExecutions
            .Include(s => s.Files)
            .Where(s => s.ExecutionId == executionId)
            .ToListAsync(ct);

        var affectedModuleIds = graph.GetDownstreamNodes(target.Id);
        affectedModuleIds.Add(target.Id);
        var stepsToRemove = oldSteps.Where(s => affectedModuleIds.Contains(s.ProjectModuleId)).ToList();
        foreach (var step in stepsToRemove)
        {
            db.ExecutionFiles.RemoveRange(step.Files);
            db.StepExecutions.Remove(step);
        }

        execution.Status = "Running";
        execution.CompletedAt = null;
        execution.PausedAtModuleId = null;
        execution.PausedStepData = null;
        await db.SaveChangesAsync(ct);

        var filePaths = await LoadExecutionFilePathsAsync(executionId, db, ct);
        foreach (var step in oldSteps.Except(stepsToRemove).Where(s => s.Status == "Completed"))
            RestoreCompletedStep(graph, step);
        graph.RefreshReadyNodes();

        await _logger.LogAsync(project.Id, executionId, "info",
            $"Reintentando desde modulo {target.StepName ?? target.AiModule.Name}", target.Id, target.StepName ?? target.AiModule.Name);

        var previousSummaryContext = await BuildPreviousSummaryContextAsync(db, project.Id, executionId, ct);
        if (!string.IsNullOrWhiteSpace(comment))
            previousSummaryContext = $"{previousSummaryContext}\nComentario de reintento: {comment}".Trim();

        await RunGraphAsync(graph, project, execution, db, tenantDbName, workspacePath, previousSummaryContext, filePaths, ct);
        return execution;
    }

    public Task<ProjectExecution> ResumeFromInteractionAsync(
        Guid executionId,
        string responseText,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default) =>
        ResumeInteractionInternalAsync(executionId, responseText, db, tenantDbName, ct);

    private async Task<ProjectExecution> ResumeInteractionInternalAsync(
        Guid executionId,
        string responseText,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct)
    {
        _logger = _baseLogger.WithTenant(_tenantFactory, tenantDbName);

        var (execution, project, graph, workspacePath, filePaths, state) =
            await RebuildPausedGraphAsync(executionId, db, ct);

        var node = ResolvePausedInteractionNode(graph, state);
        if (node is null)
            throw new InvalidOperationException("Modulo pausado no encontrado");

        await _logger.LogAsync(project.Id, executionId, "info",
            $"[Telegram] Respuesta recibida: {Truncate(responseText, 200)}; reanudando",
            node.ModuleId, node.ProjectModule.StepName ?? node.AiModule.Name);

        var step = await GetPausedStepAsync(executionId, node.ModuleId, db, ct);
        var pausedOutput = node.Output;
        var output = new StepOutput
        {
            Type = "text",
            Content = responseText,
            Summary = "Respuesta recibida del usuario",
            Files = pausedOutput?.Files ?? [],
            Items = [new OutputItem { Content = responseText, Label = "respuesta" }],
        };
        if (!string.IsNullOrWhiteSpace(pausedOutput?.Content))
            output.Metadata["reviewMessage"] = pausedOutput.Content;
        output.Metadata["userResponse"] = responseText;

        node.Output = output;
        node.Status = NodeStatus.Completed;
        if (step is not null)
        {
            step.Status = "Completed";
            step.OutputData = JsonSerializer.Serialize(output, JsonOptions);
            step.CompletedAt = DateTime.UtcNow;
        }

        graph.CompleteNodeAndPrepareDownstream(node);
        execution.Status = "Running";
        execution.PausedAtModuleId = null;
        execution.PausedStepData = null;
        await db.SaveChangesAsync(ct);

        var previousSummaryContext = await BuildPreviousSummaryContextAsync(db, project.Id, executionId, ct);
        await RunGraphAsync(graph, project, execution, db, tenantDbName, workspacePath, previousSummaryContext, filePaths, ct);
        return execution;
    }

    private static ModuleNode? ResolvePausedInteractionNode(
        ExecutionGraph graph,
        PausedGraphState state)
    {
        if (graph.Nodes.TryGetValue(state.PausedModuleId, out var stateNode)
            && stateNode.Status == NodeStatus.Paused)
            return stateNode;

        return graph.Nodes.Values.FirstOrDefault(n =>
            n.Status == NodeStatus.Paused && n.ModuleType == "Interaction");
    }

    public async Task<ProjectExecution> ResumeFromCheckpointAsync(
        Guid executionId,
        bool approved,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default)
    {
        _logger = _baseLogger.WithTenant(_tenantFactory, tenantDbName);

        var (execution, project, graph, workspacePath, filePaths, state) =
            await RebuildPausedGraphAsync(executionId, db, ct);

        if (!graph.Nodes.TryGetValue(state.PausedModuleId, out var node))
            throw new InvalidOperationException("Modulo pausado no encontrado");

        var step = await GetPausedStepAsync(executionId, node.ModuleId, db, ct);
        if (!approved)
        {
            node.Status = NodeStatus.Failed;
            execution.Status = "Cancelled";
            execution.CompletedAt = DateTime.UtcNow;
            execution.PausedAtModuleId = null;
            execution.PausedStepData = null;
            if (step is not null)
            {
                step.Status = "Cancelled";
                step.CompletedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            return execution;
        }

        if (node.Output is null && step?.OutputData is not null)
            node.Output = JsonSerializer.Deserialize<StepOutput>(step.OutputData, JsonOptions);

        node.Status = NodeStatus.Completed;
        if (step is not null)
        {
            step.Status = "Completed";
            step.CompletedAt = DateTime.UtcNow;
        }

        graph.CompleteNodeAndPrepareDownstream(node);
        execution.Status = "Running";
        execution.PausedAtModuleId = null;
        execution.PausedStepData = null;
        await db.SaveChangesAsync(ct);

        var previousSummaryContext = await BuildPreviousSummaryContextAsync(db, project.Id, executionId, ct);
        await RunGraphAsync(graph, project, execution, db, tenantDbName, workspacePath, previousSummaryContext, filePaths, ct);
        return execution;
    }

    public async Task<ProjectExecution> ResumeFromOrchestratorAsync(
        Guid executionId,
        bool approved,
        string? comment,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default)
    {
        var execution = await LoadExecutionAsync(executionId, db, ct);
        if (!approved)
        {
            execution.Status = "Cancelled";
            execution.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return execution;
    }

    public async Task<ProjectExecution> AbortFromInteractionAsync(
        Guid executionId,
        UserDbContext db,
        string tenantDbName)
    {
        _logger = _baseLogger.WithTenant(_tenantFactory, tenantDbName);

        var execution = await db.ProjectExecutions
            .Include(e => e.StepExecutions)
            .FirstOrDefaultAsync(e => e.Id == executionId)
            ?? throw new InvalidOperationException("Ejecucion no encontrada");

        execution.Status = "Cancelled";
        execution.CompletedAt = DateTime.UtcNow;
        execution.PausedAtModuleId = null;
        execution.PausedStepData = null;

        foreach (var step in execution.StepExecutions.Where(s => s.Status.StartsWith("Waiting")))
        {
            step.Status = "Cancelled";
            step.CompletedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync();
        await _logger.LogAsync(execution.ProjectId, execution.Id, "warning",
            "Pipeline abortado por el usuario");

        var abortedProject = await db.Projects
            .Include(p => p.TelegramConnection)
            .FirstOrDefaultAsync(p => p.Id == execution.ProjectId);
        if (abortedProject is not null)
            await CloseExecutionThreadAsync(abortedProject, execution.Id);

        return execution;
    }

    public async Task SendNextQueuedInteractionAsync(Guid executionId, string chatId)
    {
        var nextQueued = await _coreDb.TelegramCorrelations
            .Where(c => !c.IsResolved && c.ExecutionId == executionId && c.State == "queued")
            .OrderBy(c => c.CreatedAt)
            .FirstOrDefaultAsync();

        if (nextQueued?.QueuedMessageData is null) return;

        var queuedMessageData = nextQueued.QueuedMessageData;
        var sendContext = await GetTelegramSendContextForCorrelationAsync(nextQueued);
        if (sendContext.Config is null || sendContext.WorkspacePath is null) return;

        var data = JsonSerializer.Deserialize<JsonElement>(queuedMessageData);
        var message = data.TryGetProperty("message", out var msg) ? msg.GetString() ?? "" : "";
        var mediaFiles = data.TryGetProperty("mediaFiles", out var media)
            ? media.Deserialize<List<OutputFile>>(JsonOptions) ?? []
            : [];

        nextQueued.State = "waiting";
        await _coreDb.SaveChangesAsync();

        try
        {
            var previousParts = new List<long>();
            var sentMessageId = await _telegram.SendTextMessageWithOptionsAsync(
                sendContext.Config,
                DecorateInteractionMessage(nextQueued, message),
                ControlOptions(nextQueued.Token),
                previousParts);
            nextQueued.SetPreviousParts(previousParts);
            await SendMediaToTelegramAsync(sendContext.Config, mediaFiles, sendContext.WorkspacePath, sendContext.FilePaths);
            nextQueued.BotMessageId = sentMessageId;
            nextQueued.QueuedMessageData = null;
            await _coreDb.SaveChangesAsync();
        }
        catch
        {
            nextQueued.State = "queued";
            nextQueued.QueuedMessageData = queuedMessageData;
            await _coreDb.SaveChangesAsync();
            throw;
        }
    }

    public async Task CancelQueuedInteractionsAsync(Guid executionId)
    {
        var queued = await _coreDb.TelegramCorrelations
            .Where(c => !c.IsResolved && c.ExecutionId == executionId && c.State == "queued")
            .ToListAsync();

        foreach (var c in queued)
        {
            c.IsResolved = true;
            c.State = "cancelled";
        }

        if (queued.Count > 0)
            await _coreDb.SaveChangesAsync();
    }

    public async Task<PausedOutputInfo?> GetPausedOutputInfoAsync(
        Guid executionId,
        UserDbContext db,
        CancellationToken ct = default)
    {
        var execution = await db.ProjectExecutions.FirstOrDefaultAsync(e => e.Id == executionId, ct);
        if (execution is null || string.IsNullOrWhiteSpace(execution.PausedStepData))
            return null;

        PausedGraphState? state;
        try { state = JsonSerializer.Deserialize<PausedGraphState>(execution.PausedStepData, JsonOptions); }
        catch { return null; }
        if (state is null) return null;

        if (!state.CompletedOutputs.TryGetValue(state.PausedModuleId.ToString(), out var outputJson))
            return null;

        StepOutput? output;
        try { output = JsonSerializer.Deserialize<StepOutput>(outputJson, JsonOptions); }
        catch { return null; }
        if (output is null) return null;

        var imageCount = output.Files.Count(f =>
            !string.IsNullOrEmpty(f.ContentType) && f.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));

        return new PausedOutputInfo
        {
            OutputKind = imageCount > 0 ? "image" : "text",
            TextContent = output.Content,
            ImageFileCount = imageCount,
        };
    }

    public async Task<EditOutputResult> EditPausedOutputAsync(
        Guid executionId,
        string providerType,
        string modelName,
        string editPrompt,
        UserDbContext db,
        string tenantDbName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(editPrompt))
            return new EditOutputResult { Success = false, Error = "Prompt de edicion vacio" };
        if (string.IsNullOrWhiteSpace(providerType))
            return new EditOutputResult { Success = false, Error = "Proveedor no especificado" };
        if (string.IsNullOrWhiteSpace(modelName))
            return new EditOutputResult { Success = false, Error = "Modelo no especificado" };

        var execution = await db.ProjectExecutions.FirstOrDefaultAsync(e => e.Id == executionId, ct);
        if (execution is null)
            return new EditOutputResult { Success = false, Error = "Ejecucion no encontrada" };
        if (string.IsNullOrWhiteSpace(execution.PausedStepData))
            return new EditOutputResult { Success = false, Error = "La ejecucion no esta pausada" };

        PausedGraphState? state;
        try { state = JsonSerializer.Deserialize<PausedGraphState>(execution.PausedStepData, JsonOptions); }
        catch { return new EditOutputResult { Success = false, Error = "Estado pausado invalido" }; }
        if (state is null)
            return new EditOutputResult { Success = false, Error = "Estado pausado invalido" };

        if (!state.CompletedOutputs.TryGetValue(state.PausedModuleId.ToString(), out var outputJson))
            return new EditOutputResult { Success = false, Error = "Sin output pausado para editar" };

        StepOutput? pausedOutput;
        try { pausedOutput = JsonSerializer.Deserialize<StepOutput>(outputJson, JsonOptions); }
        catch { return new EditOutputResult { Success = false, Error = "Output pausado corrupto" }; }
        if (pausedOutput is null)
            return new EditOutputResult { Success = false, Error = "Output pausado vacio" };

        // Look up the catalog entry to know which ModuleType this model supports
        // (Image vs Text). The provider name in the catalog is canonical so we
        // rely on it for the registry lookup too.
        var catalogModel = ModelCatalog.AllModels.FirstOrDefault(m =>
            string.Equals(m.Provider, providerType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Id, modelName, StringComparison.OrdinalIgnoreCase));
        if (catalogModel is null)
            return new EditOutputResult { Success = false, Error = $"Modelo '{modelName}' no encontrado en el catalogo de {providerType}" };

        var apiKeyRow = await db.ApiKeys.FirstOrDefaultAsync(k => k.ProviderType == providerType, ct);
        if (apiKeyRow is null || string.IsNullOrWhiteSpace(apiKeyRow.EncryptedKey))
            return new EditOutputResult { Success = false, Error = $"No hay API Key configurada para {providerType}" };
        var apiKey = apiKeyRow.EncryptedKey;

        var imageFiles = pausedOutput.Files
            .Where(f => !string.IsNullOrEmpty(f.ContentType) && f.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var moduleType = catalogModel.Types.Contains("Image", StringComparer.OrdinalIgnoreCase) ? "Image" : "Text";
        var isImageEdit = string.Equals(moduleType, "Image", StringComparison.OrdinalIgnoreCase) && imageFiles.Count > 0;

        var workspacePath = ResolveWorkspacePath(execution.WorkspacePath);
        var filePaths = await LoadExecutionFilePathsAsync(executionId, db, ct);

        var inputBytes = new List<byte[]>();
        if (isImageEdit)
        {
            foreach (var img in imageFiles)
            {
                var path = ResolveMediaPath(img, workspacePath, filePaths);
                if (path is not null && File.Exists(path))
                    inputBytes.Add(await File.ReadAllBytesAsync(path, ct));
            }
            if (inputBytes.Count == 0)
                return new EditOutputResult { Success = false, Error = "No se encontraron las imagenes originales en disco" };
        }

        var provider = _registry.GetProvider(providerType);
        if (provider is null)
            return new EditOutputResult { Success = false, Error = $"Proveedor '{providerType}' no disponible" };

        var promptForModel = isImageEdit
            ? editPrompt
            : $"Texto original:\n{pausedOutput.Content ?? ""}\n\nInstrucciones de edicion:\n{editPrompt}";

        var aiContext = new AiExecutionContext
        {
            ModuleType = moduleType,
            ModelName = modelName,
            ApiKey = apiKey,
            Input = promptForModel,
            Configuration = new Dictionary<string, object>(),
            InputFiles = isImageEdit ? inputBytes : null,
        };

        using var usage = AiUsageScope.Begin(tenantDbName, AiUsageSource.Pipeline, execution.ProjectId, executionId);
        AiResult result;
        try { result = await provider.ExecuteAsync(aiContext); }
        catch (Exception ex) { return new EditOutputResult { Success = false, Error = $"Error ejecutando modelo: {ex.Message}" }; }

        if (!result.Success)
            return new EditOutputResult { Success = false, Error = result.Error ?? "El modelo devolvio un error" };

        var editResult = new EditOutputResult { Success = true };
        if (isImageEdit)
        {
            var contentType = string.IsNullOrEmpty(result.ContentType) ? "image/png" : result.ContentType;
            var ext = contentType switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => ".jpg",
            };
            var produced = new List<byte[]>();
            if (result.FileOutput is { Length: > 0 }) produced.Add(result.FileOutput);
            if (result.AdditionalFiles is { Count: > 0 }) produced.AddRange(result.AdditionalFiles.Where(b => b.Length > 0));
            for (var i = 0; i < produced.Count; i++)
            {
                editResult.Files.Add(new EditOutputFile
                {
                    Data = produced[i],
                    FileName = produced.Count > 1 ? $"edit_{i + 1}{ext}" : $"edit{ext}",
                    ContentType = contentType,
                });
            }
            if (editResult.Files.Count == 0)
                return new EditOutputResult { Success = false, Error = "El modelo no devolvio imagenes" };

            // Persist edited images so the next edit iterates over the latest version
            // instead of the original output captured when the pipeline paused.
            await PersistEditedImagesIntoPausedStateAsync(
                execution, state, pausedOutput, editResult.Files, db, ct);
        }
        else
        {
            editResult.TextResponse = result.TextOutput ?? "";

            // Persist edited text so the next edit iterates over the latest version.
            await PersistEditedTextIntoPausedStateAsync(
                execution, state, pausedOutput, editResult.TextResponse, db, ct);
        }

        return editResult;
    }

    private async Task PersistEditedImagesIntoPausedStateAsync(
        ProjectExecution execution,
        PausedGraphState state,
        StepOutput pausedOutput,
        List<EditOutputFile> editedFiles,
        UserDbContext db,
        CancellationToken ct)
    {
        var workspacePath = ResolveWorkspacePath(execution.WorkspacePath);
        var pausedStep = await db.StepExecutions
            .FirstOrDefaultAsync(s => s.ExecutionId == execution.Id && s.ProjectModuleId == state.PausedModuleId, ct);
        if (pausedStep is null) return;

        var stepDirName = $"module_{state.PausedModuleId:N}_edits";
        var stepDir = Path.Combine(workspacePath, stepDirName);
        Directory.CreateDirectory(stepDir);

        var newOutputFiles = new List<OutputFile>();
        foreach (var ef in editedFiles)
        {
            var storedName = GetUniqueFileName(stepDir, ef.FileName);
            var diskPath = Path.Combine(stepDir, storedName);
            await File.WriteAllBytesAsync(diskPath, ef.Data, ct);

            var execFile = new ExecutionFile
            {
                Id = Guid.NewGuid(),
                StepExecutionId = pausedStep.Id,
                FileName = storedName,
                ContentType = ef.ContentType,
                FilePath = Path.Combine(stepDirName, storedName),
                Direction = "Output",
                FileSize = ef.Data.LongLength,
                CreatedAt = DateTime.UtcNow,
            };
            db.ExecutionFiles.Add(execFile);

            newOutputFiles.Add(new OutputFile
            {
                FileId = execFile.Id,
                FileName = storedName,
                ContentType = ef.ContentType,
                FileSize = ef.Data.LongLength,
            });
        }

        // Replace the paused output's image files so subsequent edits and the resume
        // flow see the latest edited version. Non-image files (if any) are preserved.
        var preserved = pausedOutput.Files
            .Where(f => string.IsNullOrEmpty(f.ContentType) || !f.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        pausedOutput.Files = preserved.Concat(newOutputFiles).ToList();
        pausedOutput.Metadata["lastEdit"] = DateTime.UtcNow.ToString("O");

        await UpdatePausedOutputAsync(execution, state, pausedOutput, pausedStep, db, ct);
    }

    private async Task PersistEditedTextIntoPausedStateAsync(
        ProjectExecution execution,
        PausedGraphState state,
        StepOutput pausedOutput,
        string editedText,
        UserDbContext db,
        CancellationToken ct)
    {
        var pausedStep = await db.StepExecutions
            .FirstOrDefaultAsync(s => s.ExecutionId == execution.Id && s.ProjectModuleId == state.PausedModuleId, ct);
        if (pausedStep is null) return;

        pausedOutput.Content = editedText;
        pausedOutput.Metadata["lastEdit"] = DateTime.UtcNow.ToString("O");

        await UpdatePausedOutputAsync(execution, state, pausedOutput, pausedStep, db, ct);
    }

    private static async Task UpdatePausedOutputAsync(
        ProjectExecution execution,
        PausedGraphState state,
        StepOutput pausedOutput,
        StepExecution pausedStep,
        UserDbContext db,
        CancellationToken ct)
    {
        var serializedOutput = JsonSerializer.Serialize(pausedOutput, JsonOptions);
        state.CompletedOutputs[state.PausedModuleId.ToString()] = serializedOutput;
        execution.PausedStepData = JsonSerializer.Serialize(state, JsonOptions);
        pausedStep.OutputData = serializedOutput;
        await db.SaveChangesAsync(ct);
    }

    private async Task RunGraphAsync(
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        string tenantDbName,
        string workspacePath,
        string? previousSummaryContext,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        // Single choke point for cancellation: every entry point (Execute, Retry,
        // Resume*) funnels through here, so marking the execution as Cancelled in one
        // place guarantees the row never lingers as "Running" in the UI/history when the
        // user aborts a run.
        try
        {
            await RunGraphCoreAsync(graph, project, execution, db, tenantDbName,
                workspacePath, previousSummaryContext, filePaths, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await MarkExecutionCancelledAsync(execution, db);
            throw;
        }
    }

    private async Task MarkExecutionCancelledAsync(ProjectExecution execution, UserDbContext db)
    {
        // The ambient token is already cancelled, so persist with CancellationToken.None.
        execution.Status = "Cancelled";
        execution.CompletedAt = DateTime.UtcNow;
        try
        {
            var runningSteps = await db.StepExecutions
                .Where(s => s.ExecutionId == execution.Id && s.Status == "Running")
                .ToListAsync(CancellationToken.None);
            foreach (var step in runningSteps)
            {
                step.Status = "Cancelled";
                step.CompletedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(CancellationToken.None);
            await _logger.LogAsync(execution.ProjectId, execution.Id, "warning",
                "Ejecucion cancelada por el usuario");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Pipeline] No se pudo persistir el estado Cancelled de la ejecucion {execution.Id}: {ex.Message}");
        }
    }

    private async Task RunGraphCoreAsync(
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        string tenantDbName,
        string workspacePath,
        string? previousSummaryContext,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        var running = new Dictionary<Task<ModuleResult>, ModuleNode>();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // Ramas descartadas por un modulo condicional: sus modulos quedan
            // como Skipped antes de decidir si el grafo esta listo o bloqueado.
            var skippedAny = await SkipUnreachableNodesAsync(graph, project, execution, db, ct) > 0;

            foreach (var node in graph.GetReadyNodes())
            {
                var skipped = IsNodeSkipped(node, out var rawSkipValue);
                await _logger.LogAsync(project.Id, execution.Id, "info",
                    $"[SkipCheck] {node.ProjectModule.StepName ?? node.AiModule.Name}: skipped={skipped} raw='{rawSkipValue ?? "(null)"}'",
                    node.ModuleId,
                    node.ProjectModule.StepName ?? node.AiModule.Name);
                if (skipped)
                {
                    await HandleSkippedNodeAsync(node, graph, project, execution, db, ct);
                    skippedAny = true;
                    continue;
                }

                node.Status = NodeStatus.Running;
                node.StepExecution = await CreateStepExecutionAsync(node, execution, db, ct, graph.Variables);
                await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Running");
                await _logger.LogAsync(project.Id, execution.Id, "step-start",
                    $"{node.ProjectModule.StepName ?? node.AiModule.Name} ({node.AiModule.ProviderType}/{GetEffectiveModelName(node.ProjectModule)})",
                    node.ModuleId,
                    node.ProjectModule.StepName ?? node.AiModule.Name);

                if (IsSceneModule(node) && HasMeaningfulJsonPayload(node.StepExecution.InputData))
                {
                    await _logger.LogAsync(project.Id, execution.Id, "input",
                        FormatPayloadForLog(node.StepExecution.InputData),
                        node.ModuleId,
                        node.ProjectModule.StepName ?? node.AiModule.Name);
                }

                var task = ExecuteNodeAsync(node, graph, project, execution, tenantDbName, workspacePath,
                    previousSummaryContext, filePaths, ct);
                running[task] = node;
            }

            if (running.Count == 0)
            {
                // If we just skipped one or more nodes, downstream may have become
                // ready — re-evaluate before finalizing the graph.
                if (skippedAny) continue;
                await FinalizeGraphAsync(graph, project, execution, db, tenantDbName, workspacePath, filePaths, ct);
                return;
            }

            var completedTask = await Task.WhenAny(running.Keys);
            var completedNode = running[completedTask];
            running.Remove(completedTask);

            ModuleResult result;
            try
            {
                result = await completedTask;
            }
            catch (TransientProviderException ex)
            {
                await ReportAccountFailureAsync(completedNode, ex.Message, tenantDbName);
                throw; // propagate so the scheduler can reschedule
            }
            catch (OperationCanceledException)
            {
                completedNode.Status = NodeStatus.Failed;
                result = ModuleResult.Failed("Pipeline cancelado");
            }
            catch (Exception ex)
            {
                completedNode.Status = NodeStatus.Failed;
                result = ModuleResult.Failed(ex.Message);
            }

            await ProcessNodeResultAsync(completedNode, result, graph, project, execution,
                db, tenantDbName, workspacePath, filePaths, ct);
        }
    }

    private async Task<ModuleResult> ExecuteNodeAsync(
        ModuleNode node,
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        string tenantDbName,
        string workspacePath,
        string? previousSummaryContext,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        if (!_handlers.TryGetValue(node.ModuleType, out var handler))
            return ModuleResult.Failed($"No hay handler registrado para modulo '{node.ModuleType}'");

        var ctx = new ModuleExecutionContext
        {
            Node = node,
            Graph = graph,
            Execution = execution,
            Project = project,
            TenantDbName = tenantDbName,
            WorkspacePath = workspacePath,
            PublicBaseUrl = PublicMediaUrl.BaseUrl(_configuration),
            PreviousSummaryContext = previousSummaryContext,
            MandatoryRules = ModuleRules.MandatoryRulesFor(graph, node.AiModule.Id),
            SuppressedRuleKeys = ModuleRules.SuppressedFor(graph, node.AiModule.Id),
            Variables = graph.Variables,
            VariablesBlock = graph.VariablesBlock,
            VariableDefinitions = graph.VariableDefinitions,
            PastExecutionsLearning = LearningInjection.BuildBlock(
                graph.ActiveLearningsJson, node.AiModule.Name, node.ProjectModule.StepName),
            CancellationToken = ct,
            InputsByPort = node.InputPorts.ToDictionary(p => p.PortId, p => p.ReceivedData.ToList()),
            Config = ExecutionVariables.ApplyToConfig(
                MergeConfiguration(node.AiModule.Configuration, node.ProjectModule.Configuration),
                graph.Variables),
            ModuleFiles = node.ProjectModule.Files.Select(f => new ModuleFileInfo
            {
                Id = f.Id,
                FileName = f.FileName,
                ContentType = f.ContentType,
                FilePath = f.FilePath,
                FileSize = f.FileSize,
            }).ToList(),
            MediaRoot = _mediaRoot,
            ExecutionFilePaths = new Dictionary<Guid, string>(filePaths),
            Logger = _logger,
        };

        using var usage = AiUsageScope.Begin(tenantDbName, AiUsageSource.Pipeline, project.Id, execution.Id);

        // Cuerpo de un rectangulo de loop: el modulo se ejecuta una vez por parte.
        if (node.LoopFrame is { } frame)
            return await ExecuteLoopPartsAsync(handler, ctx, frame, ct);

        return await InvokeHandlerAsync(handler, ctx, previousSummaryContext, ct);
    }

    /// <summary>
    /// Ejecuta un modulo del cuerpo de un loop N veces, una por parte, con las
    /// entradas de cada vuelta cortadas por <see cref="LoopFrames.SliceInputs"/>, y
    /// junta los resultados. Las vueltas van una a una
    /// (<see cref="LoopFrames.MaxParallelParts"/>) y cada una tiene su propio limite
    /// de tiempo: ocho clips de video seguidos no caben en el de un modulo.
    /// </summary>
    private async Task<ModuleResult> ExecuteLoopPartsAsync(
        IModuleHandler handler, ModuleExecutionContext ctx, LoopFrames.FrameInfo frame, CancellationToken ct)
    {
        var parts = LoopFrames.PartsFor(frame);
        await ctx.LogInfoAsync(parts == 1
            ? "[Loop] Una sola parte: se ejecuta una vez"
            : $"[Loop] Se ejecuta {parts} veces, una por parte");

        var results = new ModuleResult[parts];
        using var gate = new SemaphoreSlim(LoopFrames.MaxParallelParts);

        var tasks = Enumerable.Range(0, parts).Select(async part =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var partCtx = ctx.WithInputs(LoopFrames.SliceInputs(ctx.InputsByPort, part, parts));
                if (parts > 1) await ctx.LogInfoAsync($"[Loop] Parte {part + 1}/{parts}");
                results[part] = await InvokeHandlerAsync(handler, partCtx, null, ct);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);
        return LoopFrames.MergeResults(results);
    }

    /// <summary>Llama al handler con el limite de tiempo de un modulo.</summary>
    private async Task<ModuleResult> InvokeHandlerAsync(
        IModuleHandler handler, ModuleExecutionContext ctx, string? previousSummaryContext, CancellationToken ct)
    {
        var node = ctx.Node;
        var project = ctx.Project;
        var execution = ctx.Execution;

        if (node.ModuleType == "Publish")
            return await ExecutePublishNodeAsync(ctx);

        // Un sub-proyecto ejecuta un pipeline entero: no se le aplica el timeout
        // de 10 min por modulo (cada modulo interno ya tiene el suyo). Solo respeta
        // la cancelacion del usuario, que se propaga por ct via ctx.CancellationToken.
        if (node.ModuleType == "SubProject")
            return await handler.ExecuteAsync(ctx);

        if (node.ModuleType == "Start")
        {
            var summaryMsg = string.IsNullOrWhiteSpace(previousSummaryContext)
                ? "(sin resumen de ejecuciones anteriores)"
                : previousSummaryContext;
            await _logger.LogAsync(project.Id, execution.Id, "debug",
                $"[Start] Resumen enviado al pipeline:\n{summaryMsg}",
                node.ModuleId,
                node.ProjectModule.StepName ?? node.AiModule.Name);
        }

        // Timeout de 10 minutos por módulo para evitar bloqueos indefinidos
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        ctx.CancellationToken = linkedCts.Token;

        try
        {
            var handlerTask = handler.ExecuteAsync(ctx);
            var completedTask = await Task.WhenAny(handlerTask, Task.Delay(Timeout.Infinite, linkedCts.Token));
            
            if (completedTask != handlerTask)
            {
                if (ct.IsCancellationRequested)
                    return ModuleResult.Failed("Ejecución cancelada por el usuario");
                return ModuleResult.Failed($"El módulo excedió el tiempo límite de 10 minutos");
            }

            return await handlerTask;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ModuleResult.Failed("Ejecución cancelada por el usuario");
        }
        catch (OperationCanceledException)
        {
            return ModuleResult.Failed($"El módulo excedió el tiempo límite de 10 minutos");
        }
    }

    private async Task<ModuleResult> ExecutePublishNodeAsync(ModuleExecutionContext ctx)
    {
        var node = ctx.Node;
        var stepName = node.ProjectModule.StepName ?? node.AiModule.Name;
        var projectId = ctx.Project.Id;
        var executionId = ctx.Execution.Id;

        var publishPlatform = PublishPlatform(ctx.GetConfig("provider", "instagram"));
        var platformLabel = publishPlatform switch
        {
            "tiktok" => "TikTok",
            "pinterest" => "Pinterest",
            "threads" => "Threads",
            _ => "Instagram"
        };
        var connection = publishPlatform switch
        {
            "tiktok" => ctx.Project.TikTokConnection,
            "pinterest" => ctx.Project.PinterestConnection,
            "threads" => ctx.Project.ThreadsConnection,
            _ => ctx.Project.InstagramConnection
        };

        if (connection is null)
            return ModuleResult.Failed($"Modulo {stepName}: El proyecto no tiene una conexion de {platformLabel} asignada");

        var bufferConfig = new BufferConfig
        {
            ApiKey = connection.ApiKey,
            ChannelId = connection.ChannelId,
        };

        if (string.IsNullOrWhiteSpace(bufferConfig.ApiKey))
            return ModuleResult.Failed($"Modulo {stepName}: API Key de Buffer no configurada");
        if (string.IsNullOrWhiteSpace(bufferConfig.ChannelId))
            return ModuleResult.Failed($"Modulo {stepName}: Channel ID de Buffer no configurado");

        var captionTemplate = ctx.GetConfig("caption", "{previous_output}");
        if (string.IsNullOrWhiteSpace(captionTemplate))
            captionTemplate = "{previous_output}";

        var captionSource = FindPublishCaptionSource(node);
        // Caption rule: only the upstream Title is ever published. If there is no
        // title (parser fallback, missing field, etc.) leave the caption empty —
        // never fall back to dumping Content/raw JSON (Instagram rejects >2196 chars).
        var titleForCaption = captionSource.Title ?? "";
        var caption = captionTemplate
            .Replace("{previous_output}", titleForCaption)
            .Replace("{step_number}", stepName)
            .Replace("{module_name}", stepName);

        var mediaSource = FindPublishMediaSource(node);
        // Use Buffer image pool for permanent, accessible URLs
        var classifiedMedia = await BuildClassifiedMediaAsync(ctx, mediaSource.Files, mediaSource.Output, useBufferPool: true);
        var hasImages = classifiedMedia.Any(m => m.Kind == MediaKind.Image);
        var hasVideos = classifiedMedia.Any(m => m.Kind == MediaKind.Video);

        var publishType = ctx.GetConfig("publishType", "post");
        if (string.IsNullOrWhiteSpace(publishType))
            publishType = "post";
        var originalPublishType = publishType;

        if (hasImages && !hasVideos && publishType == "reel")
        {
            publishType = "post";
            await _logger.LogAsync(projectId, executionId, "warning",
                "publishType cambiado de 'reel' a 'post' porque solo hay imagenes (reel requiere video)",
                node.ModuleId, stepName);
        }

        TikTokPublishOptions? tikTokOptions = publishPlatform == "tiktok"
            ? BuildTikTokOptions(ctx)
            : null;

        await LogPublishMediaDiagnosticsAsync(ctx, mediaSource, classifiedMedia, stepName);

        await _logger.LogAsync(projectId, executionId, "info",
            $"Publicando via Buffer ({platformLabel})... Caption: {Truncate(caption, 100)} | " +
            $"Media: {classifiedMedia.Count} ({classifiedMedia.Count(m => m.Kind == MediaKind.Image)} img, {classifiedMedia.Count(m => m.Kind == MediaKind.Video)} vid) | " +
            $"PublishType: {publishType}",
            node.ModuleId, stepName);

        // Log the actual URLs being sent to Buffer
        if (classifiedMedia.Any())
        {
            var urls = string.Join(", ", classifiedMedia.Select(m => m.Url));
            Console.WriteLine($"[BufferPublish] Sending {classifiedMedia.Count} media URLs to Buffer:");
            Console.WriteLine($"[BufferPublish] URLs: {urls}");
            await _logger.LogAsync(projectId, executionId, "info",
                $"URLs enviadas a Buffer: {urls}",
                node.ModuleId, stepName);
        }

        BufferPublishResult bufferResult;
        try
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            bufferResult = await _buffer.PublishAsync(
                bufferConfig,
                caption,
                classifiedMedia.Count > 0 ? classifiedMedia : null,
                publishType,
                publishPlatform,
                tikTokOptions,
                ctx.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _logger.LogAsync(projectId, executionId, "error",
                $"Error publicando via Buffer: {ex.Message}",
                node.ModuleId, stepName);
            return ModuleResult.Failed($"Error Buffer: {ex.Message}");
        }

        await _logger.LogAsync(projectId, executionId, "info",
            $"[Buffer API] Request:\n{bufferResult.RequestBody}",
            node.ModuleId, stepName);
        await _logger.LogAsync(projectId, executionId,
            bufferResult.IsSuccess ? "info" : "error",
            $"[Buffer API] Status: {bufferResult.StatusCode} | Response:\n{bufferResult.ResponseBody}",
            node.ModuleId, stepName);

        if (!bufferResult.IsSuccess)
        {
            await _logger.LogAsync(projectId, executionId, "error",
                $"Error publicando via Buffer: {bufferResult.Error}",
                node.ModuleId, stepName);
            await _accounts.ReportFailureAsync(
                ctx.TenantDbName, connection.Id, ProviderAccountChecker.Buffer, bufferResult.Error);
            return ModuleResult.Failed($"Error Buffer: {bufferResult.Error}");
        }

        var scheduleLine = "Programado (horario pendiente de confirmacion)";
        if (!string.IsNullOrEmpty(bufferResult.DueAt) &&
            DateTime.TryParse(bufferResult.DueAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dueDate))
        {
            scheduleLine = $"Programado para: {dueDate:dd/MM/yyyy HH:mm} UTC";
        }

        var outputText = $"Publicacion exitosa\nPost ID: {bufferResult.PostId}\n{scheduleLine}";
        var publishOutput = new StepOutput
        {
            Type = "text",
            Content = outputText,
            Summary = $"Publicado via Buffer ({platformLabel}) - {scheduleLine}",
            Items = [new OutputItem { Content = outputText, Label = $"buffer {publishPlatform} publish" }],
            Metadata = new Dictionary<string, object>
            {
                ["publishType"] = publishType,
                ["originalPublishType"] = originalPublishType,
                ["platform"] = publishPlatform,
                ["caption"] = caption,
                ["mediaCount"] = classifiedMedia.Count,
                ["imageCount"] = classifiedMedia.Count(m => m.Kind == MediaKind.Image),
                ["videoCount"] = classifiedMedia.Count(m => m.Kind == MediaKind.Video),
                ["bufferPostId"] = bufferResult.PostId,
                ["bufferDueAt"] = bufferResult.DueAt ?? "",
                ["bufferRequest"] = bufferResult.RequestBody,
                ["bufferResponse"] = bufferResult.ResponseBody,
                ["bufferStatusCode"] = bufferResult.StatusCode
            }
        };

        await _logger.LogAsync(projectId, executionId, "success",
            $"Publicado via Buffer ({platformLabel}, post {bufferResult.PostId}) - {scheduleLine}",
            node.ModuleId, stepName);

        return ModuleResult.Completed(publishOutput);
    }

    private sealed record PublishCaptionSource(string? Text, string? Title, ModuleNode? Node);
    private sealed record PublishMediaSource(List<OutputFile> Files, StepOutput? Output, ModuleNode? Node, string Source);

    private static PublishCaptionSource FindPublishCaptionSource(ModuleNode publishNode)
    {
        // Dedicated caption port takes priority and accepts any upstream (including Interaction).
        var captionPort = publishNode.InputPorts.FirstOrDefault(p => p.PortId == "input_caption");
        if (captionPort is not null && captionPort.ReceivedData.Count > 0)
        {
            var captionText = captionPort.ReceivedData
                .Select(d => d.TextContent ?? ExtractPublishText(d.FullOutput))
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && !IsControlResponse(t));
            if (!string.IsNullOrWhiteSpace(captionText))
                return new PublishCaptionSource(captionText, captionText, null);
        }

        foreach (var candidate in GetUpstreamCandidates(publishNode))
        {
            if (candidate.ModuleType == "Interaction" || candidate.Output is null)
                continue;

            var text = ExtractPublishText(candidate.Output);
            if (!string.IsNullOrWhiteSpace(candidate.Output.Title) || !string.IsNullOrWhiteSpace(text))
                return new PublishCaptionSource(text, candidate.Output.Title, candidate);
        }

        var directText = publishNode.InputPorts
            .Where(p => p.PortId != "input_caption")
            .SelectMany(p => p.ReceivedData)
            .Select(d => d.TextContent ?? ExtractPublishText(d.FullOutput))
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && !IsControlResponse(t));

        return new PublishCaptionSource(directText, null, null);
    }

    private static PublishMediaSource FindPublishMediaSource(ModuleNode publishNode)
    {
        var direct = CollectMediaFromPortData(
            publishNode.InputPorts.Where(p => p.PortId != "input_caption").SelectMany(p => p.ReceivedData),
            out var directOutput);
        if (direct.Count > 0)
            return new PublishMediaSource(direct, directOutput, null, "input_content");

        foreach (var candidate in GetUpstreamCandidates(publishNode))
        {
            if (candidate.Output is null)
                continue;

            var files = candidate.Output.Files
                .Where(IsPublishableMedia)
                .GroupBy(FileIdentity)
                .Select(g => g.First())
                .ToList();

            if (files.Count > 0)
                return new PublishMediaSource(files, candidate.Output, candidate, candidate.ModuleType);
        }

        return new PublishMediaSource([], null, null, "none");
    }

    private static List<ModuleNode> GetUpstreamCandidates(ModuleNode node)
    {
        var result = new List<ModuleNode>();
        var seen = new HashSet<Guid>();
        var queue = new Queue<ModuleNode>(
            node.InputPorts
                .SelectMany(p => p.Connections)
                .Select(c => c.SourceNode));

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current.ModuleId))
                continue;

            result.Add(current);

            foreach (var upstream in current.InputPorts
                         .SelectMany(p => p.Connections)
                         .Select(c => c.SourceNode))
            {
                queue.Enqueue(upstream);
            }
        }

        return result;
    }

    private static List<OutputFile> CollectMediaFromPortData(IEnumerable<PortData> data, out StepOutput? sourceOutput)
    {
        sourceOutput = null;
        var files = new List<OutputFile>();

        foreach (var item in data)
        {
            var itemFiles = item.Files ?? item.FullOutput?.Files;
            if (itemFiles is null || itemFiles.Count == 0)
                continue;

            sourceOutput ??= item.FullOutput;
            files.AddRange(itemFiles.Where(IsPublishableMedia));
        }

        return files
            .GroupBy(FileIdentity)
            .Select(g => g.First())
            .ToList();
    }

    private static string? ExtractPublishText(StepOutput? output)
    {
        if (output is null)
            return null;

        if (!string.IsNullOrWhiteSpace(output.Content) && !IsControlResponse(output.Content))
            return output.Content;

        var itemText = string.Join("\n", output.Items
            .Select(i => i.Content)
            .Where(t => !string.IsNullOrWhiteSpace(t) && !IsControlResponse(t)));
        if (!string.IsNullOrWhiteSpace(itemText))
            return itemText;

        return !string.IsNullOrWhiteSpace(output.Summary) && !IsControlResponse(output.Summary)
            ? output.Summary
            : null;
    }

    private static bool IsControlResponse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text.Trim();
        return normalized.Equals("continue", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("continuar", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("abort", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("abortar", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("restart", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("reiniciar", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPublishableMedia(OutputFile file) =>
        file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        || file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    private static string FileIdentity(OutputFile file) =>
        file.FileId != Guid.Empty
            ? file.FileId.ToString()
            : $"{file.ContentType}:{file.FileName}";

    private async Task<List<ClassifiedMedia>> BuildClassifiedMediaAsync(
        ModuleExecutionContext ctx,
        List<OutputFile> files,
        StepOutput? sourceOutput,
        bool useBufferPool = false)
    {
        var classified = new List<ClassifiedMedia>();
        var externalVideoUrl = GetMetadataString(sourceOutput, "videoUrl");

        foreach (var file in files)
        {
            var kind = file.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                ? MediaKind.Video
                : MediaKind.Image;

            string? publicUrl;

            // For Buffer publishing, use permanent pool URLs for images
            if (useBufferPool && kind == MediaKind.Image)
            {
                try
                {
                    // Read the image file
                    var filePath = ctx.ResolveOutputFilePath(file);
                    if (!File.Exists(filePath))
                    {
                        Console.WriteLine($"[BufferPool] WARNING: File not found for pooling: {file.FileName} at {filePath}");
                        continue;
                    }

                    var imageData = File.ReadAllBytes(filePath);
                    var (slot, url) = _bufferPool.AllocateSlot(
                        imageData,
                        file.FileName,
                        file.ContentType,
                        ctx.PublicBaseUrl);

                    publicUrl = url;

                    Console.WriteLine($"[BufferPool] ✓ Image allocated to slot {slot}: {file.FileName} → {url}");
                    await _logger.LogAsync(ctx.Project.Id, ctx.Execution.Id, "info",
                        $"[BufferPool] Image allocated to slot {slot}: {file.FileName} → {url}",
                        ctx.Node.ModuleId, ctx.Node.ProjectModule.StepName ?? ctx.Node.AiModule.Name);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BufferPool] ERROR: Failed to allocate image to pool: {ex.Message}");
                    await _logger.LogAsync(ctx.Project.Id, ctx.Execution.Id, "error",
                        $"[BufferPool] Error allocating image to pool: {ex.Message}. Falling back to standard URL.",
                        ctx.Node.ModuleId, ctx.Node.ProjectModule.StepName ?? ctx.Node.AiModule.Name);
                    
                    // Fallback to standard URL
                    publicUrl = ctx.GetPublicFileUrl(file);
                }
            }
            else
            {
                // For videos or non-Buffer publishing, use standard URLs
                publicUrl = kind == MediaKind.Video && !string.IsNullOrWhiteSpace(externalVideoUrl)
                    ? externalVideoUrl
                    : ctx.GetPublicFileUrl(file);
            }

            if (string.IsNullOrWhiteSpace(publicUrl))
                continue;

            classified.Add(new ClassifiedMedia { Url = publicUrl, Kind = kind });
        }

        return classified;
    }

    private static string? GetMetadataString(StepOutput? output, string key)
    {
        if (output?.Metadata.TryGetValue(key, out var value) != true)
            return null;

        if (value is JsonElement json)
            return json.ValueKind == JsonValueKind.String ? json.GetString() : json.GetRawText();

        return value?.ToString();
    }

    private static TikTokPublishOptions BuildTikTokOptions(ModuleExecutionContext ctx)
    {
        var options = new TikTokPublishOptions
        {
            PrivacyLevel = ctx.GetConfig("privacyLevel", "PUBLIC_TO_EVERYONE"),
            AllowComments = ctx.GetConfig("allowComments", "true") != "false",
            AllowDuet = ctx.GetConfig("allowDuet", "true") != "false",
            AllowStitch = ctx.GetConfig("allowStitch", "true") != "false",
            BrandedContent = ctx.GetConfig("brandedContent", "false") == "true",
            BrandPartnership = ctx.GetConfig("brandPartnership", "false") == "true",
        };

        return options;
    }

    private async Task LogPublishMediaDiagnosticsAsync(
        ModuleExecutionContext ctx,
        PublishMediaSource mediaSource,
        List<ClassifiedMedia> classifiedMedia,
        string stepName)
    {
        var node = ctx.Node;
        await _logger.LogAsync(ctx.Project.Id, ctx.Execution.Id, "info",
            $"[Publish Debug] MediaSource={mediaSource.Source}, " +
            $"SourceModule={(mediaSource.Node is null ? "(input)" : mediaSource.Node.ProjectModule.StepName ?? mediaSource.Node.AiModule.Name)}, " +
            $"Files={mediaSource.Files.Count}, PublicUrls={classifiedMedia.Count}, " +
            $"Types=[{string.Join(",", mediaSource.Files.Select(f => f.ContentType))}]",
            node.ModuleId, stepName);

        if (classifiedMedia.Count == 0 || !string.IsNullOrWhiteSpace(GetMetadataString(mediaSource.Output, "videoUrl")))
            return;

        var serverBaseUrl = ctx.PublicBaseUrl.TrimEnd('/');
        var isLocal = string.IsNullOrEmpty(serverBaseUrl)
            || serverBaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            || serverBaseUrl.Contains("127.0.0.1")
            || serverBaseUrl.Contains("0.0.0.0");

        if (isLocal)
        {
            await _logger.LogAsync(ctx.Project.Id, ctx.Execution.Id, "warning",
                $"⚠️ URL BASE NO ACCESIBLE DESDE INTERNET ⚠️\n" +
                $"URL actual: {(string.IsNullOrEmpty(serverBaseUrl) ? "(vacía)" : serverBaseUrl)}\n\n" +
                "Buffer no podrá descargar las imágenes y la publicación fallará.\n\n" +
                "SOLUCIÓN:\n" +
                "1. Obtén tu IP pública: curl ifconfig.me\n" +
                "2. Edita .env y configura: PUBLIC_IP=tu-ip-aqui\n" +
                "3. Reinicia: docker compose down && docker compose up -d\n\n" +
                "Ver documentación completa: docs/BUFFER_SETUP.md",
                node.ModuleId, stepName);
        }
        else if (PublicMediaUrl.UsesNonStandardPort(serverBaseUrl))
        {
            await _logger.LogAsync(ctx.Project.Id, ctx.Execution.Id, "warning",
                $"La URL publica de ficheros ({serverBaseUrl}) usa un puerto distinto de 80/443. " +
                "Buffer rechaza esas URLs (\"could not be read from its URL\"). " +
                "Configura PublicMediaBaseUrl en el puerto 80 o 443: ver docs/BUFFER_SETUP.md.",
                node.ModuleId, stepName);
        }
    }

    private async Task ProcessNodeResultAsync(
        ModuleNode node,
        ModuleResult result,
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        string tenantDbName,
        string workspacePath,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        var step = node.StepExecution
            ?? throw new InvalidOperationException("StepExecution no inicializado");

        node.Output = result.Output ?? new StepOutput { Type = "empty", Content = "" };
        node.Cost = result.Cost;
        step.EstimatedCost = result.Cost;

        if (result.Status == ModuleResultStatus.Completed)
        {
            node.Status = NodeStatus.Completed;
            await PersistProducedFilesAsync(node, result, db, workspacePath, filePaths, ct);
            step.Status = "Completed";
            step.OutputData = JsonSerializer.Serialize(node.Output, JsonOptions);
            step.CompletedAt = DateTime.UtcNow;
            // Ramas que el propio modulo descarta (Condicional): no propagan datos.
            foreach (var portId in result.BlockedOutputPorts)
                node.BlockedOutputPorts.Add(portId);
            graph.CompleteNodeAndPrepareDownstream(node);
            await db.SaveChangesAsync(ct);
            await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Completed");
            if (IsSceneModule(node))
            {
                await _logger.LogAsync(project.Id, execution.Id, "output",
                    FormatOutputForLog(node.Output),
                    node.ModuleId,
                    node.ProjectModule.StepName ?? node.AiModule.Name);
            }
            await _logger.LogAsync(project.Id, execution.Id, "success",
                $"{node.ProjectModule.StepName ?? node.AiModule.Name} completado",
                node.ModuleId,
                node.ProjectModule.StepName ?? node.AiModule.Name);

            // If an Interaction module completes without pausing (waitForResponse=false),
            // still send the message to Telegram as a plain notification (no buttons).
            if (node.ModuleType == "Interaction"
                && node.AiModule.ModelName.Equals("telegram", StringComparison.OrdinalIgnoreCase)
                && project.TelegramConnection is not null)
            {
                try
                {
                    var tgConfig = new TelegramConfig
                    {
                        BotToken = project.TelegramConnection.BotToken,
                        ChatId = project.TelegramConnection.ChatId,
                        // Si la ejecucion ya tiene hilo, la notificacion va dentro de el.
                        MessageThreadId = await _coreDb.TelegramCorrelations
                            .Where(c => c.ExecutionId == execution.Id && c.MessageThreadId != null)
                            .Select(c => c.MessageThreadId)
                            .FirstOrDefaultAsync(ct),
                    };
                    var msg = node.Output?.Content ?? "";
                    if (tgConfig is not null && !string.IsNullOrWhiteSpace(msg))
                        await _telegram.SendTextMessageAsync(tgConfig, msg);
                }
                catch (Exception ex)
                {
                    await _logger.LogAsync(project.Id, execution.Id, "warning",
                        $"No se pudo enviar notificacion Telegram: {ex.Message}",
                        node.ModuleId,
                        node.ProjectModule.StepName ?? node.AiModule.Name);
                }
            }

            return;
        }

        if (result.Status == ModuleResultStatus.Paused)
        {
            node.Status = NodeStatus.Paused;
            await PersistProducedFilesAsync(node, result, db, workspacePath, filePaths, ct);
            step.Status = result.PauseReason ?? "Paused";
            step.OutputData = JsonSerializer.Serialize(node.Output, JsonOptions);
            await db.SaveChangesAsync(ct);
            await _logger.LogStepProgressAsync(project.Id, node.ModuleId, step.Status);
            return;
        }

        node.Status = NodeStatus.Failed;
        step.Status = "Failed";
        step.ErrorMessage = result.Error ?? "Error desconocido";
        step.CompletedAt = DateTime.UtcNow;
        graph.CascadeFailure(node);
        await db.SaveChangesAsync(ct);
        await ReportAccountFailureAsync(node, step.ErrorMessage, tenantDbName);
        await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Failed");
        await _logger.LogAsync(project.Id, execution.Id, "error", step.ErrorMessage,
            node.ModuleId,
            node.ProjectModule.StepName ?? node.AiModule.Name);
    }

    /// <summary>Si el modulo ha fallado por la cuenta (sin saldo, clave caducada), levanta el aviso.</summary>
    private Task ReportAccountFailureAsync(ModuleNode node, string? error, string tenantDbName) =>
        _accounts.ReportFailureAsync(tenantDbName, node.AiModule.ApiKeyId, node.AiModule.ProviderType, error);

    private async Task FinalizeGraphAsync(
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        string tenantDbName,
        string workspacePath,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        var paused = graph.Nodes.Values
            .Where(n => n.Status == NodeStatus.Paused)
            .ToList();

        if (paused.Count > 0)
        {
            var pausedNode = paused[0];
            execution.Status = pausedNode.ModuleType == "Checkpoint" ? "WaitingForCheckpoint" : "WaitingForInput";
            execution.PausedAtModuleId = pausedNode.ModuleId;
            execution.PausedStepData = JsonSerializer.Serialize(PausedGraphState.Capture(graph, pausedNode.ModuleId), JsonOptions);
            await db.SaveChangesAsync(ct);

            foreach (var node in paused.Where(n => n.ModuleType == "Interaction"))
            {
                try
                {
                    await SendInteractionIfNeededAsync(node, project, execution, tenantDbName, workspacePath, filePaths, ct);
                }
                catch (Exception ex)
                {
                    await FailPausedInteractionAsync(node, graph, project, execution, db, ex, ct);
                    return;
                }
            }
            return;
        }

        if (graph.Nodes.Values.Any(n => n.Status == NodeStatus.Failed))
        {
            execution.Status = "Failed";
            execution.CompletedAt = DateTime.UtcNow;
            execution.TotalEstimatedCost = graph.Nodes.Values.Sum(n => n.Cost);
            await db.SaveChangesAsync(ct);
            await CloseExecutionThreadAsync(project, execution.Id);
            return;
        }

        var pending = graph.Nodes.Values.Where(n => n.Status == NodeStatus.Pending).ToList();
        if (pending.Count > 0)
        {
            execution.Status = "Failed";
            execution.CompletedAt = DateTime.UtcNow;
            await _logger.LogAsync(execution.ProjectId, execution.Id, "error",
                $"Grafo bloqueado: {pending.Count} modulo(s) quedaron pendientes sin entradas completas");
            await db.SaveChangesAsync(ct);
            await CloseExecutionThreadAsync(project, execution.Id);
            return;
        }

        execution.Status = "Completed";
        execution.CompletedAt = DateTime.UtcNow;
        execution.TotalEstimatedCost = graph.Nodes.Values.Sum(n => n.Cost);
        execution.ExecutionSummary = BuildExecutionSummary(graph, graph.UserInput ?? execution.UserInput);
        await db.SaveChangesAsync(ct);
        await _logger.LogAsync(execution.ProjectId, execution.Id, "success",
            "Pipeline completado correctamente");
        await CloseExecutionThreadAsync(project, execution.Id);
    }

    private async Task FailPausedInteractionAsync(
        ModuleNode node,
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        Exception ex,
        CancellationToken ct)
    {
        node.Status = NodeStatus.Failed;
        graph.CascadeFailure(node);

        var step = node.StepExecution ?? await GetPausedStepAsync(execution.Id, node.ModuleId, db, ct);
        if (step is not null)
        {
            step.Status = "Failed";
            step.ErrorMessage = $"Error enviando interaccion: {ex.Message}";
            step.CompletedAt = DateTime.UtcNow;
        }

        execution.Status = "Failed";
        execution.CompletedAt = DateTime.UtcNow;
        execution.PausedAtModuleId = null;
        execution.PausedStepData = null;
        execution.TotalEstimatedCost = graph.Nodes.Values.Sum(n => n.Cost);

        await db.SaveChangesAsync(ct);
        await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Failed");
        await _logger.LogAsync(project.Id, execution.Id, "error",
            step?.ErrorMessage ?? $"Error enviando interaccion: {ex.Message}",
            node.ModuleId,
            node.ProjectModule.StepName ?? node.AiModule.Name);
    }

    private async Task<StepExecution> CreateStepExecutionAsync(
        ModuleNode node,
        ProjectExecution execution,
        UserDbContext db,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var config = ExecutionVariables.ApplyToConfig(
            MergeConfiguration(node.AiModule.Configuration, node.ProjectModule.Configuration),
            variables);
        var step = new StepExecution
        {
            Id = Guid.NewGuid(),
            ExecutionId = execution.Id,
            ProjectModuleId = node.ModuleId,
            Status = "Running",
            InputData = JsonSerializer.Serialize(DescribeInputs(node, config), JsonOptions),
            CreatedAt = DateTime.UtcNow,
        };

        db.StepExecutions.Add(step);
        await db.SaveChangesAsync(ct);
        return step;
    }

    private async Task PersistProducedFilesAsync(
        ModuleNode node,
        ModuleResult result,
        UserDbContext db,
        string workspacePath,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        if (result.ProducedFiles.Count == 0 || node.StepExecution is null)
            return;

        var stepDirName = $"module_{node.ModuleId:N}";
        var stepDir = Path.Combine(workspacePath, stepDirName);
        Directory.CreateDirectory(stepDir);

        foreach (var produced in result.ProducedFiles)
        {
            var storedName = GetUniqueFileName(stepDir, produced.FileName);
            var diskPath = Path.Combine(stepDir, storedName);
            await File.WriteAllBytesAsync(diskPath, produced.Data, ct);

            var execFile = new ExecutionFile
            {
                Id = Guid.NewGuid(),
                StepExecutionId = node.StepExecution.Id,
                FileName = storedName,
                ContentType = produced.ContentType,
                FilePath = Path.Combine(stepDirName, storedName),
                Direction = "Output",
                FileSize = produced.Data.LongLength,
                CreatedAt = DateTime.UtcNow,
            };

            db.ExecutionFiles.Add(execFile);
            filePaths[execFile.Id] = execFile.FilePath;

            var outputFile = node.Output?.Files.FirstOrDefault(f =>
                f.FileId == Guid.Empty &&
                string.Equals(f.FileName, produced.FileName, StringComparison.OrdinalIgnoreCase));
            if (outputFile is not null)
            {
                outputFile.FileId = execFile.Id;
                outputFile.FileName = storedName;
                outputFile.ContentType = produced.ContentType;
                outputFile.FileSize = produced.Data.LongLength;
            }
        }
    }

    private async Task SendInteractionIfNeededAsync(
        ModuleNode node,
        Project project,
        ProjectExecution execution,
        string tenantDbName,
        string workspacePath,
        Dictionary<Guid, string> filePaths,
        CancellationToken ct)
    {
        if (node.ModuleType != "Interaction")
            return;

        var message = node.Output?.Content ?? "";
        if (string.IsNullOrWhiteSpace(message))
            message = node.ProjectModule.StepName ?? node.AiModule.Name ?? "Confirmar";

        var messageType = node.Output?.Metadata is { } meta && meta.TryGetValue("messageType", out var mtVal)
            ? mtVal?.ToString() ?? "combined"
            : "combined";
        var sendImages = messageType is "image" or "combined";
        var mediaFiles = sendImages
            ? (node.Output?.Files ?? new List<OutputFile>())
                .Where(f => f.ContentType?.StartsWith("image/") == true || f.ContentType?.StartsWith("video/") == true)
                .ToList()
            : new List<OutputFile>();

        var useTelegram = node.AiModule.ModelName.Equals("telegram", StringComparison.OrdinalIgnoreCase);

        if (useTelegram)
        {
            if (project.TelegramConnection is null)
                throw new InvalidOperationException("El proyecto no tiene una conexion de Telegram asignada");

            var config = new TelegramConfig
            {
                BotToken = project.TelegramConnection.BotToken,
                ChatId = project.TelegramConnection.ChatId,
            };

            var existing = await _coreDb.TelegramCorrelations
                .FirstOrDefaultAsync(c =>
                    !c.IsResolved
                    && c.ExecutionId == execution.Id
                    && c.ProjectModuleId == node.ModuleId,
                    ct);
            if (existing is not null)
                return;

            var hasActive = await _coreDb.TelegramCorrelations
                .AnyAsync(c => !c.IsResolved && c.ExecutionId == execution.Id && c.State != "queued", ct);

            var stepName = node.ProjectModule.StepName ?? node.AiModule.Name ?? "Interaccion";
            var label = $"{project.Name} · {stepName}";

            // Hilo propio de la ejecucion cuando el chat lo permite: asi dos ejecuciones
            // solapadas del mismo proyecto no comparten conversacion.
            var threadId = await EnsureExecutionThreadAsync(config, execution.Id, BuildTopicName(project, execution));
            config.MessageThreadId = threadId;

            // Se guarda el id numerico: es el que trae Telegram al responder o pulsar un boton.
            var correlationChatId = await _telegram.ResolveNumericChatIdAsync(config.BotToken, config.ChatId);

            var correlation = new TelegramCorrelation
            {
                Id = Guid.NewGuid(),
                ExecutionId = execution.Id,
                ProjectModuleId = node.ModuleId,
                TenantDbName = tenantDbName,
                ChatId = correlationChatId,
                CreatedAt = DateTime.UtcNow,
                IsResolved = false,
                State = hasActive ? "queued" : "waiting",
                QueuedMessageData = hasActive ? JsonSerializer.Serialize(new { message, mediaFiles }, JsonOptions) : null,
                Token = TelegramCallback.NewToken(),
                MessageThreadId = threadId,
                Label = label,
            };

            _coreDb.TelegramCorrelations.Add(correlation);
            await _coreDb.SaveChangesAsync(ct);

            if (hasActive)
                await _logger.LogAsync(project.Id, execution.Id, "info",
                    $"[Telegram] Pregunta #{correlation.Token} en cola: se envia al responder la anterior",
                    node.ModuleId, stepName);

            if (!hasActive)
            {
                try
                {
                    var previousParts = new List<long>();
                    correlation.BotMessageId = await _telegram.SendTextMessageWithOptionsAsync(
                        config,
                        DecorateInteractionMessage(correlation, message),
                        ControlOptions(correlation.Token),
                        previousParts);
                    correlation.SetPreviousParts(previousParts);
                    await SendMediaToTelegramAsync(config, mediaFiles, workspacePath, filePaths);
                    await _coreDb.SaveChangesAsync(ct);
                    await _logger.LogAsync(project.Id, execution.Id, "info",
                        $"[Telegram] Pregunta #{correlation.Token} enviada al chat {correlationChatId}; esperando respuesta",
                        node.ModuleId, stepName);
                }
                catch
                {
                    correlation.IsResolved = true;
                    correlation.State = "send_failed";
                    await _coreDb.SaveChangesAsync(ct);
                    throw;
                }
            }

            return;
        }

        throw new InvalidOperationException("Canal de interaccion WhatsApp no disponible");
    }

    private async Task<(ProjectExecution Execution, Project Project, ExecutionGraph Graph, string WorkspacePath,
        Dictionary<Guid, string> FilePaths, PausedGraphState State)> RebuildPausedGraphAsync(
            Guid executionId,
            UserDbContext db,
            CancellationToken ct)
    {
        var execution = await LoadExecutionAsync(executionId, db, ct);
        if (string.IsNullOrWhiteSpace(execution.PausedStepData))
            throw new InvalidOperationException("La ejecucion no esta pausada con estado de grafo");

        var state = JsonSerializer.Deserialize<PausedGraphState>(execution.PausedStepData, JsonOptions)
            ?? throw new InvalidOperationException("Estado de grafo pausado invalido");

        var project = await LoadProjectAsync(execution.ProjectId, db, ct);
        var modules = project.ProjectModules.Where(pm => pm.IsActive).ToList();
        var connections = await LoadConnectionsAsync(project.Id, db, ct);
        var graph = BuildGraph(project.Id, execution, state.UserInput ?? execution.UserInput, modules, connections);
        var pausedVariables = await LoadVariablesAsync(
            db, project.Id, ExecutionVariables.Parse(execution.VariablesJson), ct);
        pausedVariables.ApplyTo(graph);
        await LoadRulesIntoGraphAsync(db, graph, ct);
        graph.ActiveLearningsJson = await LoadActiveLearningsAsync(db, graph.ProjectId, ct);
        state.RestoreInto(graph);

        var stepExecutions = await db.StepExecutions
            .Where(s => s.ExecutionId == executionId)
            .ToListAsync(ct);
        foreach (var step in stepExecutions)
        {
            if (!graph.Nodes.TryGetValue(step.ProjectModuleId, out var node)) continue;
            node.StepExecution = step;
            if (node.Output is null && !string.IsNullOrWhiteSpace(step.OutputData))
            {
                try { node.Output = JsonSerializer.Deserialize<StepOutput>(step.OutputData, JsonOptions); }
                catch { /* ignore malformed output */ }
            }
        }

        var filePaths = await LoadExecutionFilePathsAsync(executionId, db, ct);
        return (execution, project, graph, ResolveWorkspacePath(execution.WorkspacePath), filePaths, state);
    }

    private async Task<Project> LoadProjectAsync(Guid projectId, UserDbContext db, CancellationToken ct)
    {
        var project = await db.Projects
            .Include(p => p.ProjectModules)
                .ThenInclude(pm => pm.AiModule)
                    .ThenInclude(m => m.ApiKey)
            .Include(p => p.ProjectModules)
                .ThenInclude(pm => pm.Files)
            .Include(p => p.ProjectModules)
                .ThenInclude(pm => pm.OrchestratorOutputs)
            .Include(p => p.InstagramConnection)
            .Include(p => p.TikTokConnection)
            .Include(p => p.PinterestConnection)
            .Include(p => p.ThreadsConnection)
            .Include(p => p.TelegramConnection)
            .Include(p => p.ShopifyConnection)
            .FirstOrDefaultAsync(p => p.Id == projectId, ct);

        return project ?? throw new InvalidOperationException("Proyecto no encontrado");
    }

    private static async Task<ProjectExecution> LoadExecutionAsync(
        Guid executionId,
        UserDbContext db,
        CancellationToken ct) =>
        await db.ProjectExecutions.FirstOrDefaultAsync(e => e.Id == executionId, ct)
        ?? throw new InvalidOperationException("Ejecucion no encontrada");

    private static Task<List<ModuleConnection>> LoadConnectionsAsync(
        Guid projectId,
        UserDbContext db,
        CancellationToken ct) =>
        db.ModuleConnections.Where(c => c.ProjectId == projectId).ToListAsync(ct);

    /// <summary>
    /// Variables del pipeline resueltas para una ejecucion: las definiciones del
    /// proyecto, los valores efectivos y el bloque listo para el system prompt.
    /// </summary>
    private sealed record ResolvedVariables(
        List<ProjectVariable> Definitions,
        Dictionary<string, string> Values,
        string? Block)
    {
        /// <summary>Deja las variables en el grafo y sustituye sus marcadores en
        /// el prompt inicial, que es lo que emite el modulo de Inicio.</summary>
        public void ApplyTo(ExecutionGraph graph)
        {
            graph.Variables = Values;
            graph.VariablesBlock = Block;
            graph.VariableDefinitions = Definitions;
            graph.UserInput = ExecutionVariables.Apply(graph.UserInput, Values);
        }
    }

    /// <summary>
    /// Carga las variables declaradas por el proyecto y las cruza con los valores
    /// que trae esta ejecucion (o la programacion). Una variable declarada sin valor
    /// se queda fuera: no hay valor fijo al que caer.
    /// </summary>
    private static async Task<ResolvedVariables> LoadVariablesAsync(
        UserDbContext db,
        Guid projectId,
        IReadOnlyDictionary<string, string>? overrides,
        CancellationToken ct)
    {
        var definitions = await db.ProjectVariables
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

        var values = ExecutionVariables.Resolve(definitions, overrides);
        return new ResolvedVariables(definitions, values, ExecutionVariables.BuildBlock(values, definitions));
    }

    /// <summary>Deja en el log que variables se usan y cuales se han quedado sin valor.</summary>
    private async Task LogVariablesAsync(Guid projectId, Guid executionId, ResolvedVariables variables)
    {
        if (variables.Definitions.Count == 0) return;

        if (variables.Values.Count > 0)
        {
            var lines = string.Join("\n", variables.Values.Select(kv => $"- {kv.Key}: {kv.Value}"));
            await _logger.LogAsync(projectId, executionId, "info",
                $"[Variables] Valores de esta ejecucion (se aplican a todos los modulos):\n{lines}");
        }

        var missing = ExecutionVariables.MissingKeys(variables.Definitions, variables.Values);
        if (missing.Count > 0)
        {
            await _logger.LogAsync(projectId, executionId, "warning",
                $"[Variables] Sin valor en esta ejecucion: {string.Join(", ", missing)}. " +
                "Sus marcadores se quedan sin sustituir en los prompts.");
        }
    }

    private static ExecutionGraph BuildGraph(
        Guid projectId,
        ProjectExecution execution,
        string? userInput,
        List<ProjectModule> modules,
        List<ModuleConnection> connections)
    {
        var graph = ExecutionGraph.Build(modules, connections);
        graph.ProjectId = projectId;
        graph.ExecutionId = execution.Id;
        graph.WorkspacePath = execution.WorkspacePath;
        graph.UserInput = userInput;
        return graph;
    }

    private static void RestoreCompletedStep(ExecutionGraph graph, StepExecution step)
    {
        if (!graph.Nodes.TryGetValue(step.ProjectModuleId, out var node)) return;
        if (string.IsNullOrWhiteSpace(step.OutputData)) return;

        try
        {
            node.StepExecution = step;
            node.Output = JsonSerializer.Deserialize<StepOutput>(step.OutputData, JsonOptions);
            node.Status = NodeStatus.Completed;
            if (node.Output is not null)
                graph.CompleteNodeAndPrepareDownstream(node);
        }
        catch { /* ignore malformed historical output */ }
    }

    private static async Task<Dictionary<Guid, string>> LoadExecutionFilePathsAsync(
        Guid executionId,
        UserDbContext db,
        CancellationToken ct)
    {
        var files = await db.ExecutionFiles
            .Where(f => f.StepExecution.ExecutionId == executionId)
            .Select(f => new { f.Id, f.FilePath })
            .ToListAsync(ct);

        return files.ToDictionary(f => f.Id, f => f.FilePath);
    }

    private static async Task<StepExecution?> GetPausedStepAsync(
        Guid executionId,
        Guid moduleId,
        UserDbContext db,
        CancellationToken ct) =>
        await db.StepExecutions
            .FirstOrDefaultAsync(s => s.ExecutionId == executionId && s.ProjectModuleId == moduleId, ct);

    private async Task<(TelegramConfig? Config, string? WorkspacePath, Dictionary<Guid, string> FilePaths)>
        GetTelegramSendContextForCorrelationAsync(TelegramCorrelation correlation)
    {
        await using var db = _tenantFactory.Create(correlation.TenantDbName);
        var exec = await db.ProjectExecutions.FindAsync(correlation.ExecutionId);
        if (exec is null) return (null, null, []);
        var proj = await db.Projects
            .Include(p => p.TelegramConnection)
            .FirstOrDefaultAsync(p => p.Id == exec.ProjectId);
        if (proj?.TelegramConnection is null) return (null, null, []);

        var config = new TelegramConfig
        {
            BotToken = proj.TelegramConnection.BotToken,
            ChatId = proj.TelegramConnection.ChatId,
            MessageThreadId = correlation.MessageThreadId,
        };
        var filePaths = await LoadExecutionFilePathsAsync(correlation.ExecutionId, db, CancellationToken.None);
        return (config, ResolveWorkspacePath(exec.WorkspacePath), filePaths);
    }

    /// <summary>
    /// Configuracion efectiva de un paso: la del modulo con la del paso por encima,
    /// salvo en las claves que solo se editan en el modulo (<see cref="ModuleConfigKeys"/>):
    /// la copia que guarde el nodo de esas es vieja y no cuenta.
    /// </summary>
    public static Dictionary<string, object> MergeConfiguration(string? moduleConfig, string? stepConfig)
    {
        var merged = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        MergeJson(moduleConfig, merged);
        MergeJson(ModuleConfigKeys.NodeOnly(stepConfig), merged);
        return merged;
    }

    private static void MergeJson(string? json, Dictionary<string, object> target)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions);
            if (values is null) return;
            foreach (var (key, value) in values)
                target[key] = UnwrapJsonElement(value.Clone());
        }
        catch { /* ignore malformed config */ }
    }

    // Convert JsonElement scalars to native .NET types so providers can pattern-match
    // with `value is string s` / `value is bool b` etc. Without this, systemPrompt
    // (and other config values) arrive as JsonElement and are silently ignored.
    private static object UnwrapJsonElement(object value)
    {
        if (value is not JsonElement el) return value;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString()!,
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null!,
            _ => value
        };
    }

    private static object DescribeInputs(ModuleNode node, Dictionary<string, object>? config = null)
    {
        var ports = node.InputPorts.ToDictionary(
            p => p.PortId,
            p => p.ReceivedData.Select(d => new
            {
                d.DataType,
                TextContent = SimplifyPortTextContent(d),
                Files = d.Files?.Select(f => new { f.FileId, f.FileName, f.ContentType, f.FileSize }).ToList(),
                d.SourcePortId,
            }).ToList());

        if (!string.Equals(node.ModuleType, "Scene", StringComparison.OrdinalIgnoreCase))
            return ports;

        var staticFields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (config is not null)
        {
            foreach (var (key, value) in config)
            {
                if (!key.StartsWith("fv_", StringComparison.OrdinalIgnoreCase)) continue;
                staticFields[key["fv_".Length..]] = SimplifyConfigValue(value);
            }
        }

        return new
        {
            staticFields,
            ports,
        };
    }

    private static object? SimplifyConfigValue(object? value)
    {
        if (value is JsonElement je)
            return je.ValueKind == JsonValueKind.String ? je.GetString() : JsonSerializer.Deserialize<object>(je.GetRawText(), JsonOptions);
        return value;
    }

    private static object? SimplifyPortTextContent(PortData data)
    {
        if (string.IsNullOrWhiteSpace(data.TextContent))
            return data.TextContent;

        if (!string.Equals(data.DataType, "scene", StringComparison.OrdinalIgnoreCase))
            return data.TextContent;

        return AiJson.TryParseJsonValue(data.TextContent, out var parsed)
            ? parsed
            : data.TextContent;
    }

    private static bool IsSceneModule(ModuleNode node) =>
        string.Equals(node.ModuleType, "Scene", StringComparison.OrdinalIgnoreCase);

    private static bool HasMeaningfulJsonPayload(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return !IsEmptyJsonValue(doc.RootElement);
        }
        catch
        {
            return !string.IsNullOrWhiteSpace(raw);
        }
    }

    private static bool IsEmptyJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => !value.EnumerateObject().Any(p => !IsEmptyJsonValue(p.Value)),
        JsonValueKind.Array => !value.EnumerateArray().Any(e => !IsEmptyJsonValue(e)),
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        _ => false,
    };

    private static string FormatPayloadForLog(string? raw, int maxLength = 4000)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            raw = JsonSerializer.Serialize(doc.RootElement, JsonOptions);
        }
        catch { /* keep raw */ }

        return Truncate(raw, maxLength);
    }

    private static string FormatOutputForLog(StepOutput output)
    {
        string value;

        if (!string.IsNullOrWhiteSpace(output.Content))
        {
            value = output.Content!;
        }
        else if (output.Items.Count > 0)
        {
            value = string.Join(" | ", output.Items.Select(i =>
                string.IsNullOrWhiteSpace(i.Label) ? i.Content : $"{i.Label}: {i.Content}"));
        }
        else if (output.Files.Count > 0)
        {
            value = $"{output.Files.Count} archivo(s): "
                + string.Join(", ", output.Files.Select(f => $"{f.FileName} ({f.ContentType})"));
        }
        else
        {
            value = JsonSerializer.Serialize(output, JsonOptions);
        }

        return FormatPayloadForLog(value);
    }

    private static string GetEffectiveModelName(ProjectModule pm)
    {
        var config = MergeConfiguration(pm.AiModule.Configuration, pm.Configuration);
        if (config.TryGetValue("modelName", out var value))
        {
            if (value is JsonElement je && je.ValueKind == JsonValueKind.String)
                return je.GetString() ?? pm.AiModule.ModelName;
            var str = value?.ToString();
            if (!string.IsNullOrWhiteSpace(str))
                return str;
        }
        return pm.AiModule.ModelName;
    }

    private static string GetUniqueFileName(string directory, string fileName)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "output.bin" : Path.GetFileName(fileName);
        var candidate = safeName;
        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        var i = 2;

        while (File.Exists(Path.Combine(directory, candidate)))
        {
            candidate = $"{stem}_{i}{ext}";
            i++;
        }

        return candidate;
    }

    private async Task SendMediaToTelegramAsync(
        TelegramConfig config,
        List<OutputFile> files,
        string workspacePath,
        Dictionary<Guid, string> filePaths)
    {
        foreach (var file in files)
        {
            var path = ResolveMediaPath(file, workspacePath, filePaths);
            if (path is null || !File.Exists(path))
                continue;

            var bytes = await File.ReadAllBytesAsync(path);
            var isVideo = file.ContentType?.StartsWith("video/") == true;
            if (isVideo)
                await _telegram.SendVideoAsync(config, bytes, file.FileName);
            else
                await _telegram.SendPhotoAsync(config, bytes, file.FileName);
        }
    }

    private static string? ResolveMediaPath(OutputFile file, string workspacePath, Dictionary<Guid, string> filePaths)
    {
        if (file.FileId != Guid.Empty && filePaths.TryGetValue(file.FileId, out var relative))
            return Path.Combine(workspacePath, relative);
        if (Path.IsPathRooted(file.FileName))
            return file.FileName;
        return Path.Combine(workspacePath, file.FileName);
    }

    /// <summary>
    /// Botones de control de una interaccion. El token de la correlacion viaja en el
    /// callback_data para que la pulsacion se aplique a ESTA pregunta y no a la que
    /// lleve mas tiempo abierta en el chat.
    /// </summary>
    private static List<(string Label, string CallbackData)> ControlOptions(string? token) =>
        [
            ("Continuar", TelegramCallback.Build(TelegramCallback.Continue, token)),
            ("Abortar", TelegramCallback.Build(TelegramCallback.Abort, token)),
            ("Reiniciar", TelegramCallback.Build(TelegramCallback.Restart, token)),
            ("Editar", TelegramCallback.Build(TelegramCallback.Edit, token)),
            ("Siguiente ejecución", TelegramCallback.Build(TelegramCallback.NextExecution, token)),
        ];

    /// <summary>
    /// Nombre del hilo de una ejecucion: proyecto, tema (si lo hay) y hora de inicio, para
    /// distinguir a simple vista dos ejecuciones del mismo proyecto.
    /// </summary>
    private static string BuildTopicName(Project project, ProjectExecution execution)
    {
        var topic = (execution.UserInput ?? "").Trim().Split('\n')[0].Trim();
        if (topic.Length > 60)
            topic = topic[..60].TrimEnd() + "…";

        var stamp = (execution.CreatedAt == default ? DateTime.UtcNow : execution.CreatedAt).ToString("dd/MM HH:mm");
        return string.IsNullOrWhiteSpace(topic)
            ? $"{project.Name} · {stamp}"
            : $"{project.Name} · {topic} · {stamp}";
    }

    /// <summary>
    /// Devuelve el hilo (forum topic) de la ejecucion, creandolo la primera vez si el chat
    /// admite Temas. Si no los admite (o el bot no puede crearlos) devuelve null y la
    /// correlacion se apoya solo en el token y en la respuesta citada.
    /// </summary>
    private async Task<long?> EnsureExecutionThreadAsync(TelegramConfig config, Guid executionId, string topicName)
    {
        var existing = await _coreDb.TelegramCorrelations
            .Where(c => c.ExecutionId == executionId && c.MessageThreadId != null)
            .Select(c => c.MessageThreadId)
            .FirstOrDefaultAsync();
        if (existing is not null)
            return existing;

        if (!await _telegram.IsForumChatAsync(config.BotToken, config.ChatId))
            return null;

        return await _telegram.CreateForumTopicAsync(config.BotToken, config.ChatId, topicName);
    }

    /// <summary>
    /// Antepone la etiqueta "#TOKEN · Proyecto · Paso" al mensaje cuando no hay hilo propio,
    /// para que el usuario sepa a que ejecucion esta respondiendo. Dentro de un hilo sobra.
    /// </summary>
    private static string DecorateInteractionMessage(TelegramCorrelation correlation, string message)
    {
        if (correlation.MessageThreadId is not null || string.IsNullOrWhiteSpace(correlation.Token))
            return message;

        var label = string.IsNullOrWhiteSpace(correlation.Label) ? "" : $" · {correlation.Label}";
        return $"#{correlation.Token}{label}\n\n{message}";
    }

    /// <summary>
    /// Cierra el hilo de una ejecucion terminada (best-effort) para que el canal no acumule
    /// topics abiertos. Solo hace algo si la ejecucion llego a crear uno.
    /// </summary>
    private async Task CloseExecutionThreadAsync(Project project, Guid executionId)
    {
        if (project.TelegramConnection is null)
            return;

        var threadId = await _coreDb.TelegramCorrelations
            .Where(c => c.ExecutionId == executionId && c.MessageThreadId != null)
            .Select(c => c.MessageThreadId)
            .FirstOrDefaultAsync();
        if (threadId is not { } thread)
            return;

        await _telegram.CloseForumTopicAsync(
            project.TelegramConnection.BotToken, project.TelegramConnection.ChatId, thread);
    }

    private static string BuildExecutionSummary(ExecutionGraph graph, string? userInput)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(userInput))
            parts.Add($"Input: {Truncate(userInput, 160)}");

        foreach (var node in graph.Nodes.Values)
        {
            if (node.Output is null) continue;
            // Un modulo saltado no produjo nada propio: su salida es un
            // pass-through (o el aviso de rama descartada), asi que anadirlo
            // duplicaria contenido en el historial de "no repetir tematicas".
            if (node.Status == NodeStatus.Skipped) continue;
            var value = node.Output.Summary ?? node.Output.Content;
            if (!string.IsNullOrWhiteSpace(value))
                parts.Add($"{node.ProjectModule.StepName ?? node.AiModule.Name} ({node.ModuleType}): {Truncate(value, 160)}");
            else if (node.Output.Files.Count > 0)
                parts.Add($"{node.ProjectModule.StepName ?? node.AiModule.Name} ({node.ModuleType}): {node.Output.Files.Count} archivo(s)");
        }

        return string.Join(" | ", parts.Take(8));
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "...";

    /// <summary>
    /// True when the merged module configuration carries the "skipped": true
    /// flag (set from the pipeline editor). The executor must bypass the
    /// handler and pass the upstream data through to downstream modules.
    /// </summary>
    private static bool IsNodeSkipped(ModuleNode node) => IsNodeSkipped(node, out _);

    private static bool IsNodeSkipped(ModuleNode node, out string? rawValue)
    {
        rawValue = null;
        var cfg = MergeConfiguration(node.AiModule.Configuration, node.ProjectModule.Configuration);
        if (!cfg.TryGetValue("skipped", out var v))
        {
            rawValue = $"not-in-config (raw: {Truncate(node.ProjectModule.Configuration ?? "(null)", 200)})";
            return false;
        }
        rawValue = $"{v?.GetType().Name}:{v}";
        return IsTrue(v);
    }

    /// <summary>El usuario ha marcado el nodo para saltarselo.</summary>
    internal static bool IsSkipped(Dictionary<string, object> config) =>
        config.TryGetValue("skipped", out var value) && IsTrue(value);

    private static bool IsTrue(object? value) => value switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var parsed) && parsed,
        JsonElement je => je.ValueKind == JsonValueKind.True
                          || (je.ValueKind == JsonValueKind.String
                              && bool.TryParse(je.GetString(), out var parsed) && parsed),
        _ => false,
    };

    /// <summary>Red social de un modulo Publicar segun su configuracion.</summary>
    internal static string PublishPlatform(string? configured) => configured?.ToLowerInvariant() switch
    {
        "tiktok" => "tiktok",
        "pinterest" => "pinterest",
        "threads" => "threads",
        _ => "instagram"
    };

    /// <summary>
    /// Pass-through for a skipped node: copies the first received PortData
    /// (preferring data with files) into every output port so downstream nodes
    /// see the same payload as if the skipped step were not in the graph.
    /// </summary>
    private async Task HandleSkippedNodeAsync(
        ModuleNode node, ExecutionGraph graph, Project project, ProjectExecution execution,
        UserDbContext db, CancellationToken ct)
    {
        var stepName = node.ProjectModule.StepName ?? node.AiModule.Name;
        var step = await CreateStepExecutionAsync(node, execution, db, ct, graph.Variables);
        node.StepExecution = step;

        var allInputs = node.InputPorts.SelectMany(p => p.ReceivedData).ToList();
        var passthrough = allInputs.FirstOrDefault(d => d.Files is { Count: > 0 })
                          ?? allInputs.FirstOrDefault();

        // Build a pass-through StepOutput so PortDataResolver can populate the
        // output ports the same way a real handler would.
        node.Output = new StepOutput
        {
            Type = passthrough?.Files is { Count: > 0 } ? "image" : "text",
            Content = passthrough?.TextContent ?? "",
            Files = passthrough?.Files ?? [],
        };

        // Un condicional saltado a mano no evalua nada: se deja pasar el flujo
        // por la rama "se cumple" para no cortar el pipeline entero.
        if (node.ModuleType == ConditionalBranching.ModuleType)
            node.Output.Metadata[ConditionalBranching.MetadataKey] = true;

        node.Status = NodeStatus.Skipped;
        step.Status = "Skipped";
        step.OutputData = JsonSerializer.Serialize(node.Output, JsonOptions);
        step.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Skipped");
        await _logger.LogAsync(project.Id, execution.Id, "info",
            $"{stepName} saltado (skipped=true), pasando datos al siguiente modulo",
            node.ModuleId, stepName);

        graph.CompleteNodeAndPrepareDownstream(node);
    }

    /// <summary>
    /// Marca como saltados los modulos que solo colgaban de una rama descartada
    /// por un modulo Condicional y les crea su paso en la BD, para que la UI
    /// muestre por que no se ejecutaron. Sin esto se quedarian en Pending y el
    /// grafo terminaria como "bloqueado" (Failed) al finalizar.
    /// </summary>
    /// <returns>Cuantos modulos se han saltado en esta pasada.</returns>
    private async Task<int> SkipUnreachableNodesAsync(
        ExecutionGraph graph,
        Project project,
        ProjectExecution execution,
        UserDbContext db,
        CancellationToken ct)
    {
        var unreachable = graph.SkipUnreachableNodes();
        if (unreachable.Count == 0) return 0;

        foreach (var node in unreachable)
        {
            var stepName = node.ProjectModule.StepName ?? node.AiModule.Name;
            // Al reintentar o reanudar, el modulo puede conservar su paso de la
            // corrida anterior: se reutiliza en vez de duplicarlo.
            var step = await GetPausedStepAsync(execution.Id, node.ModuleId, db, ct)
                       ?? await CreateStepExecutionAsync(node, execution, db, ct, graph.Variables);
            node.StepExecution = step;
            node.Output = new StepOutput
            {
                Type = "skipped",
                Content = "",
                Summary = "Rama descartada por un modulo condicional",
            };

            step.Status = "Skipped";
            step.OutputData = JsonSerializer.Serialize(node.Output, JsonOptions);
            step.CompletedAt = DateTime.UtcNow;

            await _logger.LogStepProgressAsync(project.Id, node.ModuleId, "Skipped");
            await _logger.LogAsync(project.Id, execution.Id, "info",
                $"{stepName} no se ejecuta: la condicion descarto esta rama",
                node.ModuleId, stepName);
        }

        await db.SaveChangesAsync(ct);
        return unreachable.Count;
    }

    /// <summary>
    /// Carga en el grafo las reglas activas del tenant (sueltas y ya juntas en un
    /// bloque) y las excepciones por modulo del catalogo. Se hace una vez por
    /// ejecucion; cada nodo resuelve lo suyo con <see cref="ModuleRules"/>.
    /// </summary>
    private static async Task LoadRulesIntoGraphAsync(UserDbContext db, ExecutionGraph graph, CancellationToken ct)
    {
        var rules = await db.Rules
            .Where(r => r.IsActive)
            .OrderBy(r => r.SortOrder).ThenBy(r => r.CreatedAt)
            .ToListAsync(ct);

        graph.TenantRules = rules;
        graph.MandatoryRules = ModuleRules.BuildBlock(rules);

        var exceptions = await db.RuleExceptions
            .Select(x => new { x.RuleKey, x.AiModuleId })
            .ToListAsync(ct);

        graph.RuleExceptionsByModule = exceptions
            .GroupBy(x => x.AiModuleId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlySet<string>)g.Select(x => x.RuleKey).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Carga los aprendizajes activos del proyecto (JSON) para inyectarlos por módulo.</summary>
    private static async Task<string?> LoadActiveLearningsAsync(UserDbContext db, Guid projectId, CancellationToken ct)
    {
        return await db.ProjectLearningDocs
            .Where(d => d.ProjectId == projectId)
            .Select(d => d.ActiveLearningsJson)
            .FirstOrDefaultAsync(ct);
    }

    private static async Task<string?> BuildPreviousSummaryContextAsync(
        UserDbContext db,
        Guid projectId,
        Guid currentExecutionId,
        CancellationToken ct)
    {
        var previousSummaries = await db.ProjectExecutions
            .Where(e => e.ProjectId == projectId
                && e.Status == "Completed"
                && e.ExecutionSummary != null
                && e.Id != currentExecutionId)
            .OrderByDescending(e => e.CompletedAt)
            .Take(10)
            .Select(e => new { e.CompletedAt, e.ExecutionSummary })
            .ToListAsync(ct);

        if (previousSummaries.Count == 0)
            return null;

        var lines = previousSummaries
            .OrderBy(s => s.CompletedAt)
            .Select(s => $"- ({s.CompletedAt:yyyy-MM-dd HH:mm}) {s.ExecutionSummary}");
        return "[Historial de ejecuciones anteriores - NO repitas contenido ya creado]\n"
            + string.Join("\n", lines);
    }
}
