namespace Client.Models;

// ── Build Info ──
// Los tres ultimos campos alimentan el tooltip del pie, que es lo que hace falta
// cuando el SHA que se ve no cuadra con el que se espera: el hash entero, de
// donde sale el sello (imagen o entorno) y la fecha del binario en ejecucion,
// que delata un contenedor que no se ha reconstruido.
public record BuildInfoResponse(
    string CommitHash,
    string BuildDate,
    string? CommitFull = null,
    string? Source = null,
    string? RuntimeBuilt = null);

// ── Auth ──
public record RegisterRequest(string Email, string Password);
public record LoginRequest(string Email, string Password, bool RememberMe = false);
public record AuthResponse(string Email, Guid AccountId, string? DbName);

// ── ApiKey ──
public record CreateApiKeyRequest(string Name, string ProviderType, string Key);
public record UpdateApiKeyRequest(string Name, string ProviderType, string? Key);
public record ApiKeyResponse(Guid Id, string Name, string ProviderType, DateTime CreatedAt, DateTime UpdatedAt, int ModulesCount);

/// <summary>Estado de la cuenta de una credencial. State es null si aun no se ha comprobado.</summary>
public record ProviderAccountResponse(Guid SourceId, string SourceType, string Name, string Provider,
    string? State, bool IsAlert, string? Message, long? Remaining, long? Limit, string? Unit, string? Plan,
    DateTime? RenewsAt, DateTime? CheckedAt, decimal? Spend30Days, List<ScheduledUse> ScheduledUses);

/// <summary>Pipeline programado que va a usar una credencial.</summary>
public record ScheduledUse(Guid ProjectId, string ProjectName, DateTime NextRunAt);

// ── Uso ──
public record UsageTotals(int Calls, int Failed, long InputTokens, long OutputTokens, long CachedInputTokens,
    int Images, long Characters, decimal VideoSeconds, int WebSearches, decimal Cost);
public record UsageKey(Guid? ApiKeyId, string? Name, UsageTotals Totals);
public record UsageProvider(string Provider, UsageTotals Totals, int Models, List<UsageKey> Keys);
public record UsageModel(string Provider, string Model, string? DisplayName, string Kind, UsageTotals Totals);
public record UsageDay(DateOnly Day, UsageTotals Totals, Dictionary<string, decimal> CostByProvider);
/// <summary>Name es null si el pipeline ya no existe.</summary>
public record UsagePipeline(Guid? ProjectId, string? Name, UsageTotals Totals);
public record UsageOrigin(string Source, UsageTotals Totals);
/// <summary>Previous es el mismo numero de dias justo antes; Since, la fecha del primer registro.</summary>
public record UsageReport(DateOnly From, DateOnly To, DateTime? Since, UsageTotals Totals, UsageTotals Previous,
    List<UsageProvider> Providers, List<UsageModel> Models, List<UsageDay> Days, List<UsagePipeline> Pipelines,
    List<UsageOrigin> Origins);

/// <summary>
/// Estado de un modelo del catalogo. <paramref name="Status"/> es "active",
/// "deprecated" o "retired"; <paramref name="Available"/> es null cuando no se ha
/// podido preguntar al proveedor, que no es lo mismo que "no disponible".
/// </summary>
public record ModelLifecycleResponse(
    string Id, string Provider, string Status, string? ShutdownDate,
    int? DaysUntilShutdown, string? ReplacementId, string? Note,
    bool? Available, bool? PriceIsExact);

/// <summary>
/// Tarifa de un modelo. <paramref name="Kind"/> ("text" o "image") dice qué campos
/// vienen rellenos: los de tokens o los de coste por imagen.
/// </summary>
/// <param name="Capabilities">
/// Etiquetas de lo que sabe hacer el modelo ("text", "vision", "reasoning",
/// "streaming", "image-generation"...). La pantalla las cruza con el precio para
/// poder filtrar por "lo que necesito" antes de comparar cuanto cuesta.
/// </param>
/// <param name="ContextTokens">
/// Ventana de contexto en tokens; null en imagen, audio y diseño, donde no aplica.
/// </param>
/// <param name="PromptChars">
/// Longitud máxima del prompt en caracteres que acepta la API. Es el límite contra el
/// que el servidor recorta antes de llamar; null cuando el modelo no declara uno.
/// </param>
public record ModelPriceResponse(
    string Id, string DisplayName, string Provider, string Kind,
    decimal? InputPerMTok, decimal? OutputPerMTok,
    decimal? ImageLow, decimal? ImageMedium, decimal? ImageHigh,
    decimal? AuxAmount, string? AuxUnit, string? AuxNote,
    string ModuleType,
    ModelLifecycleResponse Lifecycle,
    string[]? Capabilities = null,
    int? ContextTokens = null,
    int? PromptChars = null)
{
    /// <summary>Capacidades del modelo, nunca null: la lista vacia es "no se sabe".</summary>
    public string[] Caps => Capabilities ?? [];

    /// <summary>Coste de una ejecución con los tokens indicados.</summary>
    public decimal CostFor(int inputTokens, int outputTokens) =>
        (InputPerMTok ?? 0m) * inputTokens / 1_000_000m
        + (OutputPerMTok ?? 0m) * outputTokens / 1_000_000m;
}

// ── Opciones de los modelos de video ──

/// <summary>
/// Lo que se puede configurar de un modelo de video (duraciones, resoluciones con
/// sus formatos, audio y extras). Lo sirve el servidor, que es donde viven los
/// limites de cada API: asi el formulario no puede ofrecer una combinacion que el
/// proveedor rechace.
/// </summary>
/// <param name="Audio">"none", "optional" o "always".</param>
/// <param name="NegativePromptChars">Tope del prompt negativo; 0 = no lo admite.</param>
public record VideoModelOptionsResponse(
    string ModelId,
    int[] Durations,
    int DefaultDuration,
    VideoResolutionResponse[] Resolutions,
    string DefaultResolution,
    string Audio,
    int NegativePromptChars,
    bool Seed,
    bool PromptEnhance,
    bool FrameInterpolation,
    VideoChoiceResponse[] Qualities,
    string? DefaultQuality)
{
    public VideoResolutionResponse? FindResolution(string? id) =>
        Resolutions.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Duraciones que admite el modelo a esa resolucion.</summary>
    public int[] DurationsFor(string? resolutionId) =>
        FindResolution(resolutionId)?.Durations ?? Durations;
}

/// <param name="Durations">Duraciones a esta resolucion, si son menos que las del modelo.</param>
/// <param name="PerSecondUsd">Tarifa estimada por segundo a esta resolucion, sin audio.</param>
/// <param name="PerSecondWithAudioUsd">Con audio, si cuesta distinto; null = igual.</param>
public record VideoResolutionResponse(string Id, string Label, string[] Aspects, int[]? Durations,
    decimal? PerSecondUsd = null, decimal? PerSecondWithAudioUsd = null)
{
    /// <summary>Tarifa por segundo con o sin audio; null si no hay tarifa.</summary>
    public decimal? RateFor(bool audio) => audio && PerSecondWithAudioUsd is { } withAudio ? withAudio : PerSecondUsd;
}

public record VideoChoiceResponse(string Value, string Label);

// ── Deteccion de cambios en el catalogo de modelos ──

/// <summary>
/// Un cambio detectado por el escaneo. <paramref name="ChangeType"/> es "new_model",
/// "provider_new_model", "price_change", "lifecycle_change", "availability_change"
/// o "removed_model".
/// </summary>
public record ModelScanChangeResponse(
    Guid Id, Guid ScanId, string ModelId, string Provider, string ChangeType,
    string? Field, string? OldValue, string? NewValue, string? Note, DateTime DetectedAt);

/// <param name="IsBaseline">
/// Primera pasada del tenant: solo deja la foto inicial, sin generar historico —
/// si no, los 72 modelos del catalogo apareceran como "nuevos" el primer dia.
/// </param>
public record ModelScanRunResponse(
    Guid Id, DateTime StartedAt, DateTime? FinishedAt, string Status, string Trigger,
    int ModelsScanned, int ChangesDetected, int NewModels, int PriceChanges,
    string? ProvidersQueried, bool IsBaseline, string? Error);

/// <summary>Resultado de lanzar el escaneo desde la pantalla: la ejecucion y lo que encontro.</summary>
public record ModelScanResultResponse(
    ModelScanRunResponse Run, List<ModelScanChangeResponse> Changes);

/// <summary>Historico: ultimas ejecuciones del servicio y ultimos cambios detectados.</summary>
public record ModelScanHistoryResponse(
    ModelScanRunResponse? LastRun,
    List<ModelScanRunResponse> Runs,
    List<ModelScanChangeResponse> Changes);

// ── Rule ──
public record CreateRuleRequest(string Title, string Content, bool IsActive = true, int SortOrder = 0);
public record UpdateRuleRequest(string Title, string Content, bool IsActive, int SortOrder);
public record RuleResponse(Guid Id, string Title, string Content, bool IsActive, int SortOrder, DateTime CreatedAt, DateTime UpdatedAt);
// ── RuleException: saca a un modulo del catalogo de una regla (constante o propia) ──
public record CreateRuleExceptionRequest(string RuleKey, Guid AiModuleId);
public record RuleExceptionResponse(Guid Id, string RuleKey, Guid AiModuleId, string AiModuleName, DateTime CreatedAt);

// ── AiModule ──
public record CreateAiModuleRequest(
    string Name, string? Description, string ProviderType,
    string ModuleType, string ModelName, Guid? ApiKeyId, string? Configuration);
// Duplicado de un modulo: lo que no venga se hereda del original (y la copia se lleva
// su historial de prompts y sus excepciones de regla).
public record DuplicateAiModuleRequest(string? Name, string? Description, string? Configuration,
    string? ModelName = null);
public record UpdateAiModuleApiKeyRequest(Guid? ApiKeyId);
public record AiModuleResponse(
    Guid Id, string Name, string? Description, string ProviderType,
    string ModuleType, string ModelName, Guid? ApiKeyId, string? ApiKeyName,
    string? Configuration, bool IsEnabled, DateTime CreatedAt, DateTime UpdatedAt);
// Uso de un modulo de catalogo a traves de los proyectos (para advertir antes de editar).
public record ModuleUsageResponse(int ProjectCount, List<string> ProjectNames);
// Demostracion de una voz de texto a voz con los valores del formulario.
public record VoicePreviewRequest(Guid? ApiKeyId, string ModelName, string? Voice, double? Speed, string? VoiceInstructions);
// Voz elegible de ElevenLabs. Group: "premade" (predeterminadas de ElevenLabs), "account"
// (las demas de la cuenta) o "library" (biblioteca publica; OwnerId hace falta para
// anadirla a la cuenta al usarla).
// PreviewModel: modelo con el que se grabo la muestra, si ElevenLabs lo dice.
// Vista previa real de subtitulos: tira PNG (data URI) con un fotograma por palabra.
public record SubtitlePreviewResponse(int Frames, int Width, int Height, string Image);
public record VoiceOptionResponse(string Id, string Label, string Group, string? PreviewUrl, string? OwnerId,
    string? PreviewModel = null, bool NeedsPaidPlan = false)
{
    public bool IsLibrary => Group == "library";
    public bool IsPremade => Group == "premade";
}
// Valor de un filtro de la biblioteca de ElevenLabs (acento o uso) y cuantas voces lo tienen.
public record VoiceFacetResponse(string Value, int Count);
public record VoiceListResponse(
    List<VoiceOptionResponse> Voices, List<VoiceFacetResponse> Accents, List<VoiceFacetResponse> UseCases);
public record ReassignProjectModuleRequest(Guid AiModuleId);

// ── ProjectGroup: el "Proyecto" de alto nivel que agrupa pipelines ──
public record CreateProjectGroupRequest(string Name, string? Description);
public record UpdateProjectGroupRequest(string Name, string? Description);
public record AddProjectsToGroupRequest(List<Guid> ProjectIds);
// Mueve un pipeline: null lo deja sin agrupar.
public record SetProjectGroupRequest(Guid? ProjectGroupId);
public record ProjectGroupResponse(
    Guid Id, string Name, string? Description, int SortOrder,
    DateTime CreatedAt, DateTime UpdatedAt, int PipelineCount = 0);

// ── Project ──
// ProjectGroupId es opcional: permite crear el pipeline ya dentro de un proyecto.
// ProjectType: "Normal" (por defecto) o "Trigger"; TriggerType solo aplica a Trigger.
public record CreateProjectRequest(string Name, string? Description, string? Context, bool IsTestProject = false,
    Guid? ProjectGroupId = null, string? ProjectType = null, string? TriggerType = null);
// IsTestProject es opcional: null deja la marca de proyecto de prueba como estaba.
public record UpdateProjectRequest(string Name, string? Description, string? Context, bool? IsTestProject = null);
public record SetProjectPinRequest(bool IsPinned);
public record UpcomingRunResponse(
    int Index, DateTime RunAtUtc, Guid? PlannedPromptId, string? PlannedPromptContent,
    Dictionary<string, string>? Variables = null);
public record UpcomingRunsResponse(
    bool HasSchedule, bool IsEnabled, bool UsesPromptQueue,
    string? CronExpression, string? TimeZone,
    List<UpcomingRunResponse> Runs);
public record ProjectResponse(Guid Id, string Name, string? Description, string? Context, DateTime CreatedAt, DateTime UpdatedAt, bool IsPinned = false, bool IsTestProject = false, Guid? ProjectGroupId = null,
    string ProjectType = "Normal", string? TriggerType = null);

// ── Tipo de pipeline y trigger ──
public record TriggerTypeResponse(string Id, string Label, string Description);
public record UpdateProjectTriggerRequest(string ProjectType, string? TriggerType, string? TriggerConfig);
public record TriggerStatusResponse(DateTime? BaselineAt, DateTime? LastCheckedAt, DateTime? LastFiredAt, string? LastError);
public record ProjectTriggerResponse(string ProjectType, string? TriggerType, string? TriggerConfig,
    TriggerStatusResponse? Status);
public record DriveFolderCheckRequest(Guid ApiKeyId, string Folder);
public record DriveFolderCheckResponse(string FolderId, string FolderName, int FileCount, string ServiceAccountEmail);
public record DriveFolderEntryResponse(string Id, string Name, bool IsSharedDrive);
public record DriveFolderListResponse(List<DriveFolderEntryResponse> Folders, string ServiceAccountEmail);
/// <summary>Carpeta elegida en el explorador: su ID y la ruta para mostrarla.</summary>
public record DriveFolderPick(string Id, string Path);
// ── Papelera de pipelines ──
public record TrashedProjectResponse(
    Guid Id, string Name, string? Description, bool IsTestProject,
    Guid? ProjectGroupId, string? ProjectGroupName,
    DateTime CreatedAt, DateTime DeletedAt, int ModuleCount, int ExecutionCount);

public record ProjectDetailResponse(
    Guid Id, string Name, string? Description, DateTime CreatedAt, DateTime UpdatedAt,
    List<ProjectModuleResponse> Modules,
    string? GraphLayout = null,
    List<ModuleConnectionResponse>? Connections = null,
    string ProjectType = "Normal", string? TriggerType = null)
{
    // Context needs to be mutable (set after save)
    public string? Context { get; set; }
}

// ── ProjectModule ──
public record AddProjectModuleRequest(Guid AiModuleId, string? StepName, string? Configuration);
public record UpdateProjectModuleRequest(string? StepName, string? Configuration, bool IsActive);
public record ProjectModuleResponse(
    Guid Id, Guid AiModuleId, string AiModuleName, string ModuleType, string ModelName,
    string? StepName, string? Configuration, bool IsActive,
    double PosX = 0, double PosY = 0,
    List<OrchestratorOutputResponse>? OrchestratorOutputs = null,
    Guid? SubProjectId = null, SubProjectSummaryDto? SubProject = null);

// ── Sub-proyectos encadenados ──
public record AddSubProjectRequest(Guid SubProjectId, string? StepName);
public record SubProjectSummaryDto(Guid Id, string Name, List<SubProjectStepDto> Steps);
public record SubProjectStepDto(string Name, string ModuleType);

// ── ModuleConnection ──
public record ModuleConnectionResponse(Guid Id, Guid FromModuleId, string FromPort, Guid ToModuleId, string ToPort, string? Format = null);
public record SaveGraphRequest(List<NodePositionEntry> Positions, List<ConnectionEntry> Connections, List<SceneCountEntry>? SceneCounts = null, List<ModuleConfigEntry>? ModuleConfigs = null);
public record ModuleConfigEntry(Guid ModuleId, string Key, string Value);
public record NodePositionEntry(Guid ModuleId, double PosX, double PosY);
public record ConnectionEntry(Guid FromModuleId, string FromPort, Guid ToModuleId, string ToPort, string? Format = null);
public record SceneCountEntry(Guid ModuleId, int SceneCount);

// ── Pipeline execution visualization ──
public record StepExecutionStatus(Guid ProjectModuleId, string Status);
public record ExecutionLogEntry(string Level, string Message, Guid? ProjectModuleId, string? ModuleName, DateTime Timestamp);

// ── Variables del pipeline ──
/// <summary>Variable declarada por el proyecto; su valor se fija en cada ejecucion.
/// <c>Type</c> decide como se pide ese valor: texto libre o elegido de una lista.</summary>
public record ProjectVariableResponse(
    Guid Id, Guid ProjectId, string Key, string? Description,
    int SortOrder, DateTime CreatedAt, DateTime UpdatedAt,
    string Type = ProjectVariableTypes.Text, Guid? SourceModuleId = null);
public record CreateProjectVariableRequest(
    string Key, string? Description = null, int SortOrder = 0,
    string? Type = null, Guid? SourceModuleId = null);
public record UpdateProjectVariableRequest(
    string Key, string? Description = null, int SortOrder = 0,
    string? Type = null, Guid? SourceModuleId = null);

/// <summary>Carpetas de un nodo Directorio de archivos del pipeline.</summary>
public record DirectoryFoldersResponse(
    Guid ModuleId, string ModuleName, List<string> Folders);

/// <summary>
/// Tipos de variable, en los mismos valores que guarda el servidor. El tipo no cambia
/// lo que reciben los modulos (siempre el valor como texto): cambia como se pide.
/// </summary>
public static class ProjectVariableTypes
{
    public const string Text = "text";
    public const string Folder = "folder";

    public static bool IsFolder(string? type) =>
        string.Equals(type, Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Etiqueta para la interfaz.</summary>
    public static string Label(string? type) =>
        IsFolder(type) ? "Carpeta de la biblioteca" : "Texto";
}

// ── Execution ──
public record ExecuteProjectRequest(
    string? UserInput, bool UseHistory = true, Dictionary<string, string>? Variables = null);
public record RetryFromModuleRequest(Guid ProjectModuleId, string? Comment);
public record OrchestratorReviewRequest(bool Approved, string? Comment);
public record CheckpointReviewRequest(bool Approved);

// ── OrchestratorOutput ──
public record OrchestratorOutputRequest(string Label, string Prompt, string DataType, int SortOrder);
public record OrchestratorOutputResponse(Guid Id, string OutputKey, string Label, string Prompt,
    string DataType, int SortOrder);
public record ExecutionResponse(
    Guid Id, Guid ProjectId, string Status, string WorkspacePath,
    DateTime CreatedAt, DateTime? CompletedAt, string? UserInput,
    decimal TotalEstimatedCost,
    Dictionary<string, string>? Variables = null);
public record ExecutionDetailResponse(
    Guid Id, Guid ProjectId, string Status, string WorkspacePath,
    DateTime CreatedAt, DateTime? CompletedAt, string? UserInput,
    decimal TotalEstimatedCost,
    List<StepExecutionResponse> Steps,
    Dictionary<string, string>? Variables = null);
public record StepExecutionResponse(
    Guid Id, Guid ProjectModuleId, string ModuleName, string ModuleType,
    string Status, string? InputData, string? OutputData, string? ErrorMessage,
    DateTime CreatedAt, DateTime? CompletedAt, decimal EstimatedCost,
    List<ExecutionFileResponse> Files);
public record ExecutionFileResponse(
    Guid Id, string FileName, string ContentType, string FilePath,
    string Direction, long FileSize, DateTime CreatedAt);
public record ExecutionFeedbackResponse(
    Guid Id, Guid ExecutionId, Guid? StepExecutionId, Guid? ProjectModuleId,
    string Rating, string? Comment, string Source, DateTime CreatedAt);

// ── Aprendizaje ──
public record AnalystModelOption(string Provider, string ModelName, string DisplayName, bool Multimodal);
public record LearningConfigResponse(bool Enabled, string? Provider, string? ModelName, bool Multimodal, bool IsDefault);
public record UpdateLearningConfigRequest(bool Enabled, string? Provider, string? ModelName);
public record LearningDocResponse(string Content, string? ActiveLearningsJson, DateTime? UpdatedAt,
    List<LearningEntryResponse> Entries);
public record LearningEntryResponse(
    Guid Id, Guid ExecutionId, string AnalystModel, string? UserComment,
    string? AttributionsJson, string? ImageCritique, string? Conclusion,
    string DocAction, string? DocChange, string Status, string? Error, DateTime CreatedAt);

// ── Execution Logs ──
public record ExecutionLogResponse(
    string Level, string Message, Guid? ProjectModuleId, string? ModuleName, DateTime Timestamp);

// ── Orchestrator Task Progress ──
public record OrchestratorTaskProgressEntry(
    string TaskId, string Description, string ModuleName, string ModuleType,
    int Order, string Status, string? FileUrl, string? ContentType,
    string? ErrorMessage, DateTime Timestamp);

// ── Buffer (canales disponibles para una cuenta) ──
public record BufferChannelDto(string Id, string Name, string Service);

// ── Conexiones de redes sociales (Buffer) reutilizables ──
public record SocialConnectionResponse(Guid Id, string Name, string Platform,
    string ChannelId, string? ChannelName, DateTime CreatedAt, DateTime UpdatedAt, int ProjectCount);
public record CreateSocialConnectionRequest(string Name, string Platform,
    string ApiKey, string ChannelId, string? ChannelName);
public record UpdateSocialConnectionRequest(string Name, string Platform,
    string? ApiKey, string ChannelId, string? ChannelName);

// ── Conexiones de mensajeria (Telegram) reutilizables ──
public record MessagingConnectionResponse(Guid Id, string Name, string Provider,
    string ChatId, DateTime CreatedAt, DateTime UpdatedAt, int ProjectCount);
public record CreateMessagingConnectionRequest(string Name, string Provider,
    string BotToken, string ChatId);
public record UpdateMessagingConnectionRequest(string Name, string Provider,
    string? BotToken, string ChatId);

// ── Conexiones de Shopify reutilizables (client credentials grant) ──
public record ShopifyConnectionResponse(Guid Id, string Name, string ShopDomain,
    DateTime CreatedAt, DateTime UpdatedAt, int ProjectCount);
public record CreateShopifyConnectionRequest(string Name, string ShopDomain, string ClientId, string ClientSecret);
public record UpdateShopifyConnectionRequest(string Name, string ShopDomain, string? ClientId, string? ClientSecret);
public record ShopifyBlogDto(string Id, string Title, string? Handle);
public record ShopifyConnectionCheckDto(string ShopName, string ShopDomain, string Currency, List<string> Scopes);
public record ShopifyActionDto(string Id, string Label, string Group, bool IsWrite, string Scopes, string Description);
public record ShopifyModuleSpecDto(List<ShopifyActionDto> Actions, List<string> Allowed, string Instructions, string Format);

// ── Google Search Console: propiedades visibles para la cuenta de servicio ──
public record SearchConsoleSiteDto(string SiteUrl, string PermissionLevel);
public record AmazonMarketplaceParticipationDto(string MarketplaceId, string Name, string CountryCode, string Currency, bool IsParticipating);

// ── Asignacion de conexiones a un proyecto ──
public record ProjectConnectionsDto(Guid? InstagramConnectionId, Guid? TikTokConnectionId,
    Guid? PinterestConnectionId, Guid? ThreadsConnectionId, Guid? TelegramConnectionId,
    Guid? ShopifyConnectionId);

// ── Module Files ──
// PublicUrl: URL con la que nuestro servidor expone el fichero, o null si no lo
// expone. Solo la trae la biblioteca (/api/module-files), y solo para ficheros
// de un nodo Directorio declarados en su indice.
public record ModuleFileResponse(
    Guid Id, Guid ProjectModuleId, string ModuleName, Guid ProjectId, string ProjectName,
    string? StepName, string FileName, string ContentType, long FileSize, DateTime CreatedAt,
    string? PublicUrl = null);

// ── Directorio de archivos ──
public record DirectoryIndexEntryResponse(
    string Path, string Folder, string Name, string Description, string Url, string Source);

public record DirectoryIndexPreviewResponse(
    bool IsValid, string? BaseUrl, string IndexUrl,
    List<string> Folders, List<DirectoryIndexEntryResponse> Files, List<string> Errors);

// ── Schedule ──
public record CreateScheduleRequest(string CronExpression, string TimeZone, string? UserInput, bool UseHistory = true, bool UsePromptQueue = false, Dictionary<string, string>? Variables = null, bool AutoPlanTopics = false);
public record UpdateScheduleRequest(string CronExpression, string TimeZone, string? UserInput, bool IsEnabled, bool UseHistory = true, bool UsePromptQueue = false, Dictionary<string, string>? Variables = null, bool AutoPlanTopics = false);
public record ScheduleResponse(
    Guid Id, Guid ProjectId, bool IsEnabled, string CronExpression, string TimeZone,
    string? UserInput, bool UseHistory, bool UsePromptQueue,
    DateTime? LastRunAt, DateTime? NextRunAt,
    DateTime CreatedAt, DateTime UpdatedAt,
    Dictionary<string, string>? Variables = null, bool AutoPlanTopics = false,
    DateTime? LastSkippedAt = null, string? LastSkipReason = null);

// ── Prompt Builder ──
public record PromptBuilderModelOption(string Provider, string ModelName, string DisplayName);
public record PromptBuilderQuestionsRequest(string ModelName, string TargetKind, string Description);
public record PromptBuilderQuestionsResponse(List<string> Questions);
public record PromptBuilderQaItem(string Question, string Answer);
public record PromptBuilderComposeRequest(string ModelName, string TargetKind, string Description, List<PromptBuilderQaItem> Answers);
public record PromptBuilderComposeResponse(string Prompt);
public record PromptBuilderAddRequest(string ModelName, string TargetKind, string CurrentPrompt, string Addition);
public record PromptBuilderAddResponse(string Prompt, List<string> Warnings);

// ── Historial de versiones de prompts ──
public record PromptVersionResponse(Guid Id, string Field, string Content, string Source, DateTime CreatedAt);

// ── Planned Prompts ──
public record GeneratePlannedPromptsRequest(string ModelName, int Count, string Instructions, bool ReplaceExisting = false);
public record PlannerModelOption(string Provider, string ModelName, string DisplayName);
public record CreatePlannedPromptRequest(string Content, Dictionary<string, string>? Variables = null, string? Topic = null);
/// <param name="Topic">Titulo del tema. Null lo deja como estaba; vacio lo quita.</param>
public record UpdatePlannedPromptRequest(
    string Content, Dictionary<string, string>? Variables = null, string? Topic = null);
public record ReorderPlannedPromptsRequest(List<Guid> OrderedIds);
public record DraftPlannedPromptRequest(
    string ModelName, string Idea, string? Content = null,
    Dictionary<string, string>? Variables = null);
public record PlannedPromptDraftResponse(string Content, Dictionary<string, string> Variables);
public record PlannedPromptResponse(
    Guid Id, Guid ProjectId, int OrderIndex, string Content, string Status,
    DateTime CreatedAt, DateTime UpdatedAt, DateTime? UsedAt, Guid? ExecutionId,
    Dictionary<string, string>? Variables = null, string? Topic = null);

// ── Motor de tematicas (docs/MOTOR_TEMATICAS.md) ──
public record SaveThemeEngineRequest(Guid EngineProjectId, int Count, string? Brief, bool AutoRefill = true);
public record ThemeEngineResponse(
    Guid EngineProjectId, string EngineName, int Count, string? Brief, bool AutoRefill, bool IsRunning,
    string? Problem, DateTime? LastRunAt, int LastAddedCount, string? LastError, List<string> LastDiscarded,
    DateTime? NextAttemptAt);
/// <summary>Lo que recibira el motor y lo que se le exige, para revisarlo antes de asignarlo.</summary>
public record ThemeEnginePreviewResponse(string Input, string Contract);

// ── Structured Output ──
public class StepOutputDto
{
    public string? Type { get; set; }
    public string? Content { get; set; }
    public string? Summary { get; set; }
    public List<OutputItemDto>? Items { get; set; }
    public List<OutputFileDto>? Files { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
}

public class OutputItemDto
{
    public string Content { get; set; } = "";
    public string? Label { get; set; }
}

public class OutputFileDto
{
    public Guid FileId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long FileSize { get; set; }
    public string? RevisedPrompt { get; set; }
}

// ── Agentes (docs/AGENTES.md) ──
public record AgentSummaryResponse(Guid Id, string Name, string? Role, bool IsEnabled, bool WakeEnabled,
    string? WakeCron, string TimeZone, DateTime? NextWakeAt, DateTime? LastWakeAt, int SkillCount,
    bool HasTelegram, bool RequireApproval, int PendingApprovals, DateTime UpdatedAt);
public record AgentSkillResponse(Guid Id, Guid ProjectId, string ProjectName, int? MaxRunsPerDay, int UsedToday,
    string? Description, DateTime? DescriptionUpdatedAt, bool DescriptionStale);
public record AgentDetailResponse(Guid Id, string Name, string? Role, string? Tasks, string? Responsibilities,
    string? ExtraInstructions, string? ModelProvider, string? ModelName, bool RequireApproval,
    Guid? MessagingConnectionId, bool WakeEnabled, string? WakeCron, string TimeZone,
    DateTime? NextWakeAt, DateTime? LastWakeAt, bool IsEnabled, List<AgentSkillResponse> Skills);
public record SaveAgentRequest(string Name, string? Role, string? Tasks, string? Responsibilities,
    string? ExtraInstructions, string? ModelProvider, string? ModelName, bool RequireApproval,
    Guid? MessagingConnectionId, bool WakeEnabled, string? WakeCron, string? TimeZone, bool IsEnabled = true);
public record AddAgentSkillRequest(Guid ProjectId, int? MaxRunsPerDay);
public record UpdateAgentSkillRequest(int? MaxRunsPerDay);
public record AgentMessageResponse(Guid Id, string Role, string Content, DateTime CreatedAt);
public record AgentRunResponse(Guid Id, Guid ProjectId, string ProjectName, string Status, string? Prompt,
    string? Reason, string? Error, Guid? ExecutionId, DateTime CreatedAt, DateTime? FinishedAt);
public record AgentChangeResponse(Guid Id, Guid ProjectId, string ProjectName, string Type, string Summary,
    string? Reason, string Status, string? Error, DateTime CreatedAt, DateTime? ResolvedAt);
public record AgentActivityResponse(List<AgentMessageResponse> Messages, List<AgentRunResponse> Runs,
    List<AgentChangeResponse>? Changes = null);
public record AgentChatRequest(string Message);
public record AgentChatResponse(string Reply);
public record AgentApprovalRequest(bool Approved);
public record SkillDescriptionResponse(Guid ProjectId, string? Description, DateTime? UpdatedAt, bool Stale);
public record UpdateSkillDescriptionRequest(string? Description);
public record AgentSettingsResponse(string? DescriptionProvider, string? DescriptionModel,
    string? DefaultProvider, string? DefaultModel, string? EffectiveDescriptionModel, string? EffectiveDefaultModel);
public record SaveAgentSettingsRequest(string? DescriptionProvider, string? DescriptionModel,
    string? DefaultProvider, string? DefaultModel);
