using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Server;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.Ai;
using Server.Services.Ai.Handlers;
using Server.Hubs;
using Server.Services.Usage;

var builder = WebApplication.CreateBuilder(args);
const long MaxModuleUploadSize = 512L * 1024 * 1024;

builder.WebHost.ConfigureKestrel(opt =>
{
    opt.Limits.MaxRequestBodySize = MaxModuleUploadSize;
});

builder.Services.Configure<FormOptions>(opt =>
{
    opt.MultipartBodyLengthLimit = MaxModuleUploadSize;
});

// --- Database ---
builder.Services.AddDbContext<CoreDbContext>(opt =>
    opt.UseNpgsql(builder.Configuration.GetConnectionString("Core")));

// --- Identity ---
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(opt =>
{
    opt.Password.RequireDigit = false;
    opt.Password.RequireUppercase = false;
    opt.Password.RequireNonAlphanumeric = false;
    opt.Password.RequiredLength = 6;
    opt.User.RequireUniqueEmail = true;
})
.AddEntityFrameworkStores<CoreDbContext>()
.AddDefaultTokenProviders();

// --- Cookie auth ---
builder.Services.ConfigureApplicationCookie(opt =>
{
    opt.Cookie.HttpOnly = true;
    // SameSite=None requires Secure (HTTPS). Use Lax for same-origin behind reverse proxy.
    var isProduction = builder.Environment.IsProduction();
    opt.Cookie.SameSite = isProduction ? SameSiteMode.Lax : SameSiteMode.None;
    opt.Cookie.SecurePolicy = isProduction ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    opt.Events.OnRedirectToLogin = ctx =>
    {
        ctx.Response.StatusCode = 401;
        return Task.CompletedTask;
    };
    opt.Events.OnRedirectToAccessDenied = ctx =>
    {
        ctx.Response.StatusCode = 403;
        return Task.CompletedTask;
    };
});

// --- Services ---
builder.Services.AddScoped<IAccountService, AccountService>();
builder.Services.AddSingleton<ITenantDbContextFactory, TenantDbContextFactory>();

// --- AI Providers ---
builder.Services.AddSingleton<IAiProvider, OpenAiProvider>();
builder.Services.AddSingleton<IAiProvider, AnthropicProvider>();
builder.Services.AddSingleton<IAiProvider, LeonardoProvider>();
builder.Services.AddSingleton<IAiProvider, GeminiProvider>();
builder.Services.AddSingleton<IAiProvider, GrokProvider>();
builder.Services.AddSingleton<IAiProvider, ElevenLabsProvider>();
builder.Services.AddSingleton<AiUsageRecorder>();
builder.Services.AddSingleton<IAiProviderRegistry, AiProviderRegistry>();
builder.Services.AddTransient<IModuleHandler, StartModuleHandler>();
builder.Services.AddTransient<IModuleHandler, StaticTextModuleHandler>();
builder.Services.AddTransient<IModuleHandler, FileUploadModuleHandler>();
builder.Services.AddTransient<IModuleHandler, FileDirectoryModuleHandler>();
builder.Services.AddTransient<IModuleHandler, TextModuleHandler>();
builder.Services.AddTransient<IModuleHandler, ImageModuleHandler>();
builder.Services.AddTransient<IModuleHandler, AudioModuleHandler>();
builder.Services.AddTransient<IModuleHandler, VideoModuleHandler>();
builder.Services.AddTransient<IModuleHandler, VideoAssemblyModuleHandler>();
builder.Services.AddTransient<IModuleHandler, SubtitlesModuleHandler>();
builder.Services.AddTransient<IModuleHandler, TranscriptionModuleHandler>();
builder.Services.AddTransient<IModuleHandler, EmbeddingsModuleHandler>();
builder.Services.AddTransient<IModuleHandler, OrchestratorModuleHandler>();
builder.Services.AddTransient<IModuleHandler, SceneModuleHandler>();
builder.Services.AddTransient<IModuleHandler, CheckpointModuleHandler>();
builder.Services.AddTransient<IModuleHandler, ConditionalModuleHandler>();
builder.Services.AddTransient<IModuleHandler, InteractionModuleHandler>();
builder.Services.AddTransient<IModuleHandler, DesignModuleHandler>();
builder.Services.AddTransient<IModuleHandler, PublishModuleHandler>();
builder.Services.AddTransient<IModuleHandler, ShopifyBlogModuleHandler>();
builder.Services.AddTransient<IModuleHandler, SearchConsoleModuleHandler>();
builder.Services.AddTransient<IModuleHandler, SocialStatsModuleHandler>();
builder.Services.AddTransient<IModuleHandler, AmazonSellerModuleHandler>();
builder.Services.AddTransient<IModuleHandler, ShopifyModuleHandler>();
builder.Services.AddTransient<IModuleHandler, SubProjectModuleHandler>();
builder.Services.AddHttpClient<Server.Services.Shopify.ShopifyService>();
builder.Services.AddHttpClient<Server.Services.SearchConsole.SearchConsoleService>();
builder.Services.AddHttpClient<Server.Services.AmazonSeller.AmazonSellerService>();
builder.Services.AddHttpClient<Server.Services.GoogleDrive.GoogleDriveService>();
builder.Services.AddHttpClient<Server.Services.Telegram.TelegramService>();
builder.Services.AddHttpClient<Server.Services.Instagram.BufferService>();
builder.Services.AddHttpClient<Server.Services.Instagram.BufferMetricsService>();
builder.Services.AddSingleton<Server.Services.Instagram.BufferImagePoolService>();
builder.Services.AddHttpClient<Server.Services.Canva.CanvaService>();
builder.Services.AddScoped<Server.Services.Telegram.TelegramUpdateHandler>();
// Lo que ejecuta un pipeline desde Telegram corre fuera del bucle de updates.
builder.Services.AddSingleton<Server.Services.Telegram.ITelegramWorkDispatcher, Server.Services.Telegram.BackgroundTelegramWorkDispatcher>();
builder.Services.AddHostedService<Server.Services.Telegram.TelegramPollingService>();
builder.Services.AddHostedService<Server.Services.Scheduler.SchedulerBackgroundService>();
builder.Services.AddHostedService<Server.Services.Scheduler.StaleInteractionResumeService>();
builder.Services.AddHostedService<Server.Services.Scheduler.ThemeEngineBackgroundService>();
builder.Services.AddHostedService<Server.Services.Triggers.TriggerBackgroundService>();
// --- Agentes (docs/AGENTES.md) ---
builder.Services.AddScoped<Server.Services.Agents.SkillDescriptionService>();
builder.Services.AddSingleton<Server.Services.Agents.AgentRuntime>();
builder.Services.AddSingleton<Server.Services.Agents.AgentBotDirectory>();
builder.Services.AddScoped<Server.Services.Agents.AgentTelegramRouter>();
builder.Services.AddHostedService<Server.Services.Agents.AgentSchedulerBackgroundService>();
// --- Saldo y estado de las cuentas de los proveedores (docs/SALDO_PROVEEDORES.md) ---
builder.Services.AddSingleton<Server.Services.ProviderAccounts.ProviderAccountChecker>();
builder.Services.AddSingleton<Server.Services.ProviderAccounts.ProviderAccountService>();
builder.Services.AddHostedService<Server.Services.ProviderAccounts.ProviderAccountBackgroundService>();
builder.Services.AddTransient<IPipelineExecutor, GraphPipelineExecutor>();
builder.Services.AddScoped<IPromptPlannerService, PromptPlannerService>();
builder.Services.AddScoped<ThemeEngineService>();
builder.Services.AddScoped<IPromptBuilderService, PromptBuilderService>();
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IModelAvailabilityService, ModelAvailabilityService>();
builder.Services.AddScoped<IModelCatalogService, ModelCatalogService>();
builder.Services.AddScoped<IModelCatalogScanService, ModelCatalogScanService>();
// Analista de aprendizaje: self-contained (crea su propio DbContext), singleton para
// poder dispararlo en segundo plano tras un abort sin depender del scope de la petición.
builder.Services.AddSingleton<ILearningAnalysisService, LearningAnalysisService>();
builder.Services.AddSingleton<ExecutionCancellationService>();
builder.Services.AddSingleton<IExecutionLogger, SignalRExecutionLogger>();
builder.Services.AddSignalR();

// --- CORS (Blazor Client) ---
builder.Services.AddCors(options =>
{
    options.AddPolicy("BlazorClient", policy =>
    {
        policy.SetIsOriginAllowed(origin =>
              {
                  var uri = new Uri(origin);
                  if (uri.Host == "localhost" || uri.Host == "127.0.0.1")
                      return true;
                  // In production, allow the configured origin (e.g. "http://123.45.67.89")
                  var allowed = builder.Configuration["AllowedOrigin"] ?? "";
                  if (!string.IsNullOrWhiteSpace(allowed))
                      return origin.TrimEnd('/').Equals(allowed.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
                  return false;
              })
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// --- Auth middleware ---
builder.Services.AddAuthorization();

// --- Swagger ---
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseCors("BlazorClient");
app.UseAuthentication();
app.UseAuthorization();
app.UseSwagger();
app.UseSwaggerUI();

// --- Create core DB on startup ---
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
    db.Database.EnsureCreated();

    // Apply pending schema changes for existing core DBs
    try
    {
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""TelegramCorrelations"" (
                ""Id"" uuid NOT NULL PRIMARY KEY,
                ""ExecutionId"" uuid NOT NULL,
                ""ProjectModuleId"" uuid NOT NULL,
                ""TenantDbName"" varchar(200) NOT NULL,
                ""ChatId"" varchar(50) NOT NULL,
                ""CreatedAt"" timestamp with time zone NOT NULL,
                ""IsResolved"" boolean NOT NULL DEFAULT false,
                ""State"" varchar(50) NOT NULL DEFAULT 'waiting'
            )");
        db.Database.ExecuteSqlRaw(@"
            CREATE INDEX IF NOT EXISTS ""IX_TelegramCorrelations_ChatId_IsResolved""
            ON ""TelegramCorrelations"" (""ChatId"", ""IsResolved"")");
        // Migration: add State column for existing tables
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""State"" varchar(50) NOT NULL DEFAULT 'waiting'");
        // Migration: graph interactions are correlated by module id, never by step order or branch.
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""ProjectModuleId"" uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000'");
        db.Database.ExecuteSqlRaw(@"ALTER TABLE ""TelegramCorrelations"" DROP COLUMN IF EXISTS ""StepOrder""");
        db.Database.ExecuteSqlRaw(@"ALTER TABLE ""TelegramCorrelations"" DROP COLUMN IF EXISTS ""BranchId""");
        // Migration: add QueuedMessageData column for interaction queue
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""QueuedMessageData"" text");
        // Migration: add EditStateData column for the out-of-band Edit flow
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""EditStateData"" text");
        // Migration: add ProjectId column for correlations not tied to an execution (planning flow)
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""ProjectId"" uuid");
        // Migracion: correlacion explicita de interacciones (token en los botones, mensaje
        // citado e hilo del chat) para que dos pipelines solapados no se roben las respuestas.
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""Token"" varchar(16)");
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""BotMessageId"" bigint");
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""PreviousPartIds"" text");
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""MessageThreadId"" bigint");
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""TelegramCorrelations"" ADD COLUMN IF NOT EXISTS ""Label"" varchar(200)");
        db.Database.ExecuteSqlRaw(@"
            CREATE INDEX IF NOT EXISTS ""IX_TelegramCorrelations_Token""
            ON ""TelegramCorrelations"" (""Token"")");
        // Respuesta suelta a la espera de que el usuario diga a que interaccion pertenece.
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""TelegramPendingReplies"" (
                ""ChatId"" varchar(50) NOT NULL PRIMARY KEY,
                ""Text"" text NOT NULL,
                ""CreatedAt"" timestamp with time zone NOT NULL
            )");
        // Idempotencia de updates de Telegram: guard compartido para no procesar dos veces
        // el mismo update (reintento de webhook, reproceso de polling o instancias solapadas).
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""ProcessedTelegramUpdates"" (
                ""UpdateKey"" text NOT NULL PRIMARY KEY,
                ""ProcessedAt"" timestamp with time zone NOT NULL
            )");
        db.Database.ExecuteSqlRaw(@"
            CREATE INDEX IF NOT EXISTS ""IX_ProcessedTelegramUpdates_ProcessedAt""
            ON ""ProcessedTelegramUpdates"" (""ProcessedAt"")");
    }
    catch { }
}

// ==================== Helper: resolve tenant DB ====================

static ProjectTriggerResponse ToTriggerResponse(Project project, ProjectTriggerState? state) =>
    new(project.ProjectType, project.TriggerType, project.TriggerConfig,
        state is null ? null : new TriggerStatusResponse(state.BaselineAt, state.LastCheckedAt, state.LastFiredAt, state.LastError));

static async Task<UserDbContext?> ResolveTenantDb(
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory)
{
    var user = await um.GetUserAsync(ctx.User);
    if (user is null) return null;
    var claims = await um.GetClaimsAsync(user);
    var dbName = claims.FirstOrDefault(c => c.Type == "db_name")?.Value;
    if (dbName is null) return null;
    return factory.Create(dbName);
}

/// <summary>
/// Determina si insertar <paramref name="targetProjectId"/> como sub-proyecto de
/// <paramref name="parentProjectId"/> generaria un ciclo. Recorre en anchura las
/// referencias SubProjectId a partir del objetivo; si alcanza el proyecto padre,
/// hay recursion.
/// </summary>
static async Task<bool> WouldCreateSubProjectCycleAsync(
    UserDbContext db, Guid parentProjectId, Guid targetProjectId)
{
    var visited = new HashSet<Guid>();
    var queue = new Queue<Guid>();
    queue.Enqueue(targetProjectId);

    while (queue.Count > 0)
    {
        var current = queue.Dequeue();
        if (current == parentProjectId)
            return true;
        if (!visited.Add(current))
            continue;

        var childRefs = await db.ProjectModules
            .Where(pm => pm.ProjectId == current && pm.SubProjectId != null)
            .Select(pm => pm.SubProjectId!.Value)
            .ToListAsync();
        foreach (var r in childRefs)
            queue.Enqueue(r);
    }

    return false;
}

/// <summary>
/// Registra en el historial las versiones de los prompts (systemPrompt / imagePrompt)
/// de un modulo cuando cambian respecto a su configuracion anterior. La primera vez
/// que se registra un campo, guarda tambien el valor previo como "baseline" para
/// poder restaurarlo. No llama a SaveChanges: las entidades se persisten con el guardado
/// del modulo.
/// </summary>
static async Task RecordPromptVersionsAsync(
    UserDbContext db, Guid moduleId, string? oldConfig, string? newConfig, CancellationToken ct)
{
    foreach (var field in new[] { "systemPrompt", "imagePrompt" })
    {
        var oldVal = ExtractConfigString(oldConfig, field) ?? "";
        var newVal = ExtractConfigString(newConfig, field) ?? "";
        if (oldVal == newVal) continue; // sin cambios en este campo

        var now = DateTime.UtcNow;

        var hasHistory = await db.PromptVersions
            .AnyAsync(v => v.AiModuleId == moduleId && v.Field == field, ct);

        // Semilla del valor previo la primera vez que se registra historial de este campo.
        if (!hasHistory && !string.IsNullOrWhiteSpace(oldVal))
        {
            db.PromptVersions.Add(new PromptVersion
            {
                Id = Guid.NewGuid(),
                AiModuleId = moduleId,
                Field = field,
                Content = oldVal,
                Source = "baseline",
                CreatedAt = now.AddSeconds(-1),
            });
        }

        if (!string.IsNullOrWhiteSpace(newVal))
        {
            db.PromptVersions.Add(new PromptVersion
            {
                Id = Guid.NewGuid(),
                AiModuleId = moduleId,
                Field = field,
                Content = newVal,
                Source = "edit",
                CreatedAt = now,
            });
        }
    }
}

static string? ExtractConfigString(string? config, string prop)
{
    if (string.IsNullOrWhiteSpace(config)) return null;
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(config);
        if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
            doc.RootElement.TryGetProperty(prop, out var v) &&
            v.ValueKind == System.Text.Json.JsonValueKind.String)
            return v.GetString();
    }
    catch { }
    return null;
}

/// <summary>
/// Resolves the full disk path for an execution file, trying multiple strategies
/// to handle legacy absolute paths, relative paths, and path changes across deployments.
/// Returns null if the file cannot be found on disk.
/// </summary>
static string? ResolveFilePath(string mediaRoot, string workspacePath, string filePath, ILogger logger)
{
    // Strategy 1: workspace is relative — combine with mediaRoot
    if (!Path.IsPathRooted(workspacePath))
    {
        var candidate = Path.Combine(mediaRoot, workspacePath, filePath);
        if (File.Exists(candidate)) return candidate;
        logger.LogWarning("File not found (relative workspace): {Path}", candidate);
    }
    else
    {
        // Strategy 2: workspace is absolute (legacy) — try as-is
        var candidate = Path.Combine(workspacePath, filePath);
        if (File.Exists(candidate)) return candidate;
        logger.LogWarning("File not found (absolute workspace): {Path}", candidate);

        // Strategy 3: extract relative part after "GeneratedMedia" and re-root
        var separator = $"GeneratedMedia{Path.DirectorySeparatorChar}";
        var altSeparator = "GeneratedMedia/"; // handle Linux paths in Windows DB or vice versa
        var idx = workspacePath.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) idx = workspacePath.IndexOf(altSeparator, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) idx = workspacePath.IndexOf("GeneratedMedia\\", StringComparison.OrdinalIgnoreCase);

        if (idx >= 0)
        {
            var relative = workspacePath[(idx + "GeneratedMedia".Length + 1)..];
            var candidate2 = Path.Combine(mediaRoot, relative, filePath);
            if (File.Exists(candidate2))
            {
                logger.LogInformation("File found via re-rooted path: {Path}", candidate2);
                return candidate2;
            }
            logger.LogWarning("File not found (re-rooted): {Path}", candidate2);
        }
    }

    // Strategy 4: try filePath directly under mediaRoot (flat structure fallback)
    var flat = Path.Combine(mediaRoot, filePath);
    if (File.Exists(flat)) return flat;

    logger.LogError("Execution file not found anywhere. WorkspacePath={Workspace}, FilePath={File}, MediaRoot={Root}",
        workspacePath, filePath, mediaRoot);
    return null;
}


// ==================== Auth Endpoints ====================

app.MapPost("/api/auth/register", async (RegisterRequest req, IAccountService svc) =>
{
    try
    {
        await svc.RegisterAsync(req.Email, req.Password);
        return Results.Ok(new { message = "Usuario registrado correctamente" });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager) =>
{
    var user = await userManager.FindByEmailAsync(req.Email);
    if (user is null)
        return Results.Unauthorized();

    var result = await signInManager.PasswordSignInAsync(user, req.Password, req.RememberMe, false);
    if (!result.Succeeded)
        return Results.Unauthorized();

    var claims = await userManager.GetClaimsAsync(user);
    var dbName = claims.FirstOrDefault(c => c.Type == "db_name")?.Value;

    return Results.Ok(new AuthResponse(user.Email!, user.AccountId, dbName));
});

app.MapPost("/api/auth/logout", async (SignInManager<ApplicationUser> signInManager) =>
{
    await signInManager.SignOutAsync();
    return Results.Ok(new { message = "Sesion cerrada" });
});

app.MapGet("/api/auth/me", async (
    HttpContext ctx,
    UserManager<ApplicationUser> userManager) =>
{
    if (ctx.User.Identity?.IsAuthenticated != true)
        return Results.Unauthorized();

    var user = await userManager.GetUserAsync(ctx.User);
    if (user is null)
        return Results.Unauthorized();

    var claims = await userManager.GetClaimsAsync(user);
    var dbName = claims.FirstOrDefault(c => c.Type == "db_name")?.Value;

    return Results.Ok(new AuthResponse(user.Email!, user.AccountId, dbName));
}).RequireAuthorization();

// ==================== ApiKey Endpoints ====================

app.MapPost("/api/apikeys", async (
    CreateApiKeyRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var apiKey = new ApiKey
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        ProviderType = req.ProviderType,
        EncryptedKey = req.Key,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.ApiKeys.Add(apiKey);
    await db.SaveChangesAsync();

    return Results.Created($"/api/apikeys/{apiKey.Id}",
        new ApiKeyResponse(apiKey.Id, apiKey.Name, apiKey.ProviderType, apiKey.CreatedAt, apiKey.UpdatedAt, 0));
}).RequireAuthorization();

app.MapGet("/api/apikeys", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var keys = await db.ApiKeys
        .OrderByDescending(k => k.CreatedAt)
        .Select(k => new ApiKeyResponse(
            k.Id, k.Name, k.ProviderType, k.CreatedAt, k.UpdatedAt,
            k.AiModules.Count))
        .ToListAsync();

    return Results.Ok(keys);
}).RequireAuthorization();

app.MapGet("/api/apikeys/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys
        .Where(k => k.Id == id)
        .Select(k => new ApiKeyResponse(
            k.Id, k.Name, k.ProviderType, k.CreatedAt, k.UpdatedAt,
            k.AiModules.Count))
        .FirstOrDefaultAsync();
    if (key is null) return Results.NotFound();

    return Results.Ok(key);
}).RequireAuthorization();

app.MapPut("/api/apikeys/{id}", async (
    Guid id, UpdateApiKeyRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(id);
    if (key is null) return Results.NotFound();

    key.Name = req.Name;
    key.ProviderType = req.ProviderType;
    if (req.Key is not null)
    {
        key.EncryptedKey = req.Key;
        await Server.Services.ProviderAccounts.ProviderAccountService.ForgetAsync(db, id);
    }
    key.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    var modulesCount = await db.AiModules.CountAsync(m => m.ApiKeyId == key.Id);
    return Results.Ok(new ApiKeyResponse(key.Id, key.Name, key.ProviderType, key.CreatedAt, key.UpdatedAt, modulesCount));
}).RequireAuthorization();

app.MapDelete("/api/apikeys/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(id);
    if (key is null) return Results.NotFound();

    db.ApiKeys.Remove(key);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Rule Endpoints ====================

app.MapGet("/api/rules", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var rules = await db.Rules
        .OrderBy(r => r.SortOrder).ThenBy(r => r.CreatedAt)
        .Select(r => new RuleResponse(r.Id, r.Title, r.Content, r.IsActive, r.SortOrder, r.CreatedAt, r.UpdatedAt))
        .ToListAsync();

    return Results.Ok(rules);
}).RequireAuthorization();

app.MapPost("/api/rules", async (
    CreateRuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
        return Results.BadRequest("Title y Content son obligatorios");

    var rule = new Rule
    {
        Id = Guid.NewGuid(),
        Title = req.Title,
        Content = req.Content,
        IsActive = req.IsActive,
        SortOrder = req.SortOrder,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.Rules.Add(rule);
    await db.SaveChangesAsync();

    return Results.Created($"/api/rules/{rule.Id}",
        new RuleResponse(rule.Id, rule.Title, rule.Content, rule.IsActive, rule.SortOrder, rule.CreatedAt, rule.UpdatedAt));
}).RequireAuthorization();

app.MapPut("/api/rules/{id}", async (
    Guid id, UpdateRuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var rule = await db.Rules.FindAsync(id);
    if (rule is null) return Results.NotFound();

    if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
        return Results.BadRequest("Title y Content son obligatorios");

    rule.Title = req.Title;
    rule.Content = req.Content;
    rule.IsActive = req.IsActive;
    rule.SortOrder = req.SortOrder;
    rule.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new RuleResponse(rule.Id, rule.Title, rule.Content, rule.IsActive, rule.SortOrder, rule.CreatedAt, rule.UpdatedAt));
}).RequireAuthorization();

app.MapDelete("/api/rules/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var rule = await db.Rules.FindAsync(id);
    if (rule is null) return Results.NotFound();

    // Las excepciones de esta regla se quedarian huerfanas: nadie las podria
    // ver ni borrar, y volverian a la vida si otra regla reutilizara el id.
    var key = BuiltInRules.TenantKey(rule.Id);
    db.RuleExceptions.RemoveRange(db.RuleExceptions.Where(x => x.RuleKey == key));

    db.Rules.Remove(rule);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Rule Exception Endpoints ====================
// Una excepcion saca a un modulo del catalogo de una regla: ese AiModule deja de
// recibirla en su system prompt, en todos los pipelines que lo usen.

app.MapGet("/api/rule-exceptions", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var exceptions = await db.RuleExceptions
        .Include(x => x.AiModule)
        .OrderBy(x => x.RuleKey).ThenBy(x => x.CreatedAt)
        .Select(x => new RuleExceptionResponse(
            x.Id, x.RuleKey, x.AiModuleId, x.AiModule!.Name, x.CreatedAt))
        .ToListAsync();

    return Results.Ok(exceptions);
}).RequireAuthorization();

app.MapPost("/api/rule-exceptions", async (
    CreateRuleExceptionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = (req.RuleKey ?? "").Trim();
    if (key.Length == 0) return Results.BadRequest("Falta la regla");

    // La clave tiene que apuntar a algo real: una constante conocida o una regla
    // propia que siga existiendo. Si no, la excepcion no la veria nadie.
    if (!BuiltInRules.IsBuiltInKey(key))
    {
        var ruleId = BuiltInRules.TenantRuleId(key);
        if (ruleId is null) return Results.BadRequest($"Regla desconocida: {key}");
        if (!await db.Rules.AnyAsync(r => r.Id == ruleId)) return Results.NotFound();
    }

    var module = await db.AiModules.FindAsync(req.AiModuleId);
    if (module is null) return Results.NotFound();

    var existing = await db.RuleExceptions
        .FirstOrDefaultAsync(x => x.RuleKey == key && x.AiModuleId == req.AiModuleId);
    if (existing is not null)
        return Results.Ok(new RuleExceptionResponse(
            existing.Id, existing.RuleKey, existing.AiModuleId, module.Name, existing.CreatedAt));

    var exception = new RuleException
    {
        Id = Guid.NewGuid(),
        RuleKey = key,
        AiModuleId = req.AiModuleId,
        CreatedAt = DateTime.UtcNow,
    };
    db.RuleExceptions.Add(exception);
    await db.SaveChangesAsync();

    return Results.Created($"/api/rule-exceptions/{exception.Id}", new RuleExceptionResponse(
        exception.Id, exception.RuleKey, exception.AiModuleId, module.Name, exception.CreatedAt));
}).RequireAuthorization();

app.MapDelete("/api/rule-exceptions/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var exception = await db.RuleExceptions.FindAsync(id);
    if (exception is null) return Results.NotFound();

    db.RuleExceptions.Remove(exception);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== AiModule Endpoints ====================

app.MapPost("/api/modules", async (
    CreateAiModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (SystemModuleCatalog.TryGetDefinition(req.ProviderType, req.ModuleType, out var systemDefinition))
    {
        var builtIn = await SystemModuleCatalog.EnsureModuleAsync(db, systemDefinition);
        return Results.Ok(new AiModuleResponse(builtIn.Id, builtIn.Name, builtIn.Description,
            builtIn.ProviderType, builtIn.ModuleType, builtIn.ModelName,
            builtIn.ApiKeyId, null, builtIn.Configuration, builtIn.IsEnabled,
            builtIn.CreatedAt, builtIn.UpdatedAt));
    }
    if (string.Equals(req.ProviderType, "System", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Los modulos de recursos solo pueden ser Archivos o Texto plano." });

    var module = new AiModule
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        Description = req.Description,
        ProviderType = req.ProviderType,
        ModuleType = req.ModuleType,
        ModelName = req.ModelName,
        ApiKeyId = req.ApiKeyId,
        Configuration = req.Configuration,
        IsEnabled = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.AiModules.Add(module);
    await db.SaveChangesAsync();

    return Results.Created($"/api/modules/{module.Id}",
        new AiModuleResponse(module.Id, module.Name, module.Description,
            module.ProviderType, module.ModuleType, module.ModelName,
            module.ApiKeyId, null, module.Configuration, module.IsEnabled,
            module.CreatedAt, module.UpdatedAt));
}).RequireAuthorization();

app.MapGet("/api/modules", async (
    string? providerType, string? moduleType,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    await SystemModuleCatalog.EnsureDefaultModulesAsync(db);

    var query = db.AiModules.Include(m => m.ApiKey).AsQueryable();

    if (providerType is not null)
        query = query.Where(m => m.ProviderType == providerType);
    if (moduleType is not null)
        query = query.Where(m => m.ModuleType == moduleType);

    var modules = await query
        .OrderByDescending(m => m.CreatedAt)
        .Select(m => new AiModuleResponse(m.Id, m.Name, m.Description,
            m.ProviderType, m.ModuleType, m.ModelName,
            m.ApiKeyId, m.ApiKey != null ? m.ApiKey.Name : null,
            m.Configuration, m.IsEnabled, m.CreatedAt, m.UpdatedAt))
        .ToListAsync();

    modules = modules
        .Where(m => !(m.ProviderType == "System" && m.ModuleType == "Scene"))
        // El modulo de sistema "SubProject" no se anade desde el palette "+ Modulo";
        // se inserta con el boton "+ Sub-proyecto" (endpoint dedicado).
        .Where(m => !(m.ProviderType == "System" && m.ModuleType == "SubProject"))
        .GroupBy(m => m.ProviderType == "System" && m.ModuleType is "FileUpload" or "StaticText" or "FileDirectory"
            ? $"System:{m.ModuleType}"
            : m.Id.ToString())
        .Select(g => g.OrderBy(m => m.CreatedAt).First())
        .ToList();

    // Inject built-in Checkpoint module if not already present
    if ((providerType is null || providerType == "System") && (moduleType is null || moduleType == "Checkpoint"))
    {
        if (!modules.Any(m => m.ModuleType == "Checkpoint"))
        {
            // Check DB directly in case another request already created it
            var existing = await db.AiModules
                .FirstOrDefaultAsync(m => m.ModuleType == "Checkpoint" && m.ProviderType == "System");

            if (existing is null)
            {
                existing = new AiModule
                {
                    Id = Guid.NewGuid(),
                    Name = "Checkpoint",
                    Description = "Pausa la ejecucion para revisar los datos antes de continuar",
                    ProviderType = "System",
                    ModuleType = "Checkpoint",
                    ModelName = "checkpoint",
                    IsEnabled = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                db.AiModules.Add(existing);
                try { await db.SaveChangesAsync(); }
                catch
                {
                    // Race condition: another request created it — reload
                    db.ChangeTracker.Clear();
                    existing = await db.AiModules
                        .FirstOrDefaultAsync(m => m.ModuleType == "Checkpoint" && m.ProviderType == "System");
                }
            }

            if (existing is not null)
            {
                modules.Add(new AiModuleResponse(existing.Id, existing.Name, existing.Description,
                    existing.ProviderType, existing.ModuleType, existing.ModelName,
                    null, null, null, true, existing.CreatedAt, existing.UpdatedAt));
            }
        }
    }

    return Results.Ok(modules);
}).RequireAuthorization();

app.MapGet("/api/modules/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var m = await db.AiModules.Include(x => x.ApiKey).FirstOrDefaultAsync(x => x.Id == id);
    if (m is null) return Results.NotFound();

    return Results.Ok(new AiModuleResponse(m.Id, m.Name, m.Description,
        m.ProviderType, m.ModuleType, m.ModelName,
        m.ApiKeyId, m.ApiKey?.Name, m.Configuration, m.IsEnabled,
        m.CreatedAt, m.UpdatedAt));
}).RequireAuthorization();

// Devuelve en cuantos proyectos se usa un modulo de catalogo. Permite excluir el
// proyecto actual para advertir al usuario antes de editar un modulo compartido.
app.MapGet("/api/modules/{id}/usage", async (
    Guid id, Guid? excludeProjectId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var query = db.ProjectModules
        .Include(pm => pm.Project)
        .Where(pm => pm.AiModuleId == id && pm.Project.DeletedAt == null);
    if (excludeProjectId is not null)
        query = query.Where(pm => pm.ProjectId != excludeProjectId);

    var projects = await query
        .Select(pm => new { pm.ProjectId, pm.Project.Name })
        .Distinct()
        .ToListAsync();

    return Results.Ok(new ModuleUsageResponse(projects.Count, projects.Select(p => p.Name).ToList()));
}).RequireAuthorization();

app.MapPut("/api/modules/{id}", async (
    Guid id, UpdateAiModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var m = await db.AiModules.FindAsync(new object?[] { id }, ct);
    if (m is null) return Results.NotFound();

    // Registrar historial de versiones del prompt si cambia (antes de sobreescribir).
    await RecordPromptVersionsAsync(db, m.Id, m.Configuration, req.Configuration, ct);

    m.Name = req.Name;
    m.Description = req.Description;
    m.ProviderType = req.ProviderType;
    m.ModuleType = req.ModuleType;
    m.ModelName = req.ModelName;
    m.ApiKeyId = req.ApiKeyId;
    m.Configuration = req.Configuration;
    m.IsEnabled = req.IsEnabled;
    m.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync(ct);
    return Results.Ok(new AiModuleResponse(m.Id, m.Name, m.Description,
        m.ProviderType, m.ModuleType, m.ModelName,
        m.ApiKeyId, null, m.Configuration, m.IsEnabled,
        m.CreatedAt, m.UpdatedAt));
}).RequireAuthorization();

// Duplica un modulo del catalogo. La copia se lleva el historial de versiones del
// prompt y las excepciones de regla del original: duplicar tiene que dar un modulo
// equivalente, no uno en blanco con el mismo texto.
app.MapPost("/api/modules/{id}/duplicate", async (
    Guid id, DuplicateAiModuleRequest? req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var source = await db.AiModules.FindAsync(new object?[] { id }, ct);
    if (source is null) return Results.NotFound();

    // Un modulo de sistema es unico y lo comparten todos los pipelines: "duplicarlo"
    // devolvia el mismo modulo y el usuario se quedaba creyendo que tenia una copia.
    if (SystemModuleCatalog.TryGetDefinition(source.ProviderType, source.ModuleType, out _))
        return Results.BadRequest(new { error = "Los modulos de sistema son integrados y no se pueden duplicar." });

    var copy = await ModuleDuplication.DuplicateAsync(
        db, source, req?.Name, req?.Description, req?.Configuration, DateTime.UtcNow, ct, req?.ModelName);

    // Si la copia nace con el prompt ya cambiado, ese cambio es una version mas del
    // historial que acaba de heredar.
    await RecordPromptVersionsAsync(db, copy.Id, source.Configuration, copy.Configuration, ct);
    await db.SaveChangesAsync(ct);

    return Results.Created($"/api/modules/{copy.Id}",
        new AiModuleResponse(copy.Id, copy.Name, copy.Description,
            copy.ProviderType, copy.ModuleType, copy.ModelName,
            copy.ApiKeyId, null, copy.Configuration, copy.IsEnabled,
            copy.CreatedAt, copy.UpdatedAt));
}).RequireAuthorization();

app.MapGet("/api/modules/{id}/prompt-history", async (
    Guid id, string? field, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var m = await db.AiModules.FindAsync(new object?[] { id }, ct);
    if (m is null) return Results.NotFound();

    var q = db.PromptVersions.Where(v => v.AiModuleId == id);
    if (!string.IsNullOrWhiteSpace(field))
        q = q.Where(v => v.Field == field);

    var items = await q
        .OrderByDescending(v => v.CreatedAt)
        .Take(200)
        .Select(v => new PromptVersionResponse(v.Id, v.Field, v.Content, v.Source, v.CreatedAt))
        .ToListAsync(ct);

    return Results.Ok(items);
}).RequireAuthorization();

app.MapDelete("/api/modules/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var m = await db.AiModules.FindAsync(id);
    if (m is null) return Results.NotFound();
    if (SystemModuleCatalog.TryGetDefinition(m.ProviderType, m.ModuleType, out _))
        return Results.BadRequest(new { error = "Los modulos de sistema son integrados y no se pueden eliminar." });

    db.AiModules.Remove(m);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// Demostracion de una voz de texto a voz: una frase corta con la voz, el modelo y
// la API key del formulario, para elegir la voz de oido antes de guardar. Vale para
// cualquier proveedor de Audio (el del modelo). No es una ejecucion del pipeline (el
// audio no se guarda), pero el proveedor la factura y por eso se apunta en Uso.
app.MapPost("/api/voice-preview", async (
    VoicePreviewRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IAiProviderRegistry registry, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var model = ModelCatalog.Find(req.ModelName);
    if (model is null || !model.Types.Contains("Audio"))
        return Results.BadRequest(new { error = "Elige un modelo de texto a voz para escuchar la voz." });

    var key = req.ApiKeyId is Guid keyId ? await db.ApiKeys.FindAsync(new object?[] { keyId }, ct) : null;
    if (key is null || !key.ProviderType.Equals(model.Provider, StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrEmpty(key.EncryptedKey))
        return Results.BadRequest(new { error = $"Elige una API key de {model.Provider} para escuchar la voz." });

    var provider = registry.GetProvider(model.Provider);
    if (provider is null) return Results.BadRequest(new { error = $"Proveedor '{model.Provider}' no disponible" });

    using var usage = AiUsageScope.Begin(db, AiUsageSource.VoicePreview);
    AiResult result;
    try
    {
        result = await provider.ExecuteAsync(new AiExecutionContext
        {
            ModuleType = "Audio",
            ModelName = model.Id,
            ApiKey = key.EncryptedKey,
            Input = SpeechPreview.Text,
            Configuration = SpeechPreview.Configuration(req.Voice, req.Speed, req.VoiceInstructions),
            CancellationToken = ct,
        });
    }
    catch (TransientProviderException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    if (!result.Success || result.FileOutput is not { Length: > 0 })
        return Results.BadRequest(new { error = result.Error ?? "OpenAI no devolvio audio" });

    return Results.File(result.FileOutput, result.ContentType ?? "audio/mpeg");
}).RequireAuthorization();

// Voces de ElevenLabs para el selector del modulo: las de la cuenta de la API key
// (predeterminadas, clonadas y guardadas) y, con idioma, las de la biblioteca
// publica en ese idioma. Las predeterminadas son casi todas en ingles: las voces
// nativas de otros idiomas estan en la biblioteca. Con idioma devuelve tambien los
// acentos (argentino, peninsular, mexicano...) y usos (narracion, anuncios...) que
// hay, para filtrar por ellos.
app.MapGet("/api/elevenlabs/voices", async (
    Guid apiKeyId, string? language, string? accent, string? useCase, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(new object?[] { apiKeyId }, ct);
    if (key is null || !key.ProviderType.Equals("ElevenLabs", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrEmpty(key.EncryptedKey))
        return Results.BadRequest(new { error = "La API key no existe o no es de ElevenLabs." });

    try
    {
        var account = await ElevenLabsProvider.ListVoicesAsync(key.EncryptedKey, ct);
        var result = account
            .Select(v => new VoiceOptionResponse(v.Id, v.Label, v.IsPremade ? "premade" : "account", v.PreviewUrl, null,
                NeedsPaidPlan: v.NeedsPaidPlan))
            .ToList();

        var accents = new List<VoiceFacetResponse>();
        var useCases = new List<VoiceFacetResponse>();

        if (!string.IsNullOrWhiteSpace(language))
        {
            var lang = language.Trim().ToLowerInvariant();

            // Las 300 mas usadas del idioma dan los acentos y usos que existen. La
            // biblioteca es comun a todas las cuentas, asi que se cachea por idioma.
            var top = await Microsoft.Extensions.Caching.Memory.CacheExtensions.GetOrCreateAsync(
                cache, $"elevenlabs-shared-voices:{lang}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
                var voices = new List<ElevenLabsSpeech.Voice>();
                for (var page = 0; page < 3; page++)
                {
                    var batch = await ElevenLabsProvider.ListSharedVoicesAsync(key.EncryptedKey, lang, ct, page: page);
                    voices.AddRange(batch);
                    if (batch.Count < 100) break;
                }
                return voices;
            }) ?? [];

            accents = ElevenLabsSpeech.CountFacet(top, v => v.Accent).Select(f => new VoiceFacetResponse(f.Value, f.Count)).ToList();
            useCases = ElevenLabsSpeech.CountFacet(top, v => v.UseCase).Select(f => new VoiceFacetResponse(f.Value, f.Count)).ToList();

            // Sin filtros valen las 100 primeras; con filtros se pregunta a
            // ElevenLabs para no quedarse solo con las que caben en esas 300.
            var library = string.IsNullOrWhiteSpace(accent) && string.IsNullOrWhiteSpace(useCase)
                ? top.Take(100).ToList()
                : await ElevenLabsProvider.ListSharedVoicesAsync(key.EncryptedKey, lang, ct, accent, useCase);

            // Las de la biblioteca que ya estan en la cuenta salen solo como propias.
            var own = account.Select(v => v.Id).ToHashSet();
            result.AddRange(library
                .Where(v => !own.Contains(v.Id))
                .Select(v => new VoiceOptionResponse(v.Id, v.Label, "library", v.PreviewUrl, v.OwnerId, v.PreviewModel, v.NeedsPaidPlan)));
        }

        return Results.Ok(new VoiceListResponse(result, accents, useCases));
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// Muestra gratis de una voz de ElevenLabs (su preview_url). Se sirve desde aqui y
// no directamente porque Google Storage la entrega como text/plain, y Firefox y
// Safari no reproducen audio con ese tipo. Solo acepta muestras de ElevenLabs
// (ElevenLabsSpeech.TryParseSampleUrl) y las guarda en memoria unas horas.
app.MapGet("/api/elevenlabs/voice-sample", async (
    string url, IHttpClientFactory httpFactory,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct) =>
{
    if (!ElevenLabsSpeech.TryParseSampleUrl(url, out var sample))
        return Results.BadRequest(new { error = "No es una muestra de voz de ElevenLabs." });

    // Con query no se cachea: cambiando solo la query se llenaria la memoria con
    // copias del mismo audio.
    var cacheKey = string.IsNullOrEmpty(sample.Query) ? "elevenlabs-sample:" + sample.AbsoluteUri : null;
    byte[]? audio = null;
    if (cacheKey is null || !Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(cache, cacheKey, out audio) || audio is null)
    {
        using var http = httpFactory.CreateClient();
        using var response = await http.GetAsync(sample, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > ElevenLabsSpeech.MaxSampleBytes)
            return Results.NotFound();

        audio = await response.Content.ReadAsByteArrayAsync(ct);
        if (audio.Length is 0 or > ElevenLabsSpeech.MaxSampleBytes) return Results.NotFound();

        if (cacheKey is not null)
            Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(cache, cacheKey, audio, TimeSpan.FromHours(6));
    }

    // Con rangos: Safari no reproduce audio de un servidor que no los acepte.
    return Results.File(audio, ElevenLabsSpeech.SampleContentType(sample), enableRangeProcessing: true);
}).RequireAuthorization();

// Vista previa real de los subtitulos para el formulario del modulo: la pinta
// libass, igual que en el video. Misma configuracion => misma imagen, asi que se
// cachea y mover un control adelante y atras no vuelve a llamar a ffmpeg.
app.MapGet("/api/subtitles/preview", async (
    int? words, string? color, double? size, double? position, bool? uppercase, string? background,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct) =>
{
    var config = new Dictionary<string, object>();
    if (words is { } w) config[SubtitleBuilder.WordsKey] = w;
    if (color is not null) config[SubtitleBuilder.ColorKey] = color;
    if (size is { } s) config[SubtitleBuilder.SizeKey] = s;
    if (position is { } p) config[SubtitleBuilder.PositionKey] = p;
    if (uppercase is { } u) config[SubtitleBuilder.UppercaseKey] = u;
    var style = SubtitleBuilder.Style.FromConfig(config);
    var bg = background is not null && SubtitleBurner.PreviewBackgrounds.ContainsKey(background) ? background : "oscuro";

    var key = $"subtitle-preview:{style}:{bg}";
    if (!Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(cache, key, out SubtitlePreviewResponse? preview)
        || preview is null)
    {
        if (!await VideoAssembler.IsAvailableAsync(ct))
            return Results.Problem("ffmpeg no esta instalado en el servidor: hace falta para la vista previa.", statusCode: 503);

        var (png, error) = await SubtitleBurner.RenderPreviewAsync(style, bg, ct);
        if (png is null) return Results.Problem(error, statusCode: 500);

        preview = new SubtitlePreviewResponse(SubtitleBuilder.PreviewWords.Length,
            SubtitleBurner.PreviewWidth, SubtitleBurner.PreviewHeight, "data:image/png;base64," + Convert.ToBase64String(png));
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(cache, key, preview, TimeSpan.FromHours(1));
    }
    return Results.Ok(preview);
}).RequireAuthorization();

// ==================== Module File Endpoints ====================

app.MapPost("/api/project-modules/{projectModuleId}/files", async (
    Guid projectModuleId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var pm = await db.ProjectModules
        .Include(p => p.AiModule)
        .Include(p => p.Project)
        .FirstOrDefaultAsync(p => p.Id == projectModuleId);
    if (pm is null) return Results.NotFound();

    var form = await ctx.Request.ReadFormAsync();
    var files = form.Files;
    if (files.Count == 0) return Results.BadRequest("No se adjuntaron archivos");
    foreach (var file in files)
    {
        if (file.Length > MaxModuleUploadSize)
            return Results.BadRequest(new { error = $"El archivo '{file.FileName}' supera el limite de 512 MB." });
    }

    var claims = await um.GetClaimsAsync((await um.GetUserAsync(ctx.User))!);
    var tenantDbName = claims.First(c => c.Type == "db_name").Value;
    var storageDir = Path.Combine(Directory.GetCurrentDirectory(), "GeneratedMedia", tenantDbName, "module-files", projectModuleId.ToString());
    Directory.CreateDirectory(storageDir);

    var result = new List<ModuleFileResponse>();

    foreach (var file in files)
    {
        var id = Guid.NewGuid();
        var originalName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(originalName))
            originalName = $"{id}.bin";
        var contentType = string.IsNullOrWhiteSpace(file.ContentType)
            ? "application/octet-stream"
            : file.ContentType;
        if (contentType.Length > 100)
            contentType = contentType[..100];
        var ext = Path.GetExtension(originalName);
        var storedName = $"{id}{ext}";
        var fullPath = Path.Combine(storageDir, storedName);

        await using (var stream = new FileStream(fullPath, FileMode.Create))
        {
            await file.CopyToAsync(stream);
        }

        var moduleFile = new ModuleFile
        {
            Id = id,
            ProjectModuleId = projectModuleId,
            FileName = originalName,
            ContentType = contentType,
            FilePath = Path.Combine(tenantDbName, "module-files", projectModuleId.ToString(), storedName),
            FileSize = file.Length,
            CreatedAt = DateTime.UtcNow
        };

        db.ModuleFiles.Add(moduleFile);
        result.Add(new ModuleFileResponse(moduleFile.Id, moduleFile.ProjectModuleId, pm.AiModule.Name,
            pm.ProjectId, pm.Project.Name, pm.StepName,
            moduleFile.FileName, moduleFile.ContentType, moduleFile.FileSize, moduleFile.CreatedAt));
    }

    await db.SaveChangesAsync();
    return Results.Ok(result);
}).RequireAuthorization().DisableAntiforgery();

app.MapGet("/api/project-modules/{projectModuleId}/files", async (
    Guid projectModuleId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var files = await db.ModuleFiles
        .Where(f => f.ProjectModuleId == projectModuleId)
        .OrderByDescending(f => f.CreatedAt)
        // El null final es PublicUrl: la calcula solo la biblioteca. Va explicito
        // porque EF no admite argumentos opcionales dentro de la proyeccion.
        .Select(f => new ModuleFileResponse(f.Id, f.ProjectModuleId, f.ProjectModule.AiModule.Name,
            f.ProjectModule.ProjectId, f.ProjectModule.Project.Name, f.ProjectModule.StepName,
            f.FileName, f.ContentType, f.FileSize, f.CreatedAt, null))
        .ToListAsync();

    return Results.Ok(files);
}).RequireAuthorization();

// Vista previa del indice de un nodo Directorio: lo mismo que emitira el modulo
// al ejecutarse, con la URL de cada fichero ya resuelta. Existe para poder
// comprobar desde el inspector que las rutas responden, sin lanzar el pipeline.
// A diferencia del endpoint publico, este pide sesion y devuelve tambien los
// errores de validacion, que es lo que el usuario necesita para arreglarlos.
// La vista previa del explorador. Acepta ?folder= para ensenar el indice tal y como
// lo recibira el modulo cuando el nodo limita la ejecucion a una carpeta.
app.MapGet("/api/project-modules/{projectModuleId:guid}/directory-index", async (
    Guid projectModuleId, string? folder, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IConfiguration configuration) =>
{
    var user = await um.GetUserAsync(ctx.User);
    if (user is null) return Results.Unauthorized();

    var claims = await um.GetClaimsAsync(user);
    var tenantDbName = claims.FirstOrDefault(c => c.Type == "db_name")?.Value;
    if (tenantDbName is null) return Results.Unauthorized();

    await using var db = factory.Create(tenantDbName);

    var directory = await FileDirectoryPublisher.LoadAsync(db, projectModuleId);
    if (directory is null) return Results.NotFound();

    var publicBaseUrl = PublicMediaUrl.BaseUrl(configuration);
    var index = FileDirectoryPublisher.Resolve(
        directory, tenantDbName, publicBaseUrl,
        FileDirectoryIndex.ParseFolderSelection(folder));

    return Results.Ok(new DirectoryIndexPreviewResponse(
        index.IsValid,
        index.BaseUrl,
        FileDirectoryIndex.Absolutize(
            publicBaseUrl,
            FileDirectoryIndex.BuildPublicIndexPath(tenantDbName, projectModuleId)),
        index.Folders.ToList(),
        index.Entries
            .Select(e => new DirectoryIndexEntryResponse(
                e.Path, e.Folder, e.Name, e.Description, e.Url, e.Source))
            .ToList(),
        index.Errors));
}).RequireAuthorization();

app.MapGet("/api/module-files", async (
    HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IConfiguration configuration) =>
{
    // Se resuelve el tenant a mano (y no con ResolveTenantDb) porque para armar
    // las URL publicas hace falta su nombre, no solo la conexion.
    var user = await um.GetUserAsync(ctx.User);
    if (user is null) return Results.Unauthorized();

    var claims = await um.GetClaimsAsync(user);
    var tenantDbName = claims.FirstOrDefault(c => c.Type == "db_name")?.Value;
    if (tenantDbName is null) return Results.Unauthorized();

    await using var db = factory.Create(tenantDbName);

    var files = await db.ModuleFiles
        .Include(f => f.ProjectModule).ThenInclude(p => p.AiModule)
        .Include(f => f.ProjectModule).ThenInclude(p => p.Project)
        .Where(f => f.ProjectModule.Project.DeletedAt == null)
        .OrderByDescending(f => f.CreatedAt)
        .ToListAsync();

    // De los nodos Directorio, la URL con la que exponemos cada fichero. El
    // resto de ficheros no se publican por esta via y se quedan sin URL.
    var publicBaseUrl = PublicMediaUrl.BaseUrl(configuration);
    var publicUrls = await FileDirectoryPublisher.BuildHostedUrlsAsync(
        db,
        files.Select(f => f.ProjectModuleId).Distinct().ToList(),
        tenantDbName,
        publicBaseUrl);

    var response = files
        .Select(f => new ModuleFileResponse(f.Id, f.ProjectModuleId, f.ProjectModule.AiModule.Name,
            f.ProjectModule.ProjectId, f.ProjectModule.Project.Name, f.ProjectModule.StepName,
            f.FileName, f.ContentType, f.FileSize, f.CreatedAt,
            publicUrls.GetValueOrDefault(f.Id)))
        .ToList();

    return Results.Ok(response);
}).RequireAuthorization();

app.MapGet("/api/module-files/{fileId}/download", async (
    Guid fileId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var file = await db.ModuleFiles.FindAsync(fileId);
    if (file is null) return Results.NotFound();

    var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "GeneratedMedia", file.FilePath);
    if (!File.Exists(fullPath)) return Results.NotFound("Archivo no encontrado en disco");

    var bytes = await File.ReadAllBytesAsync(fullPath);
    return Results.File(bytes, file.ContentType, file.FileName);
}).RequireAuthorization();

app.MapDelete("/api/module-files/{fileId}", async (
    Guid fileId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var file = await db.ModuleFiles.FindAsync(fileId);
    if (file is null) return Results.NotFound();

    var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "GeneratedMedia", file.FilePath);
    if (File.Exists(fullPath)) File.Delete(fullPath);

    db.ModuleFiles.Remove(file);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Project Group Endpoints ====================
// Un "proyecto" del listado /projects: agrupacion de alto nivel, con titulo y
// descripcion, que organiza varios pipelines. Es puramente organizativa: no
// interviene en la ejecucion y borrarla nunca borra los pipelines que agrupa.

static ProjectGroupResponse ToProjectGroupResponse(ProjectGroup g, int pipelineCount) =>
    new(g.Id, g.Name, g.Description, g.SortOrder, g.CreatedAt, g.UpdatedAt, pipelineCount);

app.MapGet("/api/project-groups", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var groups = await db.ProjectGroups
        .OrderBy(g => g.SortOrder).ThenBy(g => g.CreatedAt)
        .Select(g => new ProjectGroupResponse(
            g.Id, g.Name, g.Description, g.SortOrder, g.CreatedAt, g.UpdatedAt,
            db.Projects.Count(p => p.ProjectGroupId == g.Id && p.DeletedAt == null)))
        .ToListAsync();

    return Results.Ok(groups);
}).RequireAuthorization();

app.MapPost("/api/project-groups", async (
    CreateProjectGroupRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var name = req.Name?.Trim();
    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest(new { error = "El nombre del proyecto es obligatorio." });

    var now = DateTime.UtcNow;
    // Nuevo proyecto al final del listado: no reordena lo que el usuario ya tenia.
    var lastOrder = await db.ProjectGroups.MaxAsync(g => (int?)g.SortOrder) ?? -1;

    var group = new ProjectGroup
    {
        Id = Guid.NewGuid(),
        Name = name,
        Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim(),
        SortOrder = lastOrder + 1,
        CreatedAt = now,
        UpdatedAt = now,
    };

    db.ProjectGroups.Add(group);
    await db.SaveChangesAsync();

    return Results.Created($"/api/project-groups/{group.Id}", ToProjectGroupResponse(group, 0));
}).RequireAuthorization();

app.MapPut("/api/project-groups/{id:guid}", async (
    Guid id, UpdateProjectGroupRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var group = await db.ProjectGroups.FindAsync(id);
    if (group is null) return Results.NotFound();

    var name = req.Name?.Trim();
    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest(new { error = "El nombre del proyecto es obligatorio." });

    group.Name = name;
    group.Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
    group.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    var count = await db.Projects.CountAsync(p => p.ProjectGroupId == id && p.DeletedAt == null);
    return Results.Ok(ToProjectGroupResponse(group, count));
}).RequireAuthorization();

// Borra la agrupacion. Los pipelines que contenia se quedan sin agrupar: la
// agrupacion es organizativa, no es duena de los pipelines.
app.MapDelete("/api/project-groups/{id:guid}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var group = await db.ProjectGroups.FindAsync(id);
    if (group is null) return Results.NotFound();

    var projects = await db.Projects.Where(p => p.ProjectGroupId == id).ToListAsync();
    foreach (var p in projects) p.ProjectGroupId = null;

    db.ProjectGroups.Remove(group);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// Anade pipelines existentes al proyecto. Mover un pipeline que ya estaba en otro
// proyecto lo saca del anterior: un pipeline pertenece como mucho a un proyecto.
app.MapPost("/api/project-groups/{id:guid}/projects", async (
    Guid id, AddProjectsToGroupRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var group = await db.ProjectGroups.FindAsync(id);
    if (group is null) return Results.NotFound();

    var ids = (req.ProjectIds ?? []).Distinct().ToList();
    if (ids.Count == 0) return Results.BadRequest(new { error = "No se ha indicado ningun pipeline." });

    var projects = await db.Projects
        .Where(p => ids.Contains(p.Id) && p.DeletedAt == null)
        .ToListAsync();
    if (projects.Count == 0) return Results.NotFound();

    foreach (var p in projects)
    {
        p.ProjectGroupId = id;
        p.UpdatedAt = DateTime.UtcNow;
    }

    await db.SaveChangesAsync();

    var count = await db.Projects.CountAsync(p => p.ProjectGroupId == id && p.DeletedAt == null);
    return Results.Ok(ToProjectGroupResponse(group, count));
}).RequireAuthorization();

// ==================== Project Endpoints ====================

app.MapPost("/api/projects", async (
    CreateProjectRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = new Project
    {
        Id = Guid.NewGuid(),
        Name = req.Name,
        Description = req.Description,
        Context = req.Context,
        ProjectType = Server.Services.Triggers.ProjectTypes.Normalize(req.ProjectType),
        TriggerType = req.ProjectType == Server.Services.Triggers.ProjectTypes.Trigger
            && Server.Services.Triggers.TriggerTypes.IsValid(req.TriggerType) ? req.TriggerType : null,
        IsTestProject = req.IsTestProject,
        // Solo se agrupa si el proyecto existe: un id fantasma dejaria el pipeline
        // invisible en el listado (agrupado bajo una seccion que no se pinta).
        ProjectGroupId = req.ProjectGroupId is { } gid
            && await db.ProjectGroups.AnyAsync(g => g.Id == gid) ? req.ProjectGroupId : null,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.Projects.Add(project);
    await db.SaveChangesAsync();

    // Auto-create the mandatory Start module for this pipeline
    var startAiModule = await db.AiModules.FirstOrDefaultAsync(m => m.ModuleType == "Start");
    if (startAiModule is null)
    {
        startAiModule = new AiModule
        {
            Id = Guid.NewGuid(),
            Name = "Inicio",
            Description = "Punto de entrada del pipeline",
            ProviderType = "System",
            ModuleType = "Start",
            ModelName = "start",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.AiModules.Add(startAiModule);
        await db.SaveChangesAsync();
    }

    var startPm = new ProjectModule
    {
        Id = Guid.NewGuid(),
        ProjectId = project.Id,
        AiModuleId = startAiModule.Id,
        StepName = Server.Services.Triggers.ProjectTypes.EntryStepName(project.ProjectType),
        IsActive = true,
        PosX = 60,
        PosY = 200,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.ProjectModules.Add(startPm);
    await db.SaveChangesAsync();

    return Results.Created($"/api/projects/{project.Id}",
        new ProjectResponse(project.Id, project.Name, project.Description, project.Context,
            project.CreatedAt, project.UpdatedAt, project.IsPinned, project.IsTestProject,
            project.ProjectGroupId, project.ProjectType, project.TriggerType));
}).RequireAuthorization();

app.MapGet("/api/projects", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    // Los proyectos de prueba van al final: el cliente los pinta en su propia seccion.
    // Los pipelines en la papelera no se listan: solo salen en /api/projects/trash.
    var projects = await db.Projects
        .Where(p => p.DeletedAt == null)
        .OrderBy(p => p.IsTestProject)
        .ThenByDescending(p => p.IsPinned)
        .ThenByDescending(p => p.CreatedAt)
        .Select(p => new ProjectResponse(p.Id, p.Name, p.Description, p.Context, p.CreatedAt, p.UpdatedAt, p.IsPinned, p.IsTestProject, p.ProjectGroupId, p.ProjectType, p.TriggerType))
        .ToListAsync();

    return Results.Ok(projects);
}).RequireAuthorization();

// La ruta lleva restriccion :guid para no chocar con /api/projects/trash.
app.MapGet("/api/projects/{id:guid}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    // Un pipeline en la papelera no se abre: hay que restaurarlo primero.
    var project = await db.Projects
        .Include(p => p.ProjectModules)
            .ThenInclude(pm => pm.AiModule)
        .Include(p => p.ProjectModules)
            .ThenInclude(pm => pm.OrchestratorOutputs.OrderBy(o => o.SortOrder))
        .FirstOrDefaultAsync(p => p.Id == id && p.DeletedAt == null);

    if (project is null) return Results.NotFound();

    // Auto-migrate: ensure every project has a Start module
    if (!project.ProjectModules.Any(pm => pm.AiModule.ModuleType == "Start"))
    {
        var startAiModule = await db.AiModules.FirstOrDefaultAsync(m => m.ModuleType == "Start");
        if (startAiModule is null)
        {
            startAiModule = new AiModule
            {
                Id = Guid.NewGuid(),
                Name = "Inicio",
                Description = "Punto de entrada del pipeline",
                ProviderType = "System",
                ModuleType = "Start",
                ModelName = "start",
                IsEnabled = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.AiModules.Add(startAiModule);
            await db.SaveChangesAsync();
        }

        var startPm = new ProjectModule
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            AiModuleId = startAiModule.Id,
            StepName = Server.Services.Triggers.ProjectTypes.EntryStepName(project.ProjectType),
            IsActive = true,
            PosX = 60,
            PosY = 200,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.ProjectModules.Add(startPm);
        await db.SaveChangesAsync();

        // Re-include the new module
        await db.Entry(startPm).Reference(x => x.AiModule).LoadAsync();
        project.ProjectModules.Add(startPm);
    }

    // Resumen de cada proyecto insertado (nodos "SubProject") para pintar la
    // tarjeta grande con sus pasos internos, sin cargar la definicion completa.
    var subProjectIds = project.ProjectModules
        .Where(pm => pm.SubProjectId != null)
        .Select(pm => pm.SubProjectId!.Value)
        .Distinct()
        .ToList();
    var subProjectSummaries = new Dictionary<Guid, SubProjectSummaryDto>();
    if (subProjectIds.Count > 0)
    {
        var subProjects = await db.Projects
            .Where(p => subProjectIds.Contains(p.Id) && p.DeletedAt == null)
            .Include(p => p.ProjectModules)
                .ThenInclude(pm => pm.AiModule)
            .ToListAsync();
        foreach (var sp in subProjects)
        {
            var steps = sp.ProjectModules
                .Where(pm => pm.IsActive && pm.AiModule.ModuleType != "Start")
                .Select(pm => new SubProjectStepDto(pm.StepName ?? pm.AiModule.Name, pm.AiModule.ModuleType))
                .ToList();
            subProjectSummaries[sp.Id] = new SubProjectSummaryDto(sp.Id, sp.Name, steps);
        }
    }

    var modules = project.ProjectModules.Select(pm =>
    {
        // Resolve effective model: inspector override takes precedence over module default
        var effectiveModel = pm.AiModule.ModelName;
        if (!string.IsNullOrEmpty(pm.Configuration))
        {
            try
            {
                using var cfgDoc = System.Text.Json.JsonDocument.Parse(pm.Configuration);
                if (cfgDoc.RootElement.TryGetProperty("modelName", out var mnEl)
                    && mnEl.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrEmpty(mnEl.GetString()))
                    effectiveModel = mnEl.GetString()!;
            }
            catch { }
        }
        SubProjectSummaryDto? subSummary = null;
        if (pm.SubProjectId is { } spId)
            subProjectSummaries.TryGetValue(spId, out subSummary);
        return new ProjectModuleResponse(pm.Id, pm.AiModuleId, pm.AiModule.Name,
            pm.AiModule.ModuleType, effectiveModel, pm.StepName,
            ModuleConfigKeys.NodeOnly(pm.Configuration), pm.IsActive,
            pm.PosX, pm.PosY,
            pm.AiModule.ModuleType == "Orchestrator"
                ? pm.OrchestratorOutputs.Select(o => new OrchestratorOutputResponse(
                    o.Id, o.OutputKey, o.Label, o.Prompt, o.DataType, o.SortOrder)).ToList()
                : null,
            pm.SubProjectId, subSummary);
    }).ToList();

    var connections = await db.ModuleConnections
        .Where(c => c.ProjectId == id)
        .Select(c => new ModuleConnectionResponse(c.Id, c.FromModuleId, c.FromPort, c.ToModuleId, c.ToPort, c.Format))
        .ToListAsync();

    return Results.Ok(new ProjectDetailResponse(
        project.Id, project.Name, project.Description, project.Context,
        project.CreatedAt, project.UpdatedAt, modules, project.GraphLayout, connections,
        project.ProjectType, project.TriggerType));
}).RequireAuthorization();

app.MapPut("/api/projects/{id}", async (
    Guid id, UpdateProjectRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null) return Results.NotFound();

    project.Name = req.Name;
    project.Description = req.Description;
    project.Context = req.Context;
    // Solo se toca la marca de prueba si el cliente la envia explicitamente.
    if (req.IsTestProject is { } isTest) project.IsTestProject = isTest;
    project.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new ProjectResponse(project.Id, project.Name, project.Description, project.Context,
        project.CreatedAt, project.UpdatedAt, project.IsPinned, project.IsTestProject, project.ProjectGroupId,
        project.ProjectType, project.TriggerType));
}).RequireAuthorization();

// ==================== Tipo de pipeline y trigger ====================

app.MapGet("/api/trigger-types", () =>
    Results.Ok(Server.Services.Triggers.TriggerTypes.All
        .Select(t => new TriggerTypeResponse(t.Id, t.Label, t.Description))))
    .RequireAuthorization();

app.MapGet("/api/projects/{id:guid}/trigger", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id && p.DeletedAt == null);
    if (project is null) return Results.NotFound();

    var state = await db.ProjectTriggerStates.FirstOrDefaultAsync(s => s.ProjectId == id);
    return Results.Ok(ToTriggerResponse(project, state));
}).RequireAuthorization();

// Cambia el tipo del pipeline (Normal/Trigger), el evento que lo dispara y su
// configuracion. El modulo de entrada se renombra a "Trigger" o "Inicio" segun el
// tipo, salvo que el usuario le haya puesto otro nombre.
app.MapPut("/api/projects/{id:guid}/trigger", async (
    Guid id, UpdateProjectTriggerRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (!Server.Services.Triggers.ProjectTypes.IsValid(req.ProjectType))
        return Results.BadRequest(new { error = "Tipo de pipeline no valido." });
    var isTrigger = req.ProjectType == Server.Services.Triggers.ProjectTypes.Trigger;
    var triggerType = isTrigger && !string.IsNullOrWhiteSpace(req.TriggerType) ? req.TriggerType : null;
    if (triggerType is not null && !Server.Services.Triggers.TriggerTypes.IsValid(triggerType))
        return Results.BadRequest(new { error = "Tipo de trigger no valido." });

    var project = await db.Projects
        .Include(p => p.ProjectModules).ThenInclude(pm => pm.AiModule)
        .FirstOrDefaultAsync(p => p.Id == id && p.DeletedAt == null);
    if (project is null) return Results.NotFound();

    // La configuracion se guarda normalizada y se conserva al volver a Normal, para
    // no perderla si el usuario cambia de idea.
    var config = req.TriggerConfig ?? project.TriggerConfig;
    if (triggerType == Server.Services.Triggers.TriggerTypes.DriveNewFile)
        config = Server.Services.Triggers.DriveTriggerConfig.Parse(config).Serialize();
    else if (triggerType is null)
        config = project.TriggerConfig;

    var watchChanged = project.ProjectType != req.ProjectType || project.TriggerType != triggerType;
    var configChanged = project.TriggerConfig != config;

    project.ProjectType = req.ProjectType;
    project.TriggerType = triggerType;
    project.TriggerConfig = config;
    project.UpdatedAt = DateTime.UtcNow;

    foreach (var pm in project.ProjectModules.Where(pm => pm.AiModule.ModuleType == "Start"))
    {
        var renamed = Server.Services.Triggers.ProjectTypes.RenameEntryStep(pm.StepName, project.ProjectType);
        if (renamed != pm.StepName)
        {
            pm.StepName = renamed;
            pm.UpdatedAt = DateTime.UtcNow;
        }
    }

    var state = await db.ProjectTriggerStates.FirstOrDefaultAsync(s => s.ProjectId == id);
    if (watchChanged)
    {
        // Al activar (o reactivar) un trigger se empieza de cero: lo que llego mientras
        // estaba apagado no dispara, solo forma la nueva linea base.
        if (state is not null) db.ProjectTriggerStates.Remove(state);
        await db.TriggerSeenItems.Where(i => i.ProjectId == id).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
        state = null;
    }
    if (isTrigger && triggerType is not null && (watchChanged || configChanged))
    {
        // Momento de activacion: lo que se suba a partir de ahora dispara aunque la
        // primera consulta (linea base) aun no haya pasado. Y se consulta en el
        // siguiente ciclo, sin esperar al intervalo.
        if (state is null)
        {
            state = new ProjectTriggerState { ProjectId = id, ConfigKey = "" };
            db.ProjectTriggerStates.Add(state);
        }
        state.ArmedAt = DateTime.UtcNow;
        state.LastCheckedAt = null;
        state.LastError = null;
        state.UpdatedAt = DateTime.UtcNow;
    }

    await db.SaveChangesAsync();
    return Results.Ok(ToTriggerResponse(project, state));
}).RequireAuthorization();

// Explorador de carpetas de Drive: sin parentId, el nivel raiz de lo que ve la cuenta
// de servicio (unidades compartidas y carpetas compartidas con ella); con parentId,
// sus subcarpetas. Devuelve tambien el email de la cuenta, para indicar con quien
// hay que compartir una carpeta que no aparece.
app.MapGet("/api/google-drive/folders", async (
    Guid apiKeyId, string? parentId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.GoogleDrive.GoogleDriveService drive) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(apiKeyId);
    if (key is null || key.ProviderType != Server.Services.Triggers.TriggerBackgroundService.DriveApiKeyProvider)
        return Results.BadRequest(new { error = "La API key no existe o no es de Google Drive." });

    try
    {
        var creds = Server.Services.GoogleDrive.GoogleDriveService.ParseCredentials(key.EncryptedKey);
        var folders = await drive.ListFoldersAsync(key.EncryptedKey, parentId, ctx.RequestAborted);
        return Results.Ok(new DriveFolderListResponse(
            folders.Select(f => new DriveFolderEntryResponse(f.Id, f.Name, f.IsSharedDrive)).ToList(),
            creds.ClientEmail));
    }
    catch (Server.Services.GoogleDrive.GoogleDriveException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// Fuerza que el trigger se consulte en el siguiente ciclo (menos de un minuto) sin
// esperar a su intervalo. Util para probar tras subir un archivo.
app.MapPost("/api/projects/{id:guid}/trigger/check-now", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id && p.DeletedAt == null);
    if (project is null) return Results.NotFound();

    await db.ProjectTriggerStates
        .Where(s => s.ProjectId == id)
        .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastCheckedAt, (DateTime?)null));
    var state = await db.ProjectTriggerStates.FirstOrDefaultAsync(s => s.ProjectId == id);
    return Results.Ok(ToTriggerResponse(project, state));
}).RequireAuthorization();

// Comprueba que la cuenta de servicio de una API key "GoogleDrive" ve la carpeta:
// devuelve su nombre y cuantos archivos tiene. Para validar el trigger antes de activarlo.
app.MapPost("/api/google-drive/check-folder", async (
    DriveFolderCheckRequest req, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.GoogleDrive.GoogleDriveService drive) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(req.ApiKeyId);
    if (key is null || key.ProviderType != Server.Services.Triggers.TriggerBackgroundService.DriveApiKeyProvider)
        return Results.BadRequest(new { error = "La API key no existe o no es de Google Drive." });

    var folderId = Server.Services.Triggers.DriveTriggerConfig.ExtractFolderId(req.Folder);
    if (folderId is null)
        return Results.BadRequest(new { error = "No se reconoce la carpeta: pega la URL de la carpeta de Drive o su ID." });

    try
    {
        var creds = Server.Services.GoogleDrive.GoogleDriveService.ParseCredentials(key.EncryptedKey);
        var folder = await drive.GetFolderAsync(key.EncryptedKey, folderId, ctx.RequestAborted);
        var files = await drive.ListFilesAsync(key.EncryptedKey, folderId, ctx.RequestAborted);
        return Results.Ok(new DriveFolderCheckResponse(folder.Id, folder.Name, files.Count, creds.ClientEmail));
    }
    catch (Server.Services.GoogleDrive.GoogleDriveException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// Fija o desfija un proyecto para que aparezca primero en el listado.
// No toca UpdatedAt: fijar no es una edicion del contenido del proyecto.
app.MapPut("/api/projects/{id}/pin", async (
    Guid id, SetProjectPinRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null) return Results.NotFound();

    project.IsPinned = req.IsPinned;
    await db.SaveChangesAsync();

    return Results.Ok(new ProjectResponse(project.Id, project.Name, project.Description, project.Context,
        project.CreatedAt, project.UpdatedAt, project.IsPinned, project.IsTestProject, project.ProjectGroupId,
        project.ProjectType, project.TriggerType));
}).RequireAuthorization();

// Mueve un pipeline de proyecto (agrupacion). null lo deja sin agrupar.
// No toca UpdatedAt del pipeline salvo el propio cambio de agrupacion.
app.MapPut("/api/projects/{id}/group", async (
    Guid id, SetProjectGroupRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null || project.DeletedAt is not null) return Results.NotFound();

    if (req.ProjectGroupId is { } groupId)
    {
        var exists = await db.ProjectGroups.AnyAsync(g => g.Id == groupId);
        if (!exists) return Results.BadRequest(new { error = "El proyecto indicado no existe." });
    }

    project.ProjectGroupId = req.ProjectGroupId;
    await db.SaveChangesAsync();

    return Results.Ok(new ProjectResponse(project.Id, project.Name, project.Description, project.Context,
        project.CreatedAt, project.UpdatedAt, project.IsPinned, project.IsTestProject, project.ProjectGroupId,
        project.ProjectType, project.TriggerType));
}).RequireAuthorization();

// Save full graph: node positions, connections and module configuration.
app.MapPut("/api/projects/{projectId}/graph/save", async (
    Guid projectId, SaveGraphRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var modules = await db.ProjectModules
        .Include(x => x.AiModule)
        .Where(x => x.ProjectId == projectId)
        .ToListAsync();

    var now = DateTime.UtcNow;

    // 1. Update node positions
    foreach (var pos in req.Positions)
    {
        var pm = modules.FirstOrDefault(m => m.Id == pos.ModuleId);
        if (pm is null) continue;
        pm.PosX = pos.PosX;
        pm.PosY = pos.PosY;
        pm.UpdatedAt = now;
    }

    // 2. Replace all connections (delete old, insert new)
    var oldConnections = await db.ModuleConnections
        .Where(c => c.ProjectId == projectId)
        .ToListAsync();
    Console.WriteLine($"[SaveGraph] Removing {oldConnections.Count} old connections, inserting {req.Connections.Count} new");
    db.ModuleConnections.RemoveRange(oldConnections);

    var moduleIds = modules.Select(m => m.Id).ToHashSet();
    var insertedCount = 0;
    foreach (var conn in req.Connections)
    {
        if (!moduleIds.Contains(conn.FromModuleId) || !moduleIds.Contains(conn.ToModuleId))
        {
            Console.WriteLine($"[SaveGraph] Skipping connection {conn.FromPort}→{conn.ToPort}: module not found");
            continue;
        }
        db.ModuleConnections.Add(new ModuleConnection
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            FromModuleId = conn.FromModuleId,
            FromPort = conn.FromPort,
            ToModuleId = conn.ToModuleId,
            ToPort = conn.ToPort,
            Format = string.IsNullOrWhiteSpace(conn.Format) ? null : conn.Format,
            CreatedAt = now
        });
        insertedCount++;
    }
    Console.WriteLine($"[SaveGraph] Inserted {insertedCount} connections");
    // Persist scene counts into module Configuration
    if (req.SceneCounts is { Count: > 0 })
    {
        foreach (var sc in req.SceneCounts)
        {
            var pm = modules.FirstOrDefault(m => m.Id == sc.ModuleId);
            if (pm is null) continue;

            var configDict = new Dictionary<string, object>();
            if (!string.IsNullOrWhiteSpace(pm.Configuration))
            {
                try
                {
                    var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(pm.Configuration);
                    if (existing is not null)
                        foreach (var kv in existing)
                            configDict[kv.Key] = kv.Value;
                }
                catch { /* ignore malformed config */ }
            }

            configDict["sceneCount"] = sc.SceneCount;
            pm.Configuration = System.Text.Json.JsonSerializer.Serialize(configDict);
            pm.UpdatedAt = now;
        }
    }

    // 7. Persist module config entries
    if (req.ModuleConfigs is { Count: > 0 })
    {
        foreach (var mc in req.ModuleConfigs)
        {
            var pm = modules.FirstOrDefault(m => m.Id == mc.ModuleId);
            if (pm is null) continue;

            var configDict = new Dictionary<string, object>();
            if (!string.IsNullOrWhiteSpace(pm.Configuration))
            {
                try
                {
                    var existing = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(pm.Configuration);
                    if (existing is not null)
                        foreach (var kv in existing)
                            configDict[kv.Key] = kv.Value;
                }
                catch { /* ignore malformed config */ }
            }

            // Empty value: remove key from config
            if (string.IsNullOrEmpty(mc.Value))
            {
                configDict.Remove(mc.Key);
            }
            // Parse value: try bool, then int, then JSON array/object, then string
            else if (bool.TryParse(mc.Value, out var boolVal))
                configDict[mc.Key] = boolVal;
            else if (int.TryParse(mc.Value, out var intVal))
                configDict[mc.Key] = intVal;
            else if (mc.Value.Length > 1 && (mc.Value[0] == '[' || mc.Value[0] == '{'))
            {
                try { configDict[mc.Key] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(mc.Value); }
                catch { configDict[mc.Key] = mc.Value; }
            }
            else
                configDict[mc.Key] = mc.Value;

            pm.Configuration = System.Text.Json.JsonSerializer.Serialize(configDict);
            pm.UpdatedAt = now;
        }
    }

    project.UpdatedAt = now;
    await db.SaveChangesAsync();
    return Results.Ok();
}).RequireAuthorization();

// ==================== Papelera de pipelines ====================
// Borrar un pipeline es un borrado logico: se marca DeletedAt y se guarda entero
// (modulos, conexiones, ejecuciones y archivos). Deja de listarse, de ejecutarse y
// de programarse, pero permanece en la papelera indefinidamente: solo desaparece
// cuando el usuario lo elimina desde ahi.

app.MapDelete("/api/projects/{id:guid}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation, IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null) return Results.NotFound();
    // Ya estaba en la papelera: no se re-marca para no perder la fecha original.
    if (project.DeletedAt is not null) return Results.NoContent();

    project.DeletedAt = DateTime.UtcNow;

    // Un pipeline en la papelera no puede seguir trabajando: se corta lo que tenga
    // en curso, igual que hacia el borrado definitivo al llevarse sus ejecuciones.
    cancellation.Cancel(id);
    var active = await db.ProjectExecutions
        .Where(e => e.ProjectId == id && (e.Status == "Running" || e.Status.StartsWith("Waiting")))
        .ToListAsync();
    if (active.Count > 0)
    {
        var now = DateTime.UtcNow;
        var execIds = active.Select(e => e.Id).ToList();
        foreach (var exec in active)
        {
            exec.Status = "Cancelled";
            exec.CompletedAt = now;
            exec.PausedAtModuleId = null;
            exec.PausedStepData = null;
        }

        var steps = await db.StepExecutions
            .Where(s => execIds.Contains(s.ExecutionId)
                && (s.Status == "Running" || s.Status.StartsWith("Waiting")))
            .ToListAsync();
        foreach (var st in steps)
        {
            st.Status = "Cancelled";
            st.CompletedAt = now;
        }
    }

    await db.SaveChangesAsync();

    if (active.Count > 0)
        await hub.Clients.Group(id.ToString()).SendAsync("ExecutionCancelled");

    return Results.NoContent();
}).RequireAuthorization();

// Contenido de la papelera, lo ultimo borrado primero. No caduca: mientras el
// usuario no elimine un pipeline desde aqui, sigue apareciendo.
app.MapGet("/api/projects/trash", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var trashed = await db.Projects
        .Where(p => p.DeletedAt != null)
        .OrderByDescending(p => p.DeletedAt)
        .Select(p => new TrashedProjectResponse(
            p.Id, p.Name, p.Description, p.IsTestProject,
            p.ProjectGroupId,
            p.ProjectGroup != null ? p.ProjectGroup.Name : null,
            p.CreatedAt, p.DeletedAt!.Value,
            db.ProjectModules.Count(pm => pm.ProjectId == p.Id),
            db.ProjectExecutions.Count(e => e.ProjectId == p.Id)))
        .ToListAsync();

    return Results.Ok(trashed);
}).RequireAuthorization();

// Devuelve el pipeline al listado, con su proyecto si aquel sigue existiendo
// (si se borro mientras estaba en la papelera, vuelve como "sin proyecto").
app.MapPost("/api/projects/{id:guid}/restore", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null || project.DeletedAt is null) return Results.NotFound();

    project.DeletedAt = null;

    // La programacion se reanuda desde ahora: si no, el primer tick tras restaurar
    // dispararia la ejecucion que quedo vencida mientras estaba en la papelera.
    var schedule = await db.ProjectSchedules.FirstOrDefaultAsync(sc => sc.ProjectId == id);
    if (schedule is not null && schedule.IsEnabled)
    {
        schedule.NextRunAt = Server.Services.Scheduler.SchedulerBackgroundService.ComputeNextRun(
            schedule.CronExpression, schedule.TimeZone, DateTime.UtcNow);
        schedule.UpdatedAt = DateTime.UtcNow;
    }

    await db.SaveChangesAsync();

    return Results.Ok(new ProjectResponse(project.Id, project.Name, project.Description, project.Context,
        project.CreatedAt, project.UpdatedAt, project.IsPinned, project.IsTestProject, project.ProjectGroupId,
        project.ProjectType, project.TriggerType));
}).RequireAuthorization();

// Borrado definitivo: solo desde la papelera y solo a peticion expresa del usuario.
// Se lleva por cascada modulos, conexiones, ejecuciones, logs y archivos.
app.MapDelete("/api/projects/{id:guid}/permanent", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(id);
    if (project is null) return Results.NotFound();
    if (project.DeletedAt is null)
        return Results.BadRequest(new { error = "Solo se pueden eliminar definitivamente los pipelines que estan en la papelera." });

    db.Projects.Remove(project);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

app.MapPost("/api/projects/{id}/duplicate", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var source = await db.Projects
        .Include(p => p.ProjectModules)
            .ThenInclude(pm => pm.AiModule)
        .Include(p => p.ProjectModules)
            .ThenInclude(pm => pm.OrchestratorOutputs)
        .FirstOrDefaultAsync(p => p.Id == id && p.DeletedAt == null);

    if (source is null) return Results.NotFound();

    // Load connections from source project
    var sourceConnections = await db.ModuleConnections
        .Where(c => c.ProjectId == id)
        .ToListAsync();

    var newProject = new Project
    {
        Id = Guid.NewGuid(),
        Name = source.Name + " (copia)",
        Description = source.Description,
        Context = source.Context,
        IsTestProject = source.IsTestProject,
        // La copia es del mismo tipo y vigila lo mismo; su linea base es propia, asi
        // que no dispara con los archivos que ya existian.
        ProjectType = source.ProjectType,
        TriggerType = source.TriggerType,
        TriggerConfig = source.TriggerConfig,
        // La copia se queda en el mismo proyecto que el original.
        ProjectGroupId = source.ProjectGroupId,
        InstagramConnectionId = source.InstagramConnectionId,
        TikTokConnectionId = source.TikTokConnectionId,
        PinterestConnectionId = source.PinterestConnectionId,
        ThreadsConnectionId = source.ThreadsConnectionId,
        TelegramConnectionId = source.TelegramConnectionId,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.Projects.Add(newProject);

    // Map old module IDs to new module IDs
    var moduleIdMap = new Dictionary<Guid, Guid>();

    foreach (var pm in source.ProjectModules)
    {
        var newId = Guid.NewGuid();
        moduleIdMap[pm.Id] = newId;

        db.ProjectModules.Add(new ProjectModule
        {
            Id = newId,
            ProjectId = newProject.Id,
            AiModuleId = pm.AiModuleId,
            StepName = pm.StepName,
            // Solo lo del nodo: lo del modulo (prompt, voz, tamano...) se lee siempre
            // del modulo y una copia aqui se quedaria congelada.
            Configuration = ModuleConfigKeys.NodeOnly(pm.Configuration),
            IsActive = pm.IsActive,
            PosX = pm.PosX,
            PosY = pm.PosY,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
    }

    // Copy connections, remapping module IDs
    foreach (var conn in sourceConnections)
    {
        if (moduleIdMap.TryGetValue(conn.FromModuleId, out var newFromId)
            && moduleIdMap.TryGetValue(conn.ToModuleId, out var newToId))
        {
            db.ModuleConnections.Add(new ModuleConnection
            {
                Id = Guid.NewGuid(),
                ProjectId = newProject.Id,
                FromModuleId = newFromId,
                FromPort = conn.FromPort,
                ToModuleId = newToId,
                ToPort = conn.ToPort,
                CreatedAt = DateTime.UtcNow
            });
        }
    }

    // Copy orchestrator outputs, remapping module IDs
    foreach (var pm in source.ProjectModules)
    {
        if (pm.OrchestratorOutputs is null) continue;
        foreach (var o in pm.OrchestratorOutputs)
        {
            db.OrchestratorOutputs.Add(new OrchestratorOutput
            {
                Id = Guid.NewGuid(),
                ProjectModuleId = moduleIdMap[pm.Id],
                OutputKey = o.OutputKey,
                Label = o.Label,
                Prompt = o.Prompt,
                DataType = o.DataType,
                SortOrder = o.SortOrder,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }
    }

    // Copy pipeline variables (definitions + defaults)
    var sourceVariables = await db.ProjectVariables.Where(c => c.ProjectId == id).ToListAsync();
    foreach (var c in sourceVariables)
    {
        db.ProjectVariables.Add(new ProjectVariable
        {
            Id = Guid.NewGuid(),
            ProjectId = newProject.Id,
            Key = c.Key,
            Description = c.Description,
            SortOrder = c.SortOrder,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
    }

    // Copy schedule if the source project has one
    var sourceSchedule = await db.ProjectSchedules.FirstOrDefaultAsync(s => s.ProjectId == id);
    if (sourceSchedule is not null)
    {
        db.ProjectSchedules.Add(new ProjectSchedule
        {
            Id = Guid.NewGuid(),
            ProjectId = newProject.Id,
            IsEnabled = sourceSchedule.IsEnabled,
            CronExpression = sourceSchedule.CronExpression,
            TimeZone = sourceSchedule.TimeZone,
            UserInput = sourceSchedule.UserInput,
            VariablesJson = sourceSchedule.VariablesJson,
            UseHistory = sourceSchedule.UseHistory,
            UsePromptQueue = sourceSchedule.UsePromptQueue,
            AutoPlanTopics = sourceSchedule.AutoPlanTopics,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
    }

    await db.SaveChangesAsync();

    return Results.Created($"/api/projects/{newProject.Id}",
        new ProjectResponse(newProject.Id, newProject.Name, newProject.Description,
            newProject.Context, newProject.CreatedAt, newProject.UpdatedAt,
            newProject.IsPinned, newProject.IsTestProject, newProject.ProjectGroupId,
            newProject.ProjectType, newProject.TriggerType));
}).RequireAuthorization();

// ==================== ProjectModule (Pipeline) Endpoints ====================

app.MapPost("/api/projects/{projectId}/modules", async (
    Guid projectId, AddProjectModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var module = await db.AiModules.FindAsync(req.AiModuleId);
    if (module is null) return Results.BadRequest(new { error = "Modulo no encontrado" });
    if (string.Equals(module.ProviderType, "System", StringComparison.OrdinalIgnoreCase)
        && module.ModuleType == "Scene")
        return Results.BadRequest(new { error = "Los modulos de recursos solo pueden ser Archivos o Texto plano." });

    // Prevent adding a second Start module
    if (module.ModuleType == "Start")
    {
        var existingStart = await db.ProjectModules
            .AnyAsync(pm => pm.ProjectId == projectId && pm.AiModule.ModuleType == "Start");
        if (existingStart)
            return Results.BadRequest(new { error = "El pipeline ya tiene un modulo de Inicio. Solo puede existir uno." });
    }

    var pm = new ProjectModule
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        AiModuleId = req.AiModuleId,
        StepName = req.StepName,
        // El nodo arranca con lo que el canvas lee del nodo (n, numberOfImages,
        // sceneCount: cuantas salidas pinta). Lo que solo se edita en el modulo no se
        // copia: la copia ganaba al modulo y sus cambios dejaban de llegar al nodo.
        Configuration = req.Configuration ?? ModuleConfigKeys.NodeOnly(module.Configuration),
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    db.ProjectModules.Add(pm);
    await db.SaveChangesAsync();

    // Resolve effective model from configuration override
    var addEffectiveModel = module.ModelName;
    if (!string.IsNullOrEmpty(pm.Configuration))
    {
        try
        {
            using var cfgDoc = System.Text.Json.JsonDocument.Parse(pm.Configuration);
            if (cfgDoc.RootElement.TryGetProperty("modelName", out var mnEl)
                && mnEl.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrEmpty(mnEl.GetString()))
                addEffectiveModel = mnEl.GetString()!;
        }
        catch { }
    }
    return Results.Created($"/api/projects/{projectId}/modules/{pm.Id}",
        new ProjectModuleResponse(pm.Id, pm.AiModuleId, module.Name,
            module.ModuleType, addEffectiveModel, pm.StepName,
            ModuleConfigKeys.NodeOnly(pm.Configuration), pm.IsActive, pm.PosX, pm.PosY));
}).RequireAuthorization();

// Inserta un proyecto entero como un unico nodo "SubProject" dentro de otro
// pipeline. La entrada del nodo alimenta el Inicio del proyecto insertado y su
// salida terminal vuelve al pipeline padre. Se rechaza cualquier referencia que
// genere recursion (directa o indirecta).
app.MapPost("/api/projects/{projectId}/subprojects", async (
    Guid projectId, AddSubProjectRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    if (req.SubProjectId == projectId)
        return Results.BadRequest(new { error = "Un proyecto no puede insertarse a si mismo." });

    var target = await db.Projects.FindAsync(req.SubProjectId);
    if (target is null || target.DeletedAt is not null)
        return Results.BadRequest(new { error = "El proyecto a insertar no existe." });

    // Recursion indirecta: si el proyecto insertado ya depende (transitivamente)
    // del proyecto actual, insertarlo crearia un ciclo.
    if (await WouldCreateSubProjectCycleAsync(db, projectId, req.SubProjectId))
        return Results.BadRequest(new { error = "No se puede insertar: generaria una referencia ciclica entre proyectos." });

    // Modulo de sistema compartido que da tipo "SubProject" al nodo.
    var subProjectModule = await SystemModuleCatalog.EnsureModuleAsync(
        db, SystemModuleCatalog.DefaultModules.First(d => d.ModuleType == "SubProject"));

    var pm = new ProjectModule
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        AiModuleId = subProjectModule.Id,
        SubProjectId = req.SubProjectId,
        StepName = string.IsNullOrWhiteSpace(req.StepName) ? target.Name : req.StepName,
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.ProjectModules.Add(pm);
    await db.SaveChangesAsync();

    var steps = await db.ProjectModules
        .Where(x => x.ProjectId == req.SubProjectId && x.IsActive && x.AiModule.ModuleType != "Start")
        .Select(x => new SubProjectStepDto(x.StepName ?? x.AiModule.Name, x.AiModule.ModuleType))
        .ToListAsync();
    var summary = new SubProjectSummaryDto(target.Id, target.Name, steps);

    return Results.Created($"/api/projects/{projectId}/modules/{pm.Id}",
        new ProjectModuleResponse(pm.Id, pm.AiModuleId, subProjectModule.Name,
            subProjectModule.ModuleType, subProjectModule.ModelName, pm.StepName,
            ModuleConfigKeys.NodeOnly(pm.Configuration), pm.IsActive, pm.PosX, pm.PosY, null,
            pm.SubProjectId, summary));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId}/modules/{id}", async (
    Guid projectId, Guid id, UpdateProjectModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var pm = await db.ProjectModules
        .Include(x => x.AiModule)
        .FirstOrDefaultAsync(x => x.Id == id && x.ProjectId == projectId);
    if (pm is null) return Results.NotFound();

    pm.StepName = req.StepName;
    pm.Configuration = req.Configuration;
    pm.IsActive = req.IsActive;
    pm.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    // Resolve effective model from configuration override
    var updateEffectiveModel = pm.AiModule.ModelName;
    if (!string.IsNullOrEmpty(pm.Configuration))
    {
        try
        {
            using var cfgDoc = System.Text.Json.JsonDocument.Parse(pm.Configuration);
            if (cfgDoc.RootElement.TryGetProperty("modelName", out var mnEl)
                && mnEl.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrEmpty(mnEl.GetString()))
                updateEffectiveModel = mnEl.GetString()!;
        }
        catch { }
    }
    return Results.Ok(new ProjectModuleResponse(pm.Id, pm.AiModuleId, pm.AiModule.Name,
        pm.AiModule.ModuleType, updateEffectiveModel, pm.StepName,
        ModuleConfigKeys.NodeOnly(pm.Configuration), pm.IsActive, pm.PosX, pm.PosY));
}).RequireAuthorization();

// Reapunta un nodo del pipeline a otro modulo de catalogo (mismo tipo). Se usa al
// duplicar un modulo compartido con cambios, para que el nodo use la copia nueva.
app.MapPut("/api/projects/{projectId}/modules/{id}/reassign", async (
    Guid projectId, Guid id, ReassignProjectModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var pm = await db.ProjectModules
        .Include(x => x.AiModule)
        .FirstOrDefaultAsync(x => x.Id == id && x.ProjectId == projectId);
    if (pm is null) return Results.NotFound();

    var newModule = await db.AiModules.FindAsync(req.AiModuleId);
    if (newModule is null) return Results.BadRequest(new { error = "El modulo destino no existe." });

    // Solo permitir reapuntar a un modulo del mismo tipo para no romper puertos ni conexiones.
    if (newModule.ModuleType != pm.AiModule.ModuleType)
        return Results.BadRequest(new { error = "El modulo destino debe ser del mismo tipo." });

    pm.AiModuleId = newModule.Id;
    pm.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    return Results.Ok(new ProjectModuleResponse(pm.Id, pm.AiModuleId, newModule.Name,
        newModule.ModuleType, newModule.ModelName, pm.StepName,
        ModuleConfigKeys.NodeOnly(pm.Configuration), pm.IsActive, pm.PosX, pm.PosY));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId}/modules/{id}", async (
    Guid projectId, Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var pm = await db.ProjectModules
        .Include(x => x.AiModule)
        .FirstOrDefaultAsync(x => x.Id == id && x.ProjectId == projectId);
    if (pm is null) return Results.NotFound();

    // Prevent deleting the mandatory Start module
    if (pm.AiModule?.ModuleType == "Start")
        return Results.BadRequest(new { error = "No se puede eliminar el modulo de Inicio. Es obligatorio en cada pipeline." });

    // Remove related StepExecutions (and their files via cascade) to avoid FK Restrict violation
    var stepExecutions = await db.StepExecutions
        .Where(se => se.ProjectModuleId == id)
        .ToListAsync();
    if (stepExecutions.Count > 0)
        db.StepExecutions.RemoveRange(stepExecutions);

    db.ProjectModules.Remove(pm);
    await db.SaveChangesAsync();

    return Results.NoContent();
}).RequireAuthorization();

// ==================== Project Variables Endpoints ====================
// Variables del pipeline: se declaran una vez en el proyecto ("tematica", "keyword")
// y su valor se elige en cada ejecucion. Ver Server/Services/Ai/ExecutionVariables.cs.

static ProjectVariableResponse ToVariableResponse(ProjectVariable c) =>
    new(c.Id, c.ProjectId, c.Key, c.Description, c.SortOrder, c.CreatedAt, c.UpdatedAt,
        c.Type, c.SourceModuleId);

// Valida el tipo de una variable y, si es de carpeta, el directorio del que salen sus
// opciones: un nodo que no existe (o que no es un Directorio) dejaria el desplegable
// vacio sin explicar por que.
static async Task<(string? Type, Guid? SourceModuleId, string? Error)> ResolveVariableTypeAsync(
    UserDbContext db, Guid projectId, string? rawType, Guid? sourceModuleId)
{
    var type = ProjectVariableTypes.Normalize(rawType);
    if (type is null)
        return (null, null, $"Tipo de variable no reconocido. Admitidos: {string.Join(", ", ProjectVariableTypes.All)}.");

    // La biblioteca solo tiene sentido en las variables de carpeta: guardarla en una
    // de texto dejaria una referencia invisible que nadie aplica.
    if (!ProjectVariableTypes.IsFolder(type))
        return (type, null, null);

    if (sourceModuleId is not { } moduleId) return (type, null, null);

    var isDirectory = await db.ProjectModules
        .Include(pm => pm.AiModule)
        .AnyAsync(pm => pm.Id == moduleId && pm.ProjectId == projectId
            && pm.AiModule.ModuleType == FileDirectoryIndex.ModuleType);

    return isDirectory
        ? (type, moduleId, null)
        : (null, null, "El directorio indicado no es un nodo Directorio de archivos de este pipeline.");
}

app.MapGet("/api/projects/{projectId:guid}/variables", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var variables = await db.ProjectVariables
        .Where(c => c.ProjectId == projectId)
        .OrderBy(c => c.SortOrder).ThenBy(c => c.CreatedAt)
        .ToListAsync();

    return Results.Ok(variables.Select(ToVariableResponse).ToList());
}).RequireAuthorization();

// Carpetas de las bibliotecas del pipeline: alimentan el desplegable de las
// variables de tipo carpeta, tanto al declararlas como al dar valor a una ejecucion.
app.MapGet("/api/projects/{projectId:guid}/directory-folders", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um,
    ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var directories = await db.ProjectModules
        .Include(pm => pm.AiModule)
        .Where(pm => pm.ProjectId == projectId
            && pm.AiModule.ModuleType == FileDirectoryIndex.ModuleType)
        .ToListAsync();

    // Solo hacen falta las carpetas, no las URLs: asi un indice con alguna entrada
    // rota sigue ofreciendo las carpetas que declara.
    var result = directories
        .Select(node => new DirectoryFoldersResponse(
            node.Id,
            node.StepName ?? node.AiModule.Name,
            FileDirectoryIndex.ReadFolders(FileDirectoryIndex.ReadConfig(
                null, node.Configuration, FileDirectoryIndex.IndexConfigKey))))
        .ToList();

    return Results.Ok(result);
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/variables", async (
    Guid projectId, CreateProjectVariableRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    if (!ExecutionVariables.IsValidKey(req.Key))
        return Results.BadRequest(new { error = "La clave solo admite letras, digitos y guion bajo, no puede empezar por digito y tiene un maximo de 50 caracteres." });

    var key = req.Key.Trim();
    var duplicated = await db.ProjectVariables
        .AnyAsync(c => c.ProjectId == projectId && c.Key.ToLower() == key.ToLower());
    if (duplicated)
        return Results.BadRequest(new { error = $"Ya existe una variable '{key}' en este proyecto." });

    var (type, sourceModuleId, typeError) =
        await ResolveVariableTypeAsync(db, projectId, req.Type, req.SourceModuleId);
    if (typeError is not null) return Results.BadRequest(new { error = typeError });

    var now = DateTime.UtcNow;
    var variable = new ProjectVariable
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        Key = key,
        Description = req.Description,
        Type = type!,
        SourceModuleId = sourceModuleId,
        SortOrder = req.SortOrder,
        CreatedAt = now,
        UpdatedAt = now,
    };

    db.ProjectVariables.Add(variable);
    await db.SaveChangesAsync();

    return Results.Created($"/api/projects/{projectId}/variables/{variable.Id}", ToVariableResponse(variable));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId:guid}/variables/{variableId:guid}", async (
    Guid projectId, Guid variableId, UpdateProjectVariableRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var variable = await db.ProjectVariables
        .FirstOrDefaultAsync(c => c.Id == variableId && c.ProjectId == projectId);
    if (variable is null) return Results.NotFound();

    if (!ExecutionVariables.IsValidKey(req.Key))
        return Results.BadRequest(new { error = "La clave solo admite letras, digitos y guion bajo, no puede empezar por digito y tiene un maximo de 50 caracteres." });

    var key = req.Key.Trim();
    var duplicated = await db.ProjectVariables
        .AnyAsync(c => c.ProjectId == projectId && c.Id != variableId && c.Key.ToLower() == key.ToLower());
    if (duplicated)
        return Results.BadRequest(new { error = $"Ya existe una variable '{key}' en este proyecto." });

    var (type, sourceModuleId, typeError) =
        await ResolveVariableTypeAsync(db, projectId, req.Type, req.SourceModuleId);
    if (typeError is not null) return Results.BadRequest(new { error = typeError });

    variable.Key = key;
    variable.Description = req.Description;
    variable.Type = type!;
    variable.SourceModuleId = sourceModuleId;
    variable.SortOrder = req.SortOrder;
    variable.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(ToVariableResponse(variable));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId:guid}/variables/{variableId:guid}", async (
    Guid projectId, Guid variableId,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var variable = await db.ProjectVariables
        .FirstOrDefaultAsync(c => c.Id == variableId && c.ProjectId == projectId);
    if (variable is null) return Results.NotFound();

    db.ProjectVariables.Remove(variable);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Execution Endpoints ====================

app.MapPost("/api/projects/{projectId}/execute", async (
    Guid projectId, ExecuteProjectRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation,
    IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    // Un pipeline en la papelera no se ejecuta: primero hay que restaurarlo.
    var project = await db.Projects.FindAsync(projectId);
    if (project is null || project.DeletedAt is not null) return Results.NotFound();

    var user = await um.GetUserAsync(ctx.User);
    var claims = await um.GetClaimsAsync(user!);
    var tenantDbName = claims.First(c => c.Type == "db_name").Value;

    var ct = cancellation.Register(projectId);

    // Fire-and-forget: run pipeline in background, return immediately
    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var bgFactory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var bgDb = bgFactory.Create(tenantDbName);
            var executor = scope.ServiceProvider.GetRequiredService<IPipelineExecutor>();

            var execution = await executor.ExecuteAsync(
                projectId, req.UserInput, bgDb, tenantDbName, ct, req.UseHistory, req.Variables);

            // Load full result for client
            var exec = await bgDb.ProjectExecutions
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.Files)
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.ProjectModule)
                        .ThenInclude(pm => pm.AiModule)
                .FirstAsync(e => e.Id == execution.Id);

            var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
                new StepExecutionResponse(s.Id, s.ProjectModuleId,
                    s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
                    s.Status, s.InputData, s.OutputData, s.ErrorMessage,
                    s.CreatedAt, s.CompletedAt, s.EstimatedCost,
                    s.Files.Select(f => new ExecutionFileResponse(
                        f.Id, f.FileName, f.ContentType, f.FilePath,
                        f.Direction, f.FileSize, f.CreatedAt)).ToList()
                )).ToList();

            var detail = new ExecutionDetailResponse(
                exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
                exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
                ExecutionVariables.Parse(exec.VariablesJson));

            // Notify client via SignalR — use specific event based on status
            if (exec.Status == "WaitingForReview")
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("OrchestratorWaitingForReview", detail);
            }
            else if (exec.Status == "WaitingForCheckpoint")
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("CheckpointWaitingForReview", detail);
            }
            else
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("ExecutionCompleted", detail);
            }
        }
        catch (OperationCanceledException)
        {
            // User cancelled the run. The executor already persisted the "Cancelled"
            // status, so just tell the client to refresh — this is not an error.
            Console.WriteLine($"[Pipeline] Execution cancelled by user for project {projectId}");
            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionCancelled");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Pipeline] Execution failed for project {projectId}: {ex}");

            // Persist failure in DB so it shows in execution history
            try
            {
                using var errScope = app.Services.CreateScope();
                var errFactory = errScope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
                await using var errDb = errFactory.Create(tenantDbName);

                var stuckExec = await errDb.ProjectExecutions
                    .FirstOrDefaultAsync(e => e.ProjectId == projectId && e.Status == "Running");
                if (stuckExec is not null)
                {
                    stuckExec.Status = "Failed";
                    stuckExec.CompletedAt = DateTime.UtcNow;
                    await errDb.SaveChangesAsync();
                }
            }
            catch (Exception dbEx)
            {
                Console.WriteLine($"[Pipeline] Failed to persist error state: {dbEx.Message}");
            }

            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionFailed", ex.Message);
        }
        finally
        {
            cancellation.Remove(projectId);
        }
    });

    return Results.Accepted(value: new { message = "Ejecucion iniciada" });
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId}/executions", async (
    Guid projectId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    // Se materializa antes de proyectar: ExecutionVariables.Parse no es traducible a SQL.
    var executions = await db.ProjectExecutions
        .Where(e => e.ProjectId == projectId)
        .OrderByDescending(e => e.CreatedAt)
        .Select(e => new
        {
            e.Id, e.ProjectId, e.Status, e.WorkspacePath, e.CreatedAt,
            e.CompletedAt, e.UserInput, e.TotalEstimatedCost, e.VariablesJson,
        })
        .ToListAsync();

    return Results.Ok(executions
        .Select(e => new ExecutionResponse(e.Id, e.ProjectId, e.Status,
            e.WorkspacePath, e.CreatedAt, e.CompletedAt, e.UserInput, e.TotalEstimatedCost,
            ExecutionVariables.Parse(e.VariablesJson)))
        .ToList());
}).RequireAuthorization();

app.MapGet("/api/executions/{id}", async (
    Guid id, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var exec = await db.ProjectExecutions
        .Include(e => e.StepExecutions)
            .ThenInclude(s => s.Files)
        .Include(e => e.StepExecutions)
            .ThenInclude(s => s.ProjectModule)
                .ThenInclude(pm => pm.AiModule)
        .FirstOrDefaultAsync(e => e.Id == id);

    if (exec is null) return Results.NotFound();

    var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
        new StepExecutionResponse(s.Id, s.ProjectModuleId,
            s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
            s.Status, s.InputData, s.OutputData, s.ErrorMessage,
            s.CreatedAt, s.CompletedAt, s.EstimatedCost,
            s.Files.Select(f => new ExecutionFileResponse(
                f.Id, f.FileName, f.ContentType, f.FilePath,
                f.Direction, f.FileSize, f.CreatedAt)).ToList()
        )).ToList();

    return Results.Ok(new ExecutionDetailResponse(
        exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
        exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
        ExecutionVariables.Parse(exec.VariablesJson)));
}).RequireAuthorization();

// Feedback (humano) de todas las ejecuciones de un proyecto, para pintarlo en el historial.
app.MapGet("/api/projects/{projectId}/feedback", async (
    Guid projectId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var feedback = await db.ExecutionFeedbacks
        .Where(f => db.ProjectExecutions
            .Where(e => e.ProjectId == projectId)
            .Select(e => e.Id)
            .Contains(f.ExecutionId))
        .OrderByDescending(f => f.CreatedAt)
        .Select(f => new ExecutionFeedbackResponse(
            f.Id, f.ExecutionId, f.StepExecutionId, f.ProjectModuleId,
            f.Rating, f.Comment, f.Source, f.CreatedAt))
        .ToListAsync();

    return Results.Ok(feedback);
}).RequireAuthorization();

// Feedback de una ejecucion concreta.
app.MapGet("/api/executions/{executionId}/feedback", async (
    Guid executionId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var feedback = await db.ExecutionFeedbacks
        .Where(f => f.ExecutionId == executionId)
        .OrderByDescending(f => f.CreatedAt)
        .Select(f => new ExecutionFeedbackResponse(
            f.Id, f.ExecutionId, f.StepExecutionId, f.ProjectModuleId,
            f.Rating, f.Comment, f.Source, f.CreatedAt))
        .ToListAsync();

    return Results.Ok(feedback);
}).RequireAuthorization();

// ── Ciclo de vida del catálogo de modelos ──

// Estado de cada modelo del catálogo: retirada anunciada (tabla local, porque ningún
// proveedor la expone por API) y disponibilidad real consultada al proveedor con la
// key del tenant. La UI lo usa para avisar sin quitar nunca un modelo de la lista.
app.MapGet("/api/models/lifecycle", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IModelCatalogService catalogSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    return Results.Ok(await catalogSvc.GetLifecycleAsync(db, ct));
}).RequireAuthorization();

// Lo mismo mas las tarifas. Alimenta la pantalla de precios, que calcula el coste
// por ejecucion en el cliente para que el usuario pueda ajustar los tokens en vivo.
app.MapGet("/api/models/pricing", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IModelCatalogService catalogSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    return Results.Ok(await catalogSvc.GetPricingAsync(db, ct));
}).RequireAuthorization();

// Lo que admite cada modelo de video (duraciones, resoluciones y formatos, audio...).
// No depende del tenant: son los limites de cada API, y viven en el servidor para
// que el formulario y el provider no puedan discrepar.
app.MapGet("/api/models/video-options", () => Results.Ok(VideoModelOptions.Describe()))
    .RequireAuthorization();

// ── Deteccion de cambios en el catalogo de modelos ──

// Lanza el escaneo desde la pantalla de modelos: pregunta a los proveedores que
// modelos tienen, compara tarifas y ciclo de vida contra la ultima foto guardada y
// apunta las diferencias en el historico. Es POST porque escribe.
app.MapPost("/api/models/scan", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IModelCatalogScanService scanSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    return Results.Ok(await scanSvc.RunScanAsync(db, "manual", ct));
}).RequireAuthorization();

// Historico: ultimas ejecuciones del servicio y ultimos cambios detectados.
app.MapGet("/api/models/scan/history", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IModelCatalogScanService scanSvc, int? runs, int? changes, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    return Results.Ok(await scanSvc.GetHistoryAsync(db, runs ?? 20, changes ?? 200, ct));
}).RequireAuthorization();

// ── Aprendizaje: config del modelo analista, documento vivo e histórico ──

// Modelos disponibles para el analista (texto, filtrados por API keys), con flag multimodal.
app.MapGet("/api/analyst/models", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IPromptBuilderService builderSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var models = await builderSvc.GetAvailableModelsAsync(db, ct);
    return Results.Ok(models
        .Select(m => new AnalystModelOption(m.Provider, m.ModelName, m.DisplayName,
            Server.Services.Ai.VisionCapability.IsVisionCapable(m.Provider, m.ModelName)))
        .ToList());
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId}/learning-config", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var p = await db.Projects.FindAsync(projectId);
    if (p is null) return Results.NotFound();

    var provider = p.AnalystModelProvider;
    var modelName = p.AnalystModelName;
    var isDefault = false;

    // Sin modelo configurado -> mostramos el modelo por defecto (efectivo) para que la
    // UI lo refleje preseleccionado. gpt-4o-mini si hay key de OpenAI, si no otro multimodal.
    if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(modelName))
    {
        var providersWithKeys = await db.ApiKeys
            .Where(k => k.EncryptedKey != null && k.EncryptedKey != "")
            .Select(k => k.ProviderType)
            .Distinct()
            .ToListAsync();
        var def = Server.Services.Ai.AnalystDefaults.Resolve(providersWithKeys);
        if (def is not null)
        {
            provider = def.Value.Provider;
            modelName = def.Value.Model;
            isDefault = true;
        }
    }

    var multimodal = !string.IsNullOrWhiteSpace(provider)
        && !string.IsNullOrWhiteSpace(modelName)
        && Server.Services.Ai.VisionCapability.IsVisionCapable(provider!, modelName!);

    return Results.Ok(new LearningConfigResponse(p.LearningEnabled, provider, modelName, multimodal, isDefault));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId}/learning-config", async (
    Guid projectId, UpdateLearningConfigRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var p = await db.Projects.FindAsync(projectId);
    if (p is null) return Results.NotFound();

    p.LearningEnabled = req.Enabled;
    p.AnalystModelProvider = string.IsNullOrWhiteSpace(req.Provider) ? null : req.Provider;
    p.AnalystModelName = string.IsNullOrWhiteSpace(req.ModelName) ? null : req.ModelName;
    p.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    var multimodal = !string.IsNullOrWhiteSpace(p.AnalystModelProvider)
        && !string.IsNullOrWhiteSpace(p.AnalystModelName)
        && Server.Services.Ai.VisionCapability.IsVisionCapable(p.AnalystModelProvider!, p.AnalystModelName!);
    return Results.Ok(new LearningConfigResponse(p.LearningEnabled, p.AnalystModelProvider, p.AnalystModelName, multimodal, false));
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId}/learning", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var doc = await db.ProjectLearningDocs.FirstOrDefaultAsync(d => d.ProjectId == projectId);
    var entries = await db.LearningEntries
        .Where(e => e.ProjectId == projectId)
        .OrderByDescending(e => e.CreatedAt)
        .Take(100)
        .Select(e => new LearningEntryResponse(
            e.Id, e.ExecutionId, e.AnalystModel, e.UserComment,
            e.AttributionsJson, e.ImageCritique, e.Conclusion,
            e.DocAction, e.DocChange, e.Status, e.Error, e.CreatedAt))
        .ToListAsync();

    return Results.Ok(new LearningDocResponse(
        doc?.Content ?? "", doc?.ActiveLearningsJson, doc?.UpdatedAt, entries));
}).RequireAuthorization();

// Descarga del documento vivo como texto plano (markdown).
app.MapGet("/api/projects/{projectId}/learning/download", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var doc = await db.ProjectLearningDocs.FirstOrDefaultAsync(d => d.ProjectId == projectId);
    var content = doc?.Content ?? "# Aprendizaje del proyecto\n\n(todavía no hay aprendizajes registrados)";
    var bytes = System.Text.Encoding.UTF8.GetBytes(content);
    return Results.File(bytes, "text/markdown; charset=utf-8", $"aprendizaje-{projectId}.md");
}).RequireAuthorization();

// Restablecer el aprendizaje: borra el documento vivo y el histórico de conclusiones del
// proyecto para empezar de 0. NO toca el feedback de ejecuciones (historial) ni la config.
app.MapDelete("/api/projects/{projectId}/learning", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var docs = await db.ProjectLearningDocs.Where(d => d.ProjectId == projectId).ToListAsync();
    if (docs.Count > 0) db.ProjectLearningDocs.RemoveRange(docs);

    var entries = await db.LearningEntries.Where(e => e.ProjectId == projectId).ToListAsync();
    if (entries.Count > 0) db.LearningEntries.RemoveRange(entries);

    await db.SaveChangesAsync();
    return Results.Ok(new { cleared = true });
}).RequireAuthorization();

// Get persisted logs for an execution
app.MapGet("/api/executions/{executionId}/logs", async (
    Guid executionId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var logs = await db.ExecutionLogs
        .Where(l => l.ExecutionId == executionId)
        .OrderBy(l => l.Timestamp)
        .Select(l => new { l.Level, l.Message, l.ProjectModuleId, l.ModuleName, l.Timestamp })
        .ToListAsync();

    return Results.Ok(logs);
}).RequireAuthorization();

// Retry execution from a specific module and every downstream module.
app.MapPost("/api/executions/{executionId}/retry-from-module", async (
    Guid executionId, RetryFromModuleRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation,
    IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var user = await um.GetUserAsync(ctx.User);
    var userClaims = await um.GetClaimsAsync(user!);
    var tenantDbName = userClaims.First(c => c.Type == "db_name").Value;

    Guid projectId;
    try
    {
        projectId = await db.ProjectExecutions.Where(e => e.Id == executionId).Select(e => e.ProjectId).FirstAsync();
    }
    catch
    {
        return Results.NotFound(new { error = "Ejecucion no encontrada" });
    }

    // Reintentar es volver a ejecutar: si el pipeline esta en la papelera, no corre.
    var retryProject = await db.Projects.FindAsync(projectId);
    if (retryProject is null || retryProject.DeletedAt is not null)
        return Results.NotFound(new { error = "El pipeline de esta ejecucion ya no esta disponible." });

    var ct = cancellation.Register(projectId);

    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var bgFactory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var bgDb = bgFactory.Create(tenantDbName);
            var executor = scope.ServiceProvider.GetRequiredService<IPipelineExecutor>();

            var execution = await executor.RetryFromModuleAsync(executionId, req.ProjectModuleId, req.Comment, bgDb, tenantDbName, ct);

            var exec = await bgDb.ProjectExecutions
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.Files)
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.ProjectModule)
                        .ThenInclude(pm => pm.AiModule)
                .FirstAsync(e => e.Id == execution.Id);

            var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
                new StepExecutionResponse(s.Id, s.ProjectModuleId,
                    s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
                    s.Status, s.InputData, s.OutputData, s.ErrorMessage,
                    s.CreatedAt, s.CompletedAt, s.EstimatedCost,
                    s.Files.Select(f => new ExecutionFileResponse(
                        f.Id, f.FileName, f.ContentType, f.FilePath,
                        f.Direction, f.FileSize, f.CreatedAt)).ToList()
                )).ToList();

            var detail = new ExecutionDetailResponse(
                exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
                exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
                ExecutionVariables.Parse(exec.VariablesJson));

            if (exec.Status == "WaitingForReview")
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("OrchestratorWaitingForReview", detail);
            }
            else
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("ExecutionCompleted", detail);
            }
        }
        catch (Exception ex)
        {
            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionFailed", ex.Message);
        }
        finally
        {
            cancellation.Remove(projectId);
        }
    });

    return Results.Accepted(value: new { message = "Reintento iniciado" });
}).RequireAuthorization();

// Resume orchestrator after user review
app.MapPost("/api/executions/{executionId}/orchestrator-review", async (
    Guid executionId, OrchestratorReviewRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation,
    IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var user = await um.GetUserAsync(ctx.User);
    var userClaims = await um.GetClaimsAsync(user!);
    var tenantDbName = userClaims.First(c => c.Type == "db_name").Value;

    Guid projectId;
    try
    {
        projectId = await db.ProjectExecutions.Where(e => e.Id == executionId).Select(e => e.ProjectId).FirstAsync();
    }
    catch
    {
        return Results.NotFound(new { error = "Ejecucion no encontrada" });
    }

    var ct = cancellation.Register(projectId);

    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var bgFactory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var bgDb = bgFactory.Create(tenantDbName);
            var executor = scope.ServiceProvider.GetRequiredService<IPipelineExecutor>();

            var execution = await executor.ResumeFromOrchestratorAsync(
                executionId, req.Approved, req.Comment, bgDb, tenantDbName, ct);

            var exec = await bgDb.ProjectExecutions
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.Files)
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.ProjectModule)
                        .ThenInclude(pm => pm.AiModule)
                .FirstAsync(e => e.Id == execution.Id);

            var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
                new StepExecutionResponse(s.Id, s.ProjectModuleId,
                    s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
                    s.Status, s.InputData, s.OutputData, s.ErrorMessage,
                    s.CreatedAt, s.CompletedAt, s.EstimatedCost,
                    s.Files.Select(f => new ExecutionFileResponse(
                        f.Id, f.FileName, f.ContentType, f.FilePath,
                        f.Direction, f.FileSize, f.CreatedAt)).ToList()
                )).ToList();

            var detail = new ExecutionDetailResponse(
                exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
                exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
                ExecutionVariables.Parse(exec.VariablesJson));

            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionCompleted", detail);
        }
        catch (Exception ex)
        {
            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionFailed", ex.Message);
        }
        finally
        {
            cancellation.Remove(projectId);
        }
    });

    return Results.Accepted(value: new { message = req.Approved ? "Plan aprobado, ejecutando tareas..." : "Plan rechazado, feedback guardado" });
}).RequireAuthorization();

// Confirm or abort a paused Checkpoint step
app.MapPost("/api/executions/{executionId}/checkpoint-review", async (
    Guid executionId, CheckpointReviewRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation,
    IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var user = await um.GetUserAsync(ctx.User);
    var userClaims = await um.GetClaimsAsync(user!);
    var tenantDbName = userClaims.First(c => c.Type == "db_name").Value;

    Guid projectId;
    try
    {
        projectId = await db.ProjectExecutions.Where(e => e.Id == executionId).Select(e => e.ProjectId).FirstAsync();
    }
    catch
    {
        return Results.NotFound(new { error = "Ejecucion no encontrada" });
    }

    var ct = cancellation.Register(projectId);

    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var bgFactory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var bgDb = bgFactory.Create(tenantDbName);
            var executor = scope.ServiceProvider.GetRequiredService<IPipelineExecutor>();

            var execution = await executor.ResumeFromCheckpointAsync(executionId, req.Approved, bgDb, tenantDbName, ct);

            var exec = await bgDb.ProjectExecutions
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.Files)
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.ProjectModule)
                        .ThenInclude(pm => pm.AiModule)
                .FirstAsync(e => e.Id == execution.Id);

            var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
                new StepExecutionResponse(s.Id, s.ProjectModuleId,
                    s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
                    s.Status, s.InputData, s.OutputData, s.ErrorMessage,
                    s.CreatedAt, s.CompletedAt, s.EstimatedCost,
                    s.Files.Select(f => new ExecutionFileResponse(
                        f.Id, f.FileName, f.ContentType, f.FilePath,
                        f.Direction, f.FileSize, f.CreatedAt)).ToList()
                )).ToList();

            var detail = new ExecutionDetailResponse(
                exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
                exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
                ExecutionVariables.Parse(exec.VariablesJson));

            if (exec.Status == "WaitingForCheckpoint")
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("CheckpointWaitingForReview", detail);
            }
            else
            {
                await hub.Clients.Group(projectId.ToString())
                    .SendAsync("ExecutionCompleted", detail);
            }
        }
        catch (Exception ex)
        {
            await hub.Clients.Group(projectId.ToString())
                .SendAsync("ExecutionFailed", ex.Message);
        }
        finally
        {
            cancellation.Remove(projectId);
        }
    });

    return Results.Accepted(value: new { message = req.Approved ? "Checkpoint aprobado, continuando..." : "Checkpoint abortado" });
}).RequireAuthorization();

// ── OrchestratorOutput CRUD ──
app.MapPost("/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs", async (
    Guid projectId, Guid moduleId, OrchestratorOutputRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var pm = await db.ProjectModules.Include(p => p.AiModule)
        .FirstOrDefaultAsync(p => p.Id == moduleId && p.ProjectId == projectId);
    if (pm is null) return Results.NotFound();
    if (pm.AiModule.ModuleType != "Orchestrator")
        return Results.BadRequest(new { error = "El modulo no es de tipo Orchestrator" });

    var existingCount = await db.OrchestratorOutputs.CountAsync(o => o.ProjectModuleId == moduleId);
    var outputKey = $"output_{existingCount + 1}";

    var output = new OrchestratorOutput
    {
        Id = Guid.NewGuid(),
        ProjectModuleId = moduleId,
        OutputKey = outputKey,
        Label = req.Label,
        Prompt = req.Prompt,
        DataType = req.DataType,
        SortOrder = req.SortOrder,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    db.OrchestratorOutputs.Add(output);
    await db.SaveChangesAsync();

    return Results.Created($"/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs/{output.Id}",
        new OrchestratorOutputResponse(output.Id, output.OutputKey, output.Label, output.Prompt,
            output.DataType, output.SortOrder));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs/{outputId}", async (
    Guid projectId, Guid moduleId, Guid outputId, OrchestratorOutputRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var output = await db.OrchestratorOutputs
        .FirstOrDefaultAsync(o => o.Id == outputId && o.ProjectModuleId == moduleId);
    if (output is null) return Results.NotFound();

    output.Label = req.Label;
    output.Prompt = req.Prompt;
    output.DataType = req.DataType;
    output.SortOrder = req.SortOrder;
    output.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    return Results.Ok(new OrchestratorOutputResponse(output.Id, output.OutputKey, output.Label, output.Prompt,
        output.DataType, output.SortOrder));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs/{outputId}", async (
    Guid projectId, Guid moduleId, Guid outputId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var output = await db.OrchestratorOutputs
        .FirstOrDefaultAsync(o => o.Id == outputId && o.ProjectModuleId == moduleId);
    if (output is null) return Results.NotFound();

    db.OrchestratorOutputs.Remove(output);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// Cancel a running pipeline execution
app.MapPost("/api/projects/{projectId}/cancel", async (
    Guid projectId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation, IHubContext<ExecutionHub> hub) =>
{
    // 1. Cancel the live token so any in-flight work (provider HTTP calls, polling, …)
    //    is interrupted immediately.
    var cancelled = cancellation.Cancel(projectId);

    // 2. Close out any execution still marked Running/Waiting in the DB — even when there
    //    is NO live token (a run that got stuck before the cancellation fixes, or one left
    //    over after a server restart cleared the in-memory token). Without this, the
    //    "Cancelar" button would appear to "do nothing" on a phantom "En curso" row.
    var dbCancelled = false;
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is not null)
    {
        var active = await db.ProjectExecutions
            .Where(e => e.ProjectId == projectId
                && (e.Status == "Running" || e.Status.StartsWith("Waiting")))
            .ToListAsync();

        if (active.Count > 0)
        {
            var now = DateTime.UtcNow;
            var execIds = active.Select(e => e.Id).ToList();
            foreach (var exec in active)
            {
                exec.Status = "Cancelled";
                exec.CompletedAt = now;
                exec.PausedAtModuleId = null;
                exec.PausedStepData = null;
            }

            var steps = await db.StepExecutions
                .Where(s => execIds.Contains(s.ExecutionId)
                    && (s.Status == "Running" || s.Status.StartsWith("Waiting")))
                .ToListAsync();
            foreach (var s in steps)
            {
                s.Status = "Cancelled";
                s.CompletedAt = now;
            }

            await db.SaveChangesAsync();
            dbCancelled = true;
            await hub.Clients.Group(projectId.ToString()).SendAsync("ExecutionCancelled");
        }
    }

    return Results.Ok(new { cancelled = cancelled || dbCancelled });
}).RequireAuthorization();

// Download execution file
app.MapGet("/api/executions/{executionId}/files/{fileId}", async (
    Guid executionId, Guid fileId, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IWebHostEnvironment env, ILogger<Program> logger) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var exec = await db.ProjectExecutions
        .FirstOrDefaultAsync(e => e.Id == executionId);
    if (exec is null) return Results.NotFound();

    var file = await db.ExecutionFiles
        .FirstOrDefaultAsync(f => f.Id == fileId &&
            f.StepExecution.ExecutionId == executionId);
    if (file is null) return Results.NotFound();

    var mediaRoot = Path.Combine(env.ContentRootPath, "GeneratedMedia");
    var fullPath = ResolveFilePath(mediaRoot, exec.WorkspacePath, file.FilePath, logger);
    if (fullPath is null) return Results.NotFound("Archivo no encontrado en disco");

    var bytes = await File.ReadAllBytesAsync(fullPath);
    return Results.File(bytes, file.ContentType, file.FileName);
}).RequireAuthorization();

// Public file endpoint for external services (e.g., Buffer, Shopify) that cannot
// authenticate. Supports GET and HEAD: Shopify (and other URL validators) issue a
// HEAD request to check the featured-image URL before downloading it, so a GET-only
// route makes them reject the image with "Invalid URL provided".
app.MapMethods("/api/public/files/{tenant}/{executionId}/{fileId}/{fileName}", new[] { "GET", "HEAD" }, async (
    string tenant, Guid executionId, Guid fileId, string fileName,
    ITenantDbContextFactory factory, IWebHostEnvironment env, ILogger<Program> logger, HttpContext httpContext) =>
{
    UserDbContext db;
    try { db = factory.Create(tenant); }
    catch { return Results.NotFound(); }

    await using (db)
    {
        var exec = await db.ProjectExecutions
            .FirstOrDefaultAsync(e => e.Id == executionId);
        if (exec is null) return Results.NotFound();

        var file = await db.ExecutionFiles
            .FirstOrDefaultAsync(f => f.Id == fileId &&
                f.StepExecution.ExecutionId == executionId);
        if (file is null) return Results.NotFound();

        var mediaRoot = Path.Combine(env.ContentRootPath, "GeneratedMedia");
        var fullPath = ResolveFilePath(mediaRoot, exec.WorkspacePath, file.FilePath, logger);
        if (fullPath is null) return Results.NotFound();

        // Streaming + Range: Buffer/TikTok rechazan los videos si no pueden pedirlos por trozos.
        return PublicFileResult.Create(httpContext, fullPath, file.ContentType);
    }
});

// ==================== Directorio de archivos (URLs publicas) ====================

// El modulo Directorio no manda ficheros por el pipeline: manda su indice con
// una URL por fichero. Para que esa URL sirva de algo, el directorio tiene que
// ser descargable sin autenticacion por el modulo o el servicio al que se lo
// estamos facilitando; de ahi que estos dos endpoints sean publicos.
//
// El indice es la unica puerta de entrada: solo se sirven las rutas que el
// propio indice declara como alojadas aqui.

app.MapMethods($"{FileDirectoryIndex.PublicRoute}/{{tenant}}/{{moduleId:guid}}", new[] { "GET", "HEAD" }, async (
    string tenant, Guid moduleId,
    ITenantDbContextFactory factory, IConfiguration configuration) =>
{
    UserDbContext db;
    try { db = factory.Create(tenant); }
    catch { return Results.NotFound(); }

    await using (db)
    {
        var directory = await FileDirectoryPublisher.LoadAsync(db, moduleId);
        if (directory is null) return Results.NotFound();

        // Misma base que usa el executor al resolver el indice, para que la URL
        // que sale por el pipeline y la que sirve este endpoint sean la misma.
        var publicBaseUrl = PublicMediaUrl.BaseUrl(configuration);
        var index = FileDirectoryPublisher.Resolve(directory, tenant, publicBaseUrl);

        // Un directorio con el indice mal no esta publicado: no se responde con
        // el detalle del error porque este endpoint es anonimo (el usuario ve la
        // validacion en el inspector y en el error de la ejecucion).
        if (!index.IsValid) return Results.NotFound();

        return Results.Ok(new
        {
            directory = directory.Node.StepName ?? directory.Node.AiModule?.Name,
            baseUrl = index.BaseUrl,
            folders = index.Folders,
            fileCount = index.Entries.Count,
            files = index.Entries.Select(e => new
            {
                path = e.Path,
                folder = e.Folder,
                name = e.Name,
                description = e.Description,
                url = e.Url,
                source = e.Source,
            }),
        });
    }
});

app.MapMethods($"{FileDirectoryIndex.PublicRoute}/{{tenant}}/{{moduleId:guid}}/{{**filePath}}", new[] { "GET", "HEAD" }, async (
    string tenant, Guid moduleId, string filePath,
    ITenantDbContextFactory factory, IConfiguration configuration,
    IWebHostEnvironment env, HttpContext httpContext) =>
{
    UserDbContext db;
    try { db = factory.Create(tenant); }
    catch { return Results.NotFound(); }

    await using (db)
    {
        var directory = await FileDirectoryPublisher.LoadAsync(db, moduleId);
        if (directory is null) return Results.NotFound();

        var publicBaseUrl = PublicMediaUrl.BaseUrl(configuration);
        var index = FileDirectoryPublisher.Resolve(directory, tenant, publicBaseUrl);
        if (!index.IsValid) return Results.NotFound();

        var file = FileDirectoryPublisher.FindHostedFile(directory, index, filePath);
        if (file is null) return Results.NotFound();

        var mediaRoot = Path.Combine(env.ContentRootPath, "GeneratedMedia");
        var fullPath = FileDirectoryPublisher.ResolveDiskPath(mediaRoot, file);
        if (fullPath is null) return Results.NotFound();

        return PublicFileResult.Create(httpContext, fullPath, file.ContentType);
    }
});

// ==================== Buffer Image Pool (Permanent URLs) ====================

// Public endpoint for Buffer to access images via permanent URLs
// Supports both GET and HEAD methods (HEAD is required by Buffer's URL validator)
app.MapMethods("/api/public/buffer-image/{slot:int}", new[] { "GET", "HEAD" }, (
    int slot, Server.Services.Instagram.BufferImagePoolService poolService, HttpContext httpContext) =>
{
    var (data, contentType, fileName) = poolService.GetSlotImage(slot);
    
    if (data is null)
        return Results.NotFound();
    
    // Return image inline (display in browser) instead of forcing download
    // This is required by Buffer - they need a static image URL, not a download
    httpContext.Response.Headers.ContentDisposition = "inline";
    return Results.File(data, contentType ?? "image/jpeg");
});

// Diagnostic endpoint to view pool status (authenticated)
app.MapGet("/api/buffer-pool/status", async (
    HttpContext ctx, UserManager<ApplicationUser> um,
    Server.Services.Instagram.BufferImagePoolService poolService) =>
{
    var user = await um.GetUserAsync(ctx.User);
    if (user is null) return Results.Unauthorized();
    
    var slots = poolService.GetAllSlots();
    return Results.Ok(new
    {
        totalSlots = 10,
        occupiedSlots = slots.Count,
        slots = slots.Select(s => new
        {
            s.Slot,
            s.FileName,
            s.OriginalFileName,
            s.ContentType,
            s.FileSize,
            s.CreatedAt,
            url = $"{PublicMediaUrl.BaseUrl(builder.Configuration)}/api/public/buffer-image/{s.Slot}"
        })
    });
}).RequireAuthorization();

// ==================== Schedule Endpoints ====================

app.MapGet("/api/projects/{projectId:guid}/schedule", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var schedule = await db.ProjectSchedules
        .FirstOrDefaultAsync(s => s.ProjectId == projectId);

    if (schedule is null) return Results.Ok((ScheduleResponse?)null);

    return Results.Ok(new ScheduleResponse(
        schedule.Id, schedule.ProjectId, schedule.IsEnabled,
        schedule.CronExpression, schedule.TimeZone, schedule.UserInput, schedule.UseHistory, schedule.UsePromptQueue,
        schedule.LastRunAt, schedule.NextRunAt,
        schedule.CreatedAt, schedule.UpdatedAt,
        ExecutionVariables.Parse(schedule.VariablesJson), schedule.AutoPlanTopics,
        schedule.LastSkippedAt, schedule.LastSkipReason));
}).RequireAuthorization();

// Proyecta las proximas ejecuciones programadas encadenando el cron sobre si mismo.
// Cuando la programacion consume la cola, empareja cada fecha con el prompt pendiente
// que le tocaria, en el mismo orden en que los consume el scheduler.
app.MapGet("/api/projects/{projectId:guid}/schedule/upcoming", async (
    Guid projectId, int? count,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var take = Math.Clamp(count ?? 10, 1, 50);
    var schedule = await db.ProjectSchedules.FirstOrDefaultAsync(s => s.ProjectId == projectId);

    if (schedule is null)
        return Results.Ok(new UpcomingRunsResponse(false, false, false, null, null, []));

    // Mismo orden con el que el scheduler saca los prompts de la cola.
    var pending = schedule.UsePromptQueue
        ? await db.PlannedPrompts
            .Where(p => p.ProjectId == projectId && p.Status == PlannedPromptStatus.Pending)
            .OrderBy(p => p.OrderIndex)
            .ThenBy(p => p.CreatedAt)
            .Take(take)
            .ToListAsync()
        : [];

    var runs = new List<UpcomingRunResponse>();
    var cursor = DateTime.UtcNow;
    for (var i = 0; i < take; i++)
    {
        var next = Server.Services.Scheduler.SchedulerBackgroundService.ComputeNextRun(
            schedule.CronExpression, schedule.TimeZone, cursor);
        if (next is null) break;          // cron o zona horaria invalidos
        cursor = next.Value;

        var prompt = i < pending.Count ? pending[i] : null;
        runs.Add(new UpcomingRunResponse(i + 1, next.Value, prompt?.Id, prompt?.Content,
            prompt is null ? null : ExecutionVariables.Parse(prompt.VariablesJson)));
    }

    return Results.Ok(new UpcomingRunsResponse(
        true, schedule.IsEnabled, schedule.UsePromptQueue,
        schedule.CronExpression, schedule.TimeZone, runs));
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/schedule", async (
    Guid projectId, CreateScheduleRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    // Only one schedule per project
    var existing = await db.ProjectSchedules.FirstOrDefaultAsync(s => s.ProjectId == projectId);
    if (existing is not null)
        return Results.BadRequest(new { error = "Este proyecto ya tiene una programacion. Usa PUT para actualizarla." });

    var now = DateTime.UtcNow;
    var nextRun = Server.Services.Scheduler.SchedulerBackgroundService.ComputeNextRun(
        req.CronExpression, req.TimeZone, now);

    var schedule = new ProjectSchedule
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        IsEnabled = true,
        CronExpression = req.CronExpression,
        TimeZone = req.TimeZone,
        UserInput = req.UserInput,
        VariablesJson = ExecutionVariables.Serialize(req.Variables),
        UseHistory = req.UseHistory,
        UsePromptQueue = req.UsePromptQueue,
        AutoPlanTopics = req.AutoPlanTopics,
        NextRunAt = nextRun,
        CreatedAt = now,
        UpdatedAt = now
    };

    db.ProjectSchedules.Add(schedule);
    await db.SaveChangesAsync();

    return Results.Ok(new ScheduleResponse(
        schedule.Id, schedule.ProjectId, schedule.IsEnabled,
        schedule.CronExpression, schedule.TimeZone, schedule.UserInput, schedule.UseHistory, schedule.UsePromptQueue,
        schedule.LastRunAt, schedule.NextRunAt,
        schedule.CreatedAt, schedule.UpdatedAt,
        ExecutionVariables.Parse(schedule.VariablesJson), schedule.AutoPlanTopics,
        schedule.LastSkippedAt, schedule.LastSkipReason));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId:guid}/schedule", async (
    Guid projectId, UpdateScheduleRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var schedule = await db.ProjectSchedules.FirstOrDefaultAsync(s => s.ProjectId == projectId);
    if (schedule is null) return Results.NotFound();

    var now = DateTime.UtcNow;

    schedule.CronExpression = req.CronExpression;
    schedule.TimeZone = req.TimeZone;
    schedule.UserInput = req.UserInput;
    schedule.VariablesJson = ExecutionVariables.Serialize(req.Variables);
    schedule.IsEnabled = req.IsEnabled;
    schedule.UseHistory = req.UseHistory;
    schedule.UsePromptQueue = req.UsePromptQueue;
    schedule.AutoPlanTopics = req.AutoPlanTopics;
    schedule.NextRunAt = req.IsEnabled
        ? Server.Services.Scheduler.SchedulerBackgroundService.ComputeNextRun(req.CronExpression, req.TimeZone, now)
        : null;
    schedule.UpdatedAt = now;

    await db.SaveChangesAsync();

    return Results.Ok(new ScheduleResponse(
        schedule.Id, schedule.ProjectId, schedule.IsEnabled,
        schedule.CronExpression, schedule.TimeZone, schedule.UserInput, schedule.UseHistory, schedule.UsePromptQueue,
        schedule.LastRunAt, schedule.NextRunAt,
        schedule.CreatedAt, schedule.UpdatedAt,
        ExecutionVariables.Parse(schedule.VariablesJson), schedule.AutoPlanTopics,
        schedule.LastSkippedAt, schedule.LastSkipReason));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId:guid}/schedule", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var schedule = await db.ProjectSchedules.FirstOrDefaultAsync(s => s.ProjectId == projectId);
    if (schedule is null) return Results.NotFound();

    db.ProjectSchedules.Remove(schedule);
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Programacion eliminada" });
}).RequireAuthorization();

// ==================== Theme Engine Endpoints ====================

static async Task<ThemeEngineResponse?> LoadThemeEngineAsync(UserDbContext db, Guid projectId)
{
    var engine = await db.ThemeEngines.AsNoTracking().FirstOrDefaultAsync(e => e.ProjectId == projectId);
    if (engine is null) return null;

    var name = await db.Projects.Where(p => p.Id == engine.EngineProjectId).Select(p => p.Name).FirstOrDefaultAsync();
    return new ThemeEngineResponse(
        engine.EngineProjectId, name ?? "", engine.Count, engine.Brief, engine.AutoRefill,
        ThemeEngineService.IsRunning(projectId),
        await ThemeEngineService.ValidateAsync(db, engine.EngineProjectId),
        engine.LastRunAt, engine.LastAddedCount, engine.LastError,
        engine.LastDiscarded?.Split('\n').ToList() ?? [], engine.NextAttemptAt);
}

app.MapGet("/api/projects/{projectId:guid}/theme-engine", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();
    return Results.Ok(await LoadThemeEngineAsync(db, projectId));
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId:guid}/theme-engine/preview", async (
    Guid projectId, int? count, string? brief,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var request = await ThemeEngineService.BuildRequestAsync(
        db, project, Math.Clamp(count ?? 10, 1, ThemeEngineService.MaxCount), brief);
    return Results.Ok(new ThemeEnginePreviewResponse(request.Input, request.Contract));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId:guid}/theme-engine", async (
    Guid projectId, SaveThemeEngineRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (await db.Projects.FindAsync(projectId) is null) return Results.NotFound();
    if (req.Count < 1 || req.Count > ThemeEngineService.MaxCount)
        return Results.BadRequest(new { error = $"El numero de tematicas debe estar entre 1 y {ThemeEngineService.MaxCount}" });
    if (req.EngineProjectId == projectId)
        return Results.BadRequest(new { error = "Un pipeline no puede ser su propio motor." });
    if (await ThemeEngineService.ValidateAsync(db, req.EngineProjectId) is { } problem)
        return Results.BadRequest(new { error = problem });
    // El motor no puede llevar dentro, como sub-proyecto, al pipeline al que alimenta.
    if (await WouldCreateSubProjectCycleAsync(db, projectId, req.EngineProjectId))
        return Results.BadRequest(new { error = "Ese pipeline contiene a este como sub-proyecto: no puede ser su motor." });

    var engine = await db.ThemeEngines.FirstOrDefaultAsync(e => e.ProjectId == projectId);
    if (engine is null)
    {
        engine = new ThemeEngine { ProjectId = projectId };
        db.ThemeEngines.Add(engine);
    }
    else if (engine.EngineProjectId != req.EngineProjectId)
    {
        // El resultado guardado era de otro motor.
        engine.LastRunAt = null;
        engine.LastAddedCount = 0;
        engine.LastError = engine.LastDiscarded = null;
    }

    engine.EngineProjectId = req.EngineProjectId;
    engine.Count = req.Count;
    engine.Brief = string.IsNullOrWhiteSpace(req.Brief) ? null : req.Brief.Trim();
    engine.AutoRefill = req.AutoRefill;
    // Si hay una peticion en marcha se conserva su reserva; si no, se puede pedir ya.
    if (!ThemeEngineService.IsRunning(projectId)) engine.NextAttemptAt = null;
    engine.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    return Results.Ok(await LoadThemeEngineAsync(db, projectId));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId:guid}/theme-engine", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var engine = await db.ThemeEngines.FirstOrDefaultAsync(e => e.ProjectId == projectId);
    if (engine is null) return Results.NotFound();

    db.ThemeEngines.Remove(engine);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// Pide tematicas ahora, haya o no pendientes. El motor puede tardar minutos: corre en segundo
// plano y la pantalla consulta el GET hasta que IsRunning vuelve a false.
app.MapPost("/api/projects/{projectId:guid}/theme-engine/run", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IHostApplicationLifetime lifetime) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (!await db.ThemeEngines.AnyAsync(e => e.ProjectId == projectId)) return Results.NotFound();
    if (ThemeEngineService.IsRunning(projectId))
        return Results.Conflict(new { error = "El motor ya esta buscando tematicas." });

    var user = await um.GetUserAsync(ctx.User);
    var tenantDbName = (await um.GetClaimsAsync(user!)).First(c => c.Type == "db_name").Value;

    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ThemeEngineService>()
                .RequestAsync(projectId, tenantDbName, onlyIfEmpty: false, lifetime.ApplicationStopping);
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Theme engine request failed for project {ProjectId}", projectId);
        }
    });

    return Results.Accepted();
}).RequireAuthorization();

// ==================== Planned Prompts Endpoints ====================

static PlannedPromptResponse ToPlannedPromptResponse(PlannedPrompt p) =>
    new(p.Id, p.ProjectId, p.OrderIndex, p.Content, p.Status,
        p.CreatedAt, p.UpdatedAt, p.UsedAt, p.ExecutionId,
        ExecutionVariables.Parse(p.VariablesJson), p.Topic);

app.MapGet("/api/planner/models", (IPromptPlannerService planner) =>
{
    var models = planner.GetAvailableModels()
        .Select(m => new { provider = m.Provider, modelName = m.ModelName, displayName = m.DisplayName })
        .ToList();
    return Results.Ok(models);
}).RequireAuthorization();

// ── Prompt Builder (asistente para construir prompts de un modulo) ──

app.MapGet("/api/prompt-builder/models", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IPromptBuilderService builderSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var models = await builderSvc.GetAvailableModelsAsync(db, ct);
    return Results.Ok(models
        .Select(m => new { provider = m.Provider, modelName = m.ModelName, displayName = m.DisplayName })
        .ToList());
}).RequireAuthorization();

app.MapPost("/api/prompt-builder/questions", async (
    PromptBuilderQuestionsRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
    ITenantDbContextFactory factory, IPromptBuilderService builderSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var result = await builderSvc.GenerateQuestionsAsync(
        db, req.ModelName, req.TargetKind, req.Description, ct);
    if (!result.Success)
        return Results.BadRequest(new { error = result.Error });

    return Results.Ok(new { questions = result.Questions });
}).RequireAuthorization();

app.MapPost("/api/prompt-builder/compose", async (
    PromptBuilderComposeRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
    ITenantDbContextFactory factory, IPromptBuilderService builderSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var answers = (req.Answers ?? new())
        .Select(a => new PromptBuilderQa(a.Question ?? "", a.Answer ?? ""))
        .ToList();

    var result = await builderSvc.ComposeAsync(
        db, req.ModelName, req.TargetKind, req.Description, answers, ct);
    if (!result.Success)
        return Results.BadRequest(new { error = result.Error });

    return Results.Ok(new { prompt = result.Prompt });
}).RequireAuthorization();

app.MapPost("/api/prompt-builder/add", async (
    PromptBuilderAddRequest req, HttpContext ctx, UserManager<ApplicationUser> um,
    ITenantDbContextFactory factory, IPromptBuilderService builderSvc, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var result = await builderSvc.AddAsync(
        db, req.ModelName, req.TargetKind, req.CurrentPrompt ?? "", req.Addition, ct);
    if (!result.Success)
        return Results.BadRequest(new { error = result.Error });

    return Results.Ok(new { prompt = result.Prompt, warnings = result.Warnings });
}).RequireAuthorization();

app.MapGet("/api/projects/{projectId:guid}/planned-prompts", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var items = await db.PlannedPrompts
        .Where(p => p.ProjectId == projectId)
        .OrderBy(p => p.OrderIndex)
        .ThenBy(p => p.CreatedAt)
        .ToListAsync();

    return Results.Ok(items.Select(ToPlannedPromptResponse).ToList());
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/planned-prompts/generate", async (
    Guid projectId, GeneratePlannedPromptsRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IPromptPlannerService planner, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var result = await planner.GenerateAsync(
        db, projectId, req.ModelName, req.Count, req.Instructions, req.ReplaceExisting, ct);
    if (!result.Success)
        return Results.BadRequest(new { error = result.Error });

    if (req.ReplaceExisting)
    {
        var pending = await db.PlannedPrompts
            .Where(p => p.ProjectId == projectId && p.Status == PlannedPromptStatus.Pending)
            .ToListAsync(ct);
        db.PlannedPrompts.RemoveRange(pending);
    }

    var created = await PlannedPromptQueue.AppendAsync(db, projectId, result.Prompts, ct);

    return Results.Ok(created.Select(ToPlannedPromptResponse).ToList());
}).RequireAuthorization();

// Asistente de una sola ejecucion: redacta (o pule) el prompt y las variables que el
// usuario esta escribiendo a mano en la cola. No persiste nada; el usuario revisa la
// propuesta y la anade con el POST de abajo si le convence.
app.MapPost("/api/projects/{projectId:guid}/planned-prompts/draft", async (
    Guid projectId, DraftPlannedPromptRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    IPromptPlannerService planner, CancellationToken ct) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(new object?[] { projectId }, ct);
    if (project is null) return Results.NotFound();

    var result = await planner.DraftAsync(
        db, projectId, req.ModelName, req.Idea ?? "", req.Content, req.Variables, ct);

    if (!result.Success || result.Prompts.Count == 0)
        return Results.BadRequest(new { error = result.Error ?? "El modelo no devolvio ninguna propuesta" });

    var draft = result.Prompts[0];
    return Results.Ok(new PlannedPromptDraftResponse(draft.Content, draft.Variables));
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/planned-prompts", async (
    Guid projectId, CreatePlannedPromptRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (string.IsNullOrWhiteSpace(req.Content))
        return Results.BadRequest(new { error = "Content vacio" });

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    var maxOrder = await db.PlannedPrompts
        .Where(p => p.ProjectId == projectId)
        .Select(p => (int?)p.OrderIndex)
        .MaxAsync() ?? -1;

    var now = DateTime.UtcNow;
    var entity = new PlannedPrompt
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        OrderIndex = maxOrder + 1,
        Content = req.Content.Trim(),
        Topic = PlannerSchema.NormalizeTopic(req.Topic),
        VariablesJson = ExecutionVariables.Serialize(req.Variables),
        Status = PlannedPromptStatus.Pending,
        CreatedAt = now,
        UpdatedAt = now,
    };

    db.PlannedPrompts.Add(entity);
    await db.SaveChangesAsync();

    return Results.Ok(ToPlannedPromptResponse(entity));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId:guid}/planned-prompts/{promptId:guid}", async (
    Guid projectId, Guid promptId, UpdatePlannedPromptRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var prompt = await db.PlannedPrompts
        .FirstOrDefaultAsync(p => p.Id == promptId && p.ProjectId == projectId);
    if (prompt is null) return Results.NotFound();

    if (prompt.Status != PlannedPromptStatus.Pending)
        return Results.BadRequest(new { error = "Solo se pueden editar prompts pendientes" });

    if (string.IsNullOrWhiteSpace(req.Content))
        return Results.BadRequest(new { error = "Content vacio" });

    prompt.Content = req.Content.Trim();
    prompt.VariablesJson = ExecutionVariables.Serialize(req.Variables);
    // Sin Topic en la peticion el tema se conserva; vacio lo quita.
    if (req.Topic is not null) prompt.Topic = PlannerSchema.NormalizeTopic(req.Topic);
    prompt.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(ToPlannedPromptResponse(prompt));
}).RequireAuthorization();

app.MapDelete("/api/projects/{projectId:guid}/planned-prompts/{promptId:guid}", async (
    Guid projectId, Guid promptId,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var prompt = await db.PlannedPrompts
        .FirstOrDefaultAsync(p => p.Id == promptId && p.ProjectId == projectId);
    if (prompt is null) return Results.NotFound();

    db.PlannedPrompts.Remove(prompt);
    await db.SaveChangesAsync();

    return Results.Ok(new { message = "Prompt eliminado" });
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/planned-prompts/reorder", async (
    Guid projectId, ReorderPlannedPromptsRequest req,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var prompts = await db.PlannedPrompts
        .Where(p => p.ProjectId == projectId)
        .ToListAsync();

    var now = DateTime.UtcNow;
    var dict = prompts.ToDictionary(p => p.Id);

    for (var i = 0; i < req.OrderedIds.Count; i++)
    {
        if (dict.TryGetValue(req.OrderedIds[i], out var p))
        {
            p.OrderIndex = i;
            p.UpdatedAt = now;
        }
    }

    await db.SaveChangesAsync();

    var updated = prompts
        .OrderBy(p => p.OrderIndex)
        .ThenBy(p => p.CreatedAt)
        .Select(ToPlannedPromptResponse)
        .ToList();

    return Results.Ok(updated);
}).RequireAuthorization();

app.MapPost("/api/projects/{projectId:guid}/planned-prompts/{promptId:guid}/execute", async (
    Guid projectId, Guid promptId,
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    ExecutionCancellationService cancellation, IHubContext<ExecutionHub> hub) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var prompt = await db.PlannedPrompts
        .FirstOrDefaultAsync(p => p.Id == promptId && p.ProjectId == projectId);
    if (prompt is null) return Results.NotFound();

    if (prompt.Status != PlannedPromptStatus.Pending)
        return Results.BadRequest(new { error = "Solo se pueden ejecutar prompts pendientes" });

    var user = await um.GetUserAsync(ctx.User);
    var claims = await um.GetClaimsAsync(user!);
    var tenantDbName = claims.First(c => c.Type == "db_name").Value;

    var content = prompt.Content;
    var promptVariables = ExecutionVariables.Parse(prompt.VariablesJson);
    var token = cancellation.Register(projectId);
    var now = DateTime.UtcNow;

    prompt.Status = PlannedPromptStatus.Used;
    prompt.UsedAt = now;
    prompt.UpdatedAt = now;
    await db.SaveChangesAsync();

    var snapshot = ToPlannedPromptResponse(prompt);

    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            var bgFactory = scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
            await using var bgDb = bgFactory.Create(tenantDbName);
            var executor = scope.ServiceProvider.GetRequiredService<IPipelineExecutor>();

            var execution = await executor.ExecuteAsync(
                projectId, content, bgDb, tenantDbName, token, useHistory: true, variableValues: promptVariables);

            var trackedPrompt = await bgDb.PlannedPrompts.FirstOrDefaultAsync(p => p.Id == promptId);
            if (trackedPrompt is not null)
            {
                trackedPrompt.ExecutionId = execution.Id;
                trackedPrompt.UpdatedAt = DateTime.UtcNow;
                await bgDb.SaveChangesAsync();
            }

            var exec = await bgDb.ProjectExecutions
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.Files)
                .Include(e => e.StepExecutions)
                    .ThenInclude(s => s.ProjectModule)
                        .ThenInclude(pm => pm.AiModule)
                .FirstAsync(e => e.Id == execution.Id);

            var steps = exec.StepExecutions.OrderBy(s => s.CreatedAt).Select(s =>
                new StepExecutionResponse(s.Id, s.ProjectModuleId,
                    s.ProjectModule.AiModule.Name, s.ProjectModule.AiModule.ModuleType,
                    s.Status, s.InputData, s.OutputData, s.ErrorMessage,
                    s.CreatedAt, s.CompletedAt, s.EstimatedCost,
                    s.Files.Select(f => new ExecutionFileResponse(
                        f.Id, f.FileName, f.ContentType, f.FilePath,
                        f.Direction, f.FileSize, f.CreatedAt)).ToList()
                )).ToList();

            var detail = new ExecutionDetailResponse(
                exec.Id, exec.ProjectId, exec.Status, exec.WorkspacePath,
                exec.CreatedAt, exec.CompletedAt, exec.UserInput, exec.TotalEstimatedCost, steps,
                ExecutionVariables.Parse(exec.VariablesJson));

            if (exec.Status == "WaitingForReview")
                await hub.Clients.Group(projectId.ToString()).SendAsync("OrchestratorWaitingForReview", detail);
            else if (exec.Status == "WaitingForCheckpoint")
                await hub.Clients.Group(projectId.ToString()).SendAsync("CheckpointWaitingForReview", detail);
            else
                await hub.Clients.Group(projectId.ToString()).SendAsync("ExecutionCompleted", detail);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Pipeline] Planned-prompt execution failed for project {projectId}: {ex}");

            try
            {
                using var errScope = app.Services.CreateScope();
                var errFactory = errScope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();
                await using var errDb = errFactory.Create(tenantDbName);

                var stuckExec = await errDb.ProjectExecutions
                    .FirstOrDefaultAsync(e => e.ProjectId == projectId && e.Status == "Running");
                if (stuckExec is not null)
                {
                    stuckExec.Status = "Failed";
                    stuckExec.CompletedAt = DateTime.UtcNow;
                    await errDb.SaveChangesAsync();
                }
            }
            catch (Exception dbEx)
            {
                Console.WriteLine($"[Pipeline] Failed to persist error state: {dbEx.Message}");
            }

            await hub.Clients.Group(projectId.ToString()).SendAsync("ExecutionFailed", ex.Message);
        }
        finally
        {
            cancellation.Remove(projectId);
        }
    });

    return Results.Accepted(value: snapshot);
}).RequireAuthorization();


// ==================== Buffer Channels Endpoint ====================

app.MapGet("/api/buffer/channels", async (
    string apiKey, HttpContext ctx,
    UserManager<ApplicationUser> um,
    Server.Services.Instagram.BufferService bufferService) =>
{
    var user = await um.GetUserAsync(ctx.User);
    if (user is null) return Results.Unauthorized();

    if (string.IsNullOrWhiteSpace(apiKey))
        return Results.BadRequest(new { error = "apiKey requerida" });

    try
    {
        var channels = await bufferService.GetChannelsAsync(apiKey);
        return Results.Ok(channels);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// ==================== Social Connections (Redes sociales) ====================

var socialPlatforms = new[] { "instagram", "tiktok", "pinterest", "threads" };

// Registra o elimina el webhook de Telegram para un bot token segun haya o no URL publica.
async Task EnsureTelegramWebhookAsync(Server.Services.Telegram.TelegramService telegram, string botToken) =>
    await telegram.EnsureWebhookAsync(botToken,
        builder.Configuration["Telegram:WebhookBaseUrl"] ?? builder.Configuration["BaseUrl"]);

app.MapGet("/api/social-connections", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conns = await db.SocialConnections.OrderByDescending(c => c.CreatedAt).ToListAsync();
    var refs = await db.Projects
        .Where(p => p.DeletedAt == null)
        .Select(p => new { p.InstagramConnectionId, p.TikTokConnectionId, p.PinterestConnectionId, p.ThreadsConnectionId })
        .ToListAsync();

    var result = conns.Select(c => new SocialConnectionResponse(
        c.Id, c.Name, c.Platform, c.ChannelId, c.ChannelName, c.CreatedAt, c.UpdatedAt,
        refs.Count(r => r.InstagramConnectionId == c.Id || r.TikTokConnectionId == c.Id || r.PinterestConnectionId == c.Id || r.ThreadsConnectionId == c.Id)));
    return Results.Ok(result);
}).RequireAuthorization();

app.MapPost("/api/social-connections", async (
    CreateSocialConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var platform = (req.Platform ?? "").Trim().ToLowerInvariant();
    if (!socialPlatforms.Contains(platform))
        return Results.BadRequest(new { error = "Plataforma invalida. Usa instagram, tiktok, pinterest o threads." });
    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.ApiKey) || string.IsNullOrWhiteSpace(req.ChannelId))
        return Results.BadRequest(new { error = "Nombre, API Key y canal son obligatorios." });

    var conn = new SocialConnection
    {
        Id = Guid.NewGuid(),
        Name = req.Name.Trim(),
        Platform = platform,
        ApiKey = req.ApiKey.Trim(),
        ChannelId = req.ChannelId.Trim(),
        ChannelName = req.ChannelName,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.SocialConnections.Add(conn);
    await db.SaveChangesAsync();

    return Results.Created($"/api/social-connections/{conn.Id}", new SocialConnectionResponse(
        conn.Id, conn.Name, conn.Platform, conn.ChannelId, conn.ChannelName, conn.CreatedAt, conn.UpdatedAt, 0));
}).RequireAuthorization();

app.MapPut("/api/social-connections/{id:guid}", async (
    Guid id, UpdateSocialConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.SocialConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    var platform = (req.Platform ?? "").Trim().ToLowerInvariant();
    if (!socialPlatforms.Contains(platform))
        return Results.BadRequest(new { error = "Plataforma invalida. Usa instagram, tiktok, pinterest o threads." });
    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.ChannelId))
        return Results.BadRequest(new { error = "Nombre y canal son obligatorios." });

    conn.Name = req.Name.Trim();
    conn.Platform = platform;
    conn.ChannelId = req.ChannelId.Trim();
    conn.ChannelName = req.ChannelName;
    if (!string.IsNullOrWhiteSpace(req.ApiKey))
    {
        conn.ApiKey = req.ApiKey.Trim();
        await Server.Services.ProviderAccounts.ProviderAccountService.ForgetAsync(db, id);
    }
    conn.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Conexion actualizada" });
}).RequireAuthorization();

app.MapDelete("/api/social-connections/{id:guid}", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.SocialConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    db.SocialConnections.Remove(conn);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Messaging Connections (Mensajeria) ====================

app.MapGet("/api/messaging-connections", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conns = await db.MessagingConnections.OrderByDescending(c => c.CreatedAt).ToListAsync();
    var refs = await db.Projects.Where(p => p.DeletedAt == null).Select(p => p.TelegramConnectionId).ToListAsync();
    // Los agentes tambien usan estos bots (uno por agente): cuentan como uso.
    refs.AddRange(await db.Agents.Select(a => a.MessagingConnectionId).ToListAsync());

    var result = conns.Select(c => new MessagingConnectionResponse(
        c.Id, c.Name, c.Provider, c.ChatId, c.CreatedAt, c.UpdatedAt,
        refs.Count(r => r == c.Id)));
    return Results.Ok(result);
}).RequireAuthorization();

app.MapPost("/api/messaging-connections", async (
    CreateMessagingConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.Telegram.TelegramService telegram) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var provider = (req.Provider ?? "telegram").Trim().ToLowerInvariant();
    if (provider != "telegram")
        return Results.BadRequest(new { error = "Proveedor de mensajeria no soportado." });
    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.BotToken) || string.IsNullOrWhiteSpace(req.ChatId))
        return Results.BadRequest(new { error = "Nombre, bot token y chat id son obligatorios." });

    var conn = new MessagingConnection
    {
        Id = Guid.NewGuid(),
        Name = req.Name.Trim(),
        Provider = provider,
        BotToken = req.BotToken.Trim(),
        ChatId = req.ChatId.Trim(),
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.MessagingConnections.Add(conn);

    // Ensure the Telegram Interaction sentinel module exists
    if (!await db.AiModules.AnyAsync(m => m.ModuleType == "Interaction" && m.ModelName == "telegram"))
    {
        db.AiModules.Add(new AiModule
        {
            Id = Guid.NewGuid(),
            Name = "Telegram Interaction",
            Description = "Pausa el pipeline y envia un mensaje a Telegram para obtener feedback del usuario.",
            ProviderType = "System",
            ModuleType = "Interaction",
            ModelName = "telegram",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
    }

    await db.SaveChangesAsync();
    await EnsureTelegramWebhookAsync(telegram, conn.BotToken);

    return Results.Created($"/api/messaging-connections/{conn.Id}", new MessagingConnectionResponse(
        conn.Id, conn.Name, conn.Provider, conn.ChatId, conn.CreatedAt, conn.UpdatedAt, 0));
}).RequireAuthorization();

app.MapPut("/api/messaging-connections/{id:guid}", async (
    Guid id, UpdateMessagingConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.Telegram.TelegramService telegram) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.MessagingConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.ChatId))
        return Results.BadRequest(new { error = "Nombre y chat id son obligatorios." });

    conn.Name = req.Name.Trim();
    conn.ChatId = req.ChatId.Trim();
    if (!string.IsNullOrWhiteSpace(req.BotToken))
        conn.BotToken = req.BotToken.Trim();
    conn.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    await EnsureTelegramWebhookAsync(telegram, conn.BotToken);
    return Results.Ok(new { message = "Conexion actualizada" });
}).RequireAuthorization();

app.MapDelete("/api/messaging-connections/{id:guid}", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.MessagingConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    db.MessagingConnections.Remove(conn);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// ==================== Shopify Connections ====================

// Asegura que el modulo sentinel "Shopify Blog" exista en el catalogo.
static async Task EnsureShopifyBlogSentinelAsync(UserDbContext db)
{
    if (await db.AiModules.AnyAsync(m => m.ModuleType == "ShopifyBlog")) return;
    db.AiModules.Add(new AiModule
    {
        Id = Guid.NewGuid(),
        Name = "Shopify Blog",
        Description = "Publica un articulo de blog en una tienda Shopify.",
        ProviderType = "System",
        ModuleType = "ShopifyBlog",
        ModelName = "shopify-blog",
        IsEnabled = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    });
}

app.MapGet("/api/shopify-connections", async (
    HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conns = await db.ShopifyConnections.OrderByDescending(c => c.CreatedAt).ToListAsync();
    var refs = await db.Projects.Where(p => p.DeletedAt == null).Select(p => p.ShopifyConnectionId).ToListAsync();

    var result = conns.Select(c => new ShopifyConnectionResponse(
        c.Id, c.Name, c.ShopDomain, c.CreatedAt, c.UpdatedAt, refs.Count(r => r == c.Id)));
    return Results.Ok(result);
}).RequireAuthorization();

app.MapPost("/api/shopify-connections", async (
    CreateShopifyConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.ShopDomain)
        || string.IsNullOrWhiteSpace(req.ClientId) || string.IsNullOrWhiteSpace(req.ClientSecret))
        return Results.BadRequest(new { error = "Nombre, dominio, Client ID y Client Secret son obligatorios." });

    var conn = new ShopifyConnection
    {
        Id = Guid.NewGuid(),
        Name = req.Name.Trim(),
        ShopDomain = Server.Services.Shopify.ShopifyService.NormalizeDomain(req.ShopDomain),
        ClientId = req.ClientId.Trim(),
        ClientSecret = req.ClientSecret.Trim(),
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
    db.ShopifyConnections.Add(conn);
    await EnsureShopifyBlogSentinelAsync(db);
    await db.SaveChangesAsync();

    return Results.Created($"/api/shopify-connections/{conn.Id}", new ShopifyConnectionResponse(
        conn.Id, conn.Name, conn.ShopDomain, conn.CreatedAt, conn.UpdatedAt, 0));
}).RequireAuthorization();

app.MapPut("/api/shopify-connections/{id:guid}", async (
    Guid id, UpdateShopifyConnectionRequest req, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.ShopifyConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.ShopDomain))
        return Results.BadRequest(new { error = "Nombre y dominio son obligatorios." });

    conn.Name = req.Name.Trim();
    conn.ShopDomain = Server.Services.Shopify.ShopifyService.NormalizeDomain(req.ShopDomain);
    if (!string.IsNullOrWhiteSpace(req.ClientId))
        conn.ClientId = req.ClientId.Trim();
    if (!string.IsNullOrWhiteSpace(req.ClientSecret))
        conn.ClientSecret = req.ClientSecret.Trim();
    conn.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new { message = "Conexion actualizada" });
}).RequireAuthorization();

app.MapDelete("/api/shopify-connections/{id:guid}", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.ShopifyConnections.FindAsync(id);
    if (conn is null) return Results.NotFound();

    db.ShopifyConnections.Remove(conn);
    await db.SaveChangesAsync();
    return Results.NoContent();
}).RequireAuthorization();

// Lista los blogs de la tienda Shopify asignada al proyecto (para elegir destino en el nodo).
app.MapGet("/api/projects/{projectId:guid}/shopify/blogs", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.Shopify.ShopifyService shopify) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();
    if (project.ShopifyConnectionId is null)
        return Results.BadRequest(new { error = "El proyecto no tiene una conexion de Shopify asignada." });

    var conn = await db.ShopifyConnections.FindAsync(project.ShopifyConnectionId.Value);
    if (conn is null)
        return Results.BadRequest(new { error = "La conexion de Shopify asignada ya no existe." });

    try
    {
        var blogs = await shopify.ListBlogsAsync(conn.ShopDomain, conn.ClientId, conn.ClientSecret, ctx.RequestAborted);
        return Results.Ok(blogs);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// ==================== Google Search Console ====================

// Lista las propiedades a las que tiene acceso la cuenta de servicio de una API key
// "SearchConsole". Sirve para elegir la propiedad del modulo y para comprobar que la
// credencial funciona antes de ejecutar un pipeline.
app.MapGet("/api/search-console/sites", async (
    Guid apiKeyId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.SearchConsole.SearchConsoleService searchConsole) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(apiKeyId);
    if (key is null || key.ProviderType != "SearchConsole")
        return Results.BadRequest(new { error = "La API key no existe o no es de Search Console." });

    try
    {
        var sites = await searchConsole.ListSitesAsync(key.EncryptedKey, ctx.RequestAborted);
        return Results.Ok(sites);
    }
    catch (Server.Services.SearchConsole.SearchConsoleException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// ==================== Shopify (modulo de tienda) ====================

// Comprueba una conexion de Shopify: nombre y moneda de la tienda y permisos (scopes)
// concedidos a la app. El modulo Shopify lo usa para avisar de los que faltan.
app.MapGet("/api/shopify-connections/{id:guid}/check", async (
    Guid id, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.Shopify.ShopifyService shopify) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var conn = await db.ShopifyConnections.FindAsync(id);
    if (conn is null) return Results.NotFound(new { error = "La conexion de Shopify no existe." });

    try
    {
        var session = await shopify.OpenSessionAsync(conn.ShopDomain, conn.ClientId, conn.ClientSecret, ctx.RequestAborted);
        var data = await session.ExecuteAsync(
            "query { shop { name currencyCode myshopifyDomain } currentAppInstallation { accessScopes { handle } } }",
            null, ctx.RequestAborted);
        var shop = data.GetProperty("shop");
        var scopes = data.GetProperty("currentAppInstallation").GetProperty("accessScopes").EnumerateArray()
            .Select(s => s.GetProperty("handle").GetString() ?? "").Where(s => s != "").OrderBy(s => s).ToList();
        return Results.Ok(new ShopifyConnectionCheckDto(
            shop.GetProperty("name").GetString() ?? "", shop.GetProperty("myshopifyDomain").GetString() ?? conn.ShopDomain,
            shop.GetProperty("currencyCode").GetString() ?? "", scopes));
    }
    catch (Exception ex) when (ex is Server.Services.ShopifyStore.ShopifyStoreException or HttpRequestException or TimeoutException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// Acciones del modulo Shopify, instrucciones que recibe la IA del modulo de delante y
// Formato de la conexion de su entrada, para las acciones permitidas ("acciones",
// separadas por comas; sin el parametro, las de lectura). Lo usan el formulario del
// modulo (permisos y vista de las instrucciones) y el editor del pipeline (formato).
app.MapGet("/api/shopify-module/spec", (string? acciones) =>
{
    var allowed = Server.Services.ShopifyStore.ShopifyActions.ParseAllowed(acciones);
    return Results.Ok(new ShopifyModuleSpecDto(
        Server.Services.ShopifyStore.ShopifyActions.All
            .Select(a => new ShopifyActionDto(a.Id, a.Label, a.Group, a.IsWrite, a.Scopes, a.Description))
            .ToList(),
        allowed.ToList(),
        Server.Services.ShopifyStore.ShopifyInstructions.For(allowed),
        Server.Services.ShopifyStore.ShopifyInstructions.Format(allowed)));
}).RequireAuthorization();

// ==================== Amazon Seller (SP-API) ====================

// Marketplaces de la cuenta de una API key "AmazonSeller" (Sellers API). Sirve para
// comprobar que la credencial funciona y para elegir el marketplace del modulo.
app.MapGet("/api/amazon-seller/marketplaces", async (
    Guid apiKeyId, string? region, bool? sandbox, HttpContext ctx, UserManager<ApplicationUser> um,
    ITenantDbContextFactory factory, Server.Services.AmazonSeller.AmazonSellerService amazon) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var key = await db.ApiKeys.FindAsync(apiKeyId);
    if (key is null || key.ProviderType != Server.Services.Ai.Handlers.AmazonSellerModuleHandler.Type)
        return Results.BadRequest(new { error = "La API key no existe o no es de Amazon Seller." });

    var effectiveRegion = string.IsNullOrWhiteSpace(region)
        ? Server.Services.AmazonSeller.AmazonMarketplaces.Europe
        : region.Trim().ToLowerInvariant();
    try
    {
        var marketplaces = await amazon.ListMarketplacesAsync(key.EncryptedKey, effectiveRegion, sandbox ?? false, ctx.RequestAborted);
        return Results.Ok(marketplaces);
    }
    catch (Server.Services.AmazonSeller.AmazonSellerException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).RequireAuthorization();

// ==================== Project ↔ Connections assignment ====================

app.MapGet("/api/projects/{projectId:guid}/connections", async (
    Guid projectId, HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory factory) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    return Results.Ok(new ProjectConnectionsDto(
        project.InstagramConnectionId, project.TikTokConnectionId,
        project.PinterestConnectionId, project.ThreadsConnectionId,
        project.TelegramConnectionId, project.ShopifyConnectionId));
}).RequireAuthorization();

app.MapPut("/api/projects/{projectId:guid}/connections", async (
    Guid projectId, ProjectConnectionsDto dto, HttpContext ctx,
    UserManager<ApplicationUser> um, ITenantDbContextFactory factory,
    Server.Services.Telegram.TelegramService telegram) =>
{
    await using var db = await ResolveTenantDb(ctx, um, factory);
    if (db is null) return Results.Unauthorized();

    var project = await db.Projects.FindAsync(projectId);
    if (project is null) return Results.NotFound();

    // Validate that each assigned connection exists and matches its slot.
    async Task<bool> ValidSocialAsync(Guid? connId, string platform)
    {
        if (connId is null) return true;
        var c = await db.SocialConnections.FindAsync(connId.Value);
        return c is not null && c.Platform == platform;
    }

    if (!await ValidSocialAsync(dto.InstagramConnectionId, "instagram")
        || !await ValidSocialAsync(dto.TikTokConnectionId, "tiktok")
        || !await ValidSocialAsync(dto.PinterestConnectionId, "pinterest")
        || !await ValidSocialAsync(dto.ThreadsConnectionId, "threads"))
        return Results.BadRequest(new { error = "Conexion social invalida para la plataforma." });

    MessagingConnection? tgConn = null;
    if (dto.TelegramConnectionId is not null)
    {
        tgConn = await db.MessagingConnections.FindAsync(dto.TelegramConnectionId.Value);
        if (tgConn is null || tgConn.Provider != "telegram")
            return Results.BadRequest(new { error = "Conexion de Telegram invalida." });
    }

    if (dto.ShopifyConnectionId is not null
        && await db.ShopifyConnections.FindAsync(dto.ShopifyConnectionId.Value) is null)
        return Results.BadRequest(new { error = "Conexion de Shopify invalida." });

    project.InstagramConnectionId = dto.InstagramConnectionId;
    project.TikTokConnectionId = dto.TikTokConnectionId;
    project.PinterestConnectionId = dto.PinterestConnectionId;
    project.ThreadsConnectionId = dto.ThreadsConnectionId;
    project.TelegramConnectionId = dto.TelegramConnectionId;
    project.ShopifyConnectionId = dto.ShopifyConnectionId;
    project.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();

    if (tgConn is not null)
        await EnsureTelegramWebhookAsync(telegram, tgConn.BotToken);

    return Results.Ok(new { message = "Conexiones del proyecto actualizadas" });
}).RequireAuthorization();

// ==================== Telegram Webhook Endpoint ====================

app.MapPost("/api/webhooks/telegram", async (
    HttpContext ctx, Server.Services.Telegram.TelegramUpdateHandler handler,
    Server.Services.Agents.AgentBotDirectory agentBots, Server.Services.Agents.AgentTelegramRouter agentRouter) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();

    System.Text.Json.JsonElement json;
    try { json = System.Text.Json.JsonDocument.Parse(body).RootElement; }
    catch { return Results.Ok(); }

    // Bot de un agente (?bot=): lo atiende el agente salvo que sea una interaccion de pipeline.
    var agentBot = await agentBots.FindByTokenIdAsync(ctx.Request.Query["bot"].FirstOrDefault());
    if (await agentRouter.TryHandleAsync(json, agentBot))
        return Results.Ok();

    await handler.ProcessUpdateAsync(json);
    return Results.Ok();
});

Server.Endpoints.AgentEndpoints.Map(app);
Server.Endpoints.ProviderAccountEndpoints.Map(app);
Server.Endpoints.UsageEndpoints.Map(app);

app.MapHub<ExecutionHub>("/hubs/execution");

// ── Build info ──
// El commit llega acortado y la fecha ya convertida a hora de Madrid: el pie del
// panel izquierdo solo tiene que pintarlos.
app.MapGet("/api/build-info", () =>
{
    var info = BuildInfo.Read(AppContext.BaseDirectory);
    return Results.Ok(new
    {
        commitHash = info.CommitHash,
        buildDate = info.BuildDate,
        commitFull = info.CommitFull,
        source = info.Source,
        runtimeBuilt = info.RuntimeBuilt
    });
});

app.Run();
