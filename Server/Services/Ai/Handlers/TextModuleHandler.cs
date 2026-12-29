using Server.Models;

namespace Server.Services.Ai.Handlers;

/// <summary>
/// Text generation module. Calls AI provider with structured JSON output.
/// Input: input_prompt (text) -> Output: output_text (text with items)
/// </summary>
public class TextModuleHandler : IModuleHandler
{
    private readonly IAiProviderRegistry _registry;
    public string ModuleType => "Text";

    public TextModuleHandler(IAiProviderRegistry registry) => _registry = registry;

    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx)
    {
        var prompt = ctx.GetInputText("input_prompt");
        
        var module = ctx.Node.AiModule;
        var provider = _registry.GetProvider(module.ProviderType);
        if (provider is null)
            return ModuleResult.Failed($"Proveedor '{module.ProviderType}' no disponible");

        var apiKey = module.ApiKey?.EncryptedKey;
        if (string.IsNullOrEmpty(apiKey))
            return ModuleResult.Failed("API Key no configurada");

        // Fan-in: a text module may have N FileUpload (or other file-producing)
        // modules wired into its input port. Read every produced file and forward
        // bytes + MIME so the provider can decide between image vs document blocks.
        // Spreadsheets (.xls/.xlsx) are converted to plain text up-front because
        // no major LLM (Claude/OpenAI/Gemini) accepts binary Excel as an attachment.
        var inputFiles = new List<byte[]>();
        var inputFileMetas = new List<InputFileMeta>();
        var inputFileInfos = ctx.GetInputFiles("input_prompt");
        foreach (var fi in inputFileInfos)
        {
            var bytes = await ctx.ReadOutputFileBytesAsync(fi);
            if (bytes is null) continue;

            var fileName = fi.FileName ?? "";
            var contentType = fi.ContentType ?? "";

            if (SpreadsheetConverter.IsSpreadsheet(fileName, contentType, bytes))
            {
                try
                {
                    var text = SpreadsheetConverter.ConvertToText(bytes, fileName);
                    var textBytes = System.Text.Encoding.UTF8.GetBytes(text);
                    await ctx.LogInfoAsync(
                        $"[Text] Convertido spreadsheet '{fileName}' " +
                        $"({contentType}, {bytes.Length} B) a texto plano ({textBytes.Length} B).");
                    bytes = textBytes;
                    contentType = "text/plain";
                    fileName = Path.ChangeExtension(string.IsNullOrEmpty(fileName) ? "spreadsheet" : fileName, ".txt");
                }
                catch (Exception ex)
                {
                    await ctx.LogInfoAsync(
                        $"[Text] No se pudo convertir spreadsheet '{fileName}': {ex.Message}. " +
                        $"Se reenvian los bytes originales; el modelo probablemente no podra leerlos.");
                }
            }

            inputFiles.Add(bytes);
            inputFileMetas.Add(new InputFileMeta
            {
                FileName = fileName,
                ContentType = contentType,
                FileSize = bytes.Length,
            });
        }

        // Validate that we have either text input or file input (or both)
        if (string.IsNullOrWhiteSpace(prompt) && inputFiles.Count == 0)
            return ModuleResult.Failed("Sin prompt de entrada");

        var outgoingFormats = ctx.GetOutgoingFormats();

        // Si detras hay un modulo de imagen con varias salidas, aqui es donde se
        // decide que salgan imagenes distintas: sin esta instruccion el modelo
        // escribe un unico prompt compuesto y el modulo de imagen no tiene nada
        // que repartir (ver MultiImagePrompt).
        var plannedImages = ResolvePlannedImageCount(ctx);

        // El orden importa: primero el contrato de la conexion y despues como
        // repartir las imagenes dentro de ese contrato.
        var preamble = new List<string>(3);

        // Si detras hay un modulo Shopify, la IA recibe sus instrucciones: que acciones
        // puede pedir (solo las permitidas en ese modulo) y con que parametros.
        var shopifyInstructions = ResolveShopifyInstructions(ctx);
        if (shopifyInstructions.Count > 0 && !string.IsNullOrWhiteSpace(prompt))
        {
            preamble.AddRange(shopifyInstructions);
            await ctx.LogInfoAsync("[Text] Instrucciones del modulo Shopify siguiente anadidas al prompt.");
        }

        if (outgoingFormats.Count > 0 && !string.IsNullOrWhiteSpace(prompt))
            preamble.Add(OutputSchemaHelper.GetOutputFormatInstruction(outgoingFormats));

        if (plannedImages > 1)
        {
            // Con contrato JSON las marcas romperian el JSON, asi que el reparto
            // se pide sobre la lista del propio contrato: un elemento por imagen.
            // El modulo de imagen sabe deshacer las dos formas.
            if (outgoingFormats.Count > 0)
            {
                preamble.Add(MultiImagePrompt.BuildJsonPlannerInstruction(plannedImages));
                await ctx.LogInfoAsync(
                    $"[Text] Planificacion multi-imagen sobre el contrato JSON de la conexion: " +
                    $"se piden {plannedImages} elementos, uno por imagen, para el modulo de imagen siguiente.");
            }
            else
            {
                preamble.Add(MultiImagePrompt.BuildPlannerInstruction(plannedImages));
                await ctx.LogInfoAsync(
                    $"[Text] Planificacion multi-imagen: se piden {plannedImages} prompts separados " +
                    $"por {MultiImagePrompt.BuildMarker(1)} para el modulo de imagen siguiente.");
            }
        }

        if (ctx.Graph.OutputContract is { } contract && ctx.Node.OutputPorts.All(p => p.Connections.Count == 0))
        {
            preamble.Add(contract);
            await ctx.LogInfoAsync("[Text] Modulo final: se le exige el formato que espera quien ha lanzado el pipeline.");
        }

        if (preamble.Count > 0)
            prompt = string.Join("\n\n", preamble) + "\n\n" + prompt;

        if (inputFiles.Count > 0)
        {
            var totalBytes = inputFiles.Sum(b => (long)b.Length);
            var perFile = string.Join(", ", inputFileMetas.Select(m => $"{m.FileName} ({m.ContentType}, {m.FileSize} B)"));
            await ctx.LogInfoAsync(
                $"[Text] {module.ProviderType}/{module.ModelName}: adjuntando {inputFiles.Count} archivo(s) " +
                $"[{perFile}], total {totalBytes} B, prompt {prompt.Length} chars.");
        }

        var aiContext = new AiExecutionContext
        {
            ModuleType = module.ModuleType,
            ModelName = module.ModelName,
            ApiKey = apiKey,
            Input = prompt,
            ProjectContext = ctx.Project.Context,
            PreviousExecutionsSummary = ctx.PreviousSummaryContext,
            MandatoryRules = ctx.MandatoryRules,
            SuppressedRuleKeys = ctx.SuppressedRuleKeys,
            VariablesBlock = ctx.VariablesBlock,
            PastExecutionsLearning = ctx.PastExecutionsLearning,
            Configuration = ctx.Config,
            InputFiles = inputFiles.Count > 0 ? inputFiles : null,
            InputFileMetas = inputFileMetas.Count > 0 ? inputFileMetas : null,
            CancellationToken = ctx.CancellationToken,
        };

        StepPayloadBuilder.RecordSentPayload(ctx, aiContext, module.ProviderType);

        var result = await provider.ExecuteAsync(aiContext);
        if (!result.Success)
            return ModuleResult.Failed(result.Error ?? "Error en generacion de texto");

        var rawText = result.TextOutput ?? "";
        var stepOutput = new StepOutput
        {
            Type = "text",
            Content = rawText,
            Metadata = result.Metadata ?? new(),
        };

        var producedFiles = new List<ProducedFile>();
        if (!string.IsNullOrEmpty(rawText))
        {
            producedFiles.Add(new ProducedFile
            {
                Data = System.Text.Encoding.UTF8.GetBytes(rawText),
                FileName = "output.txt",
                ContentType = "text/plain",
            });
        }

        return ModuleResult.Completed(stepOutput, result.EstimatedCost, producedFiles);
    }

    /// <summary>
    /// Cuantos prompts de imagen debe escribir este modulo: lo que diga su propia
    /// config ("imageCount", que fija el usuario) o, si no lo dice, cuantas
    /// imagenes pide el modulo de imagen conectado a su salida. Solo se miran los
    /// destinos directos; con modulos intermedios hay que ponerlo a mano.
    /// </summary>
    /// <summary>
    /// Instrucciones (<see cref="Server.Services.ShopifyStore.ShopifyInstructions"/>) de cada modulo
    /// Shopify conectado a la salida, con las acciones que ese modulo tiene permitidas.
    /// </summary>
    private static List<string> ResolveShopifyInstructions(ModuleExecutionContext ctx) =>
        ctx.Node.OutputPorts
            .SelectMany(p => p.Connections)
            .Select(c => c.TargetNode)
            .Where(n => n is not null && n.ModuleType == ShopifyModuleHandler.Type)
            .DistinctBy(n => n.ModuleId)
            .Select(n => Server.Services.ShopifyStore.ShopifyInstructions.For(
                Server.Services.ShopifyStore.ShopifyActions.AllowedFromJson(n.AiModule.Configuration, n.ProjectModule.Configuration)))
            .Distinct()
            .ToList();

    private static int ResolvePlannedImageCount(ModuleExecutionContext ctx)
    {
        var configured = ctx.GetConfigInt("imageCount", 0);
        if (configured > 1) return Math.Min(configured, MultiImagePrompt.MaxImages);

        return ctx.Node.OutputPorts
            .SelectMany(p => p.Connections)
            .Select(c => c.TargetNode)
            .Where(n => n is not null && n.ModuleType == "Image")
            .DistinctBy(n => n.ModuleId)
            .Select(n => MultiImagePrompt.ReadImageCountFromJson(
                n.AiModule.Configuration, n.ProjectModule.Configuration))
            .DefaultIfEmpty(1)
            .Max();
    }
}
