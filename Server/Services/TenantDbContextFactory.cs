using Microsoft.EntityFrameworkCore;
using Server.Data;

namespace Server.Services
{
    public interface ITenantDbContextFactory
    {
        UserDbContext Create(string dbName);
    }

    public class TenantDbContextFactory : ITenantDbContextFactory
    {
        private readonly IConfiguration _cfg;
        private readonly ILogger<TenantDbContextFactory> _log;

        public TenantDbContextFactory(IConfiguration cfg, ILogger<TenantDbContextFactory> log)
        {
            _cfg = cfg;
            _log = log;
        }

        public UserDbContext Create(string dbName)
        {
            var tpl = _cfg.GetConnectionString("TenantTemplate")!;
            var cs = tpl.Replace("{db}", dbName);
            var opts = new DbContextOptionsBuilder<UserDbContext>()
                .UseNpgsql(cs)
                .Options;
            var ctx = new UserDbContext(opts);
            ApplyPendingColumns(ctx, _log);
            return ctx;
        }

        private static void ApplyPendingColumns(UserDbContext ctx, ILogger log)
        {
            RunSafe(ctx, "ALTER TABLE \"Projects\" ADD COLUMN IF NOT EXISTS \"Context\" text", log);
            RunSafe(ctx, "ALTER TABLE \"Projects\" ADD COLUMN IF NOT EXISTS \"GraphLayout\" text", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""IsPinned"" boolean NOT NULL DEFAULT false", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""IsTestProject"" boolean NOT NULL DEFAULT false", log);

            // ── Proyectos de alto nivel: agrupacion organizativa de pipelines ──
            // ON DELETE SET NULL: borrar la agrupacion deja los pipelines sin agrupar,
            // nunca los borra.
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProjectGroups"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Name"" varchar(200) NOT NULL,
                    ""Description"" varchar(2000),
                    ""SortOrder"" integer NOT NULL DEFAULT 0,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ProjectGroups_SortOrder"" ON ""ProjectGroups"" (""SortOrder"")", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""ProjectGroupId"" uuid REFERENCES ""ProjectGroups""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_Projects_ProjectGroupId"" ON ""Projects"" (""ProjectGroupId"")", log);

            // ── Papelera de pipelines: borrado logico. null = activo. Los listados
            //    filtran por DeletedAt IS NULL; la papelera muestra el resto. ──
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""DeletedAt"" timestamp with time zone", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_Projects_DeletedAt"" ON ""Projects"" (""DeletedAt"")", log);

            // ── Tipo de pipeline (Normal / Trigger) y estado de los triggers ──
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""ProjectType"" varchar(50) NOT NULL DEFAULT 'Normal'", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""TriggerType"" varchar(100)", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""TriggerConfig"" text", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProjectTriggerStates"" (
                    ""ProjectId"" uuid NOT NULL PRIMARY KEY REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""ConfigKey"" varchar(500) NOT NULL,
                    ""BaselineAt"" timestamp with time zone,
                    ""ArmedAt"" timestamp with time zone,
                    ""LastCheckedAt"" timestamp with time zone,
                    ""LastFiredAt"" timestamp with time zone,
                    ""LastError"" text,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectTriggerStates"" ADD COLUMN IF NOT EXISTS ""ArmedAt"" timestamp with time zone", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""TriggerSeenItems"" (
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""ItemKey"" varchar(500) NOT NULL,
                    ""SeenAt"" timestamp with time zone NOT NULL,
                    PRIMARY KEY (""ProjectId"", ""ItemKey"")
                )", log);

            // ── Conexiones reutilizables (redes sociales + mensajeria) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""SocialConnections"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Name"" varchar(200) NOT NULL,
                    ""Platform"" varchar(50) NOT NULL,
                    ""ApiKey"" text NOT NULL,
                    ""ChannelId"" varchar(200) NOT NULL,
                    ""ChannelName"" varchar(200),
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_SocialConnections_Platform"" ON ""SocialConnections"" (""Platform"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""MessagingConnections"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Name"" varchar(200) NOT NULL,
                    ""Provider"" varchar(50) NOT NULL,
                    ""BotToken"" text NOT NULL,
                    ""ChatId"" varchar(200) NOT NULL,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_MessagingConnections_Provider"" ON ""MessagingConnections"" (""Provider"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ShopifyConnections"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Name"" varchar(200) NOT NULL,
                    ""ShopDomain"" varchar(255) NOT NULL,
                    ""ClientId"" varchar(255) NOT NULL DEFAULT '',
                    ""ClientSecret"" text NOT NULL DEFAULT '',
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            // Migracion del modelo viejo (token estatico) al nuevo (client credentials).
            RunSafe(ctx, @"ALTER TABLE ""ShopifyConnections"" ADD COLUMN IF NOT EXISTS ""ClientId"" varchar(255) NOT NULL DEFAULT ''", log);
            RunSafe(ctx, @"ALTER TABLE ""ShopifyConnections"" ADD COLUMN IF NOT EXISTS ""ClientSecret"" text NOT NULL DEFAULT ''", log);
            RunSafe(ctx, @"ALTER TABLE ""ShopifyConnections"" DROP COLUMN IF EXISTS ""AccessToken""", log);

            // Referencias del proyecto a las conexiones asignadas
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""InstagramConnectionId"" uuid REFERENCES ""SocialConnections""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""TikTokConnectionId"" uuid REFERENCES ""SocialConnections""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""PinterestConnectionId"" uuid REFERENCES ""SocialConnections""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""ThreadsConnectionId"" uuid REFERENCES ""SocialConnections""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""TelegramConnectionId"" uuid REFERENCES ""MessagingConnections""(""Id"") ON DELETE SET NULL", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""ShopifyConnectionId"" uuid REFERENCES ""ShopifyConnections""(""Id"") ON DELETE SET NULL", log);

            // Columnas JSON antiguas (credenciales por proyecto) reemplazadas por conexiones
            RunSafe(ctx, @"ALTER TABLE ""Projects"" DROP COLUMN IF EXISTS ""TelegramConfig""", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" DROP COLUMN IF EXISTS ""InstagramConfig""", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" DROP COLUMN IF EXISTS ""TikTokConfig""", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" DROP COLUMN IF EXISTS ""PinterestConfig""", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"PausedAtModuleId\" uuid", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" DROP COLUMN IF EXISTS \"PausedAtStepOrder\"", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"PausedStepData\" text", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"UserInput\" text", log);
            // Nombre anterior de la feature ("constantes"): si un entorno alcanzo a
            // crearla con el nombre viejo, se renombra en vez de duplicar tabla y
            // columnas. Va antes de los CREATE/ADD de abajo para que estos no la
            // recreen vacia y se pierdan los valores ya guardados.
            RunSafe(ctx, @"
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM information_schema.tables
                               WHERE table_name = 'ProjectConstants')
                       AND NOT EXISTS (SELECT 1 FROM information_schema.tables
                                       WHERE table_name = 'ProjectVariables') THEN
                        ALTER TABLE ""ProjectConstants"" RENAME TO ""ProjectVariables"";
                    END IF;

                    IF EXISTS (SELECT 1 FROM information_schema.columns
                               WHERE table_name = 'ProjectExecutions' AND column_name = 'ConstantsJson')
                       AND NOT EXISTS (SELECT 1 FROM information_schema.columns
                                       WHERE table_name = 'ProjectExecutions' AND column_name = 'VariablesJson') THEN
                        ALTER TABLE ""ProjectExecutions"" RENAME COLUMN ""ConstantsJson"" TO ""VariablesJson"";
                    END IF;

                    IF EXISTS (SELECT 1 FROM information_schema.columns
                               WHERE table_name = 'ProjectSchedules' AND column_name = 'ConstantsJson')
                       AND NOT EXISTS (SELECT 1 FROM information_schema.columns
                                       WHERE table_name = 'ProjectSchedules' AND column_name = 'VariablesJson') THEN
                        ALTER TABLE ""ProjectSchedules"" RENAME COLUMN ""ConstantsJson"" TO ""VariablesJson"";
                    END IF;
                END $$", log);
            RunSafe(ctx, @"ALTER INDEX IF EXISTS ""IX_ProjectConstants_ProjectId_Key"" RENAME TO ""IX_ProjectVariables_ProjectId_Key""", log);

            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"VariablesJson\" text", log);

            // ── Variables del pipeline: se declaran en el proyecto y su valor se
            //    fija en cada ejecucion (tematica, keyword...) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProjectVariables"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""Key"" varchar(50) NOT NULL,
                    ""Description"" varchar(500),
                    ""SortOrder"" integer NOT NULL DEFAULT 0,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_ProjectVariables_ProjectId_Key"" ON ""ProjectVariables"" (""ProjectId"", ""Key"")", log);
            // Una variable no tiene valor fijo: el valor lo pone siempre la ejecucion.
            RunSafe(ctx, @"ALTER TABLE ""ProjectVariables"" DROP COLUMN IF EXISTS ""DefaultValue""", log);
            // Tipo de la variable: texto libre (por defecto) o carpeta de la biblioteca.
            RunSafe(ctx, @"ALTER TABLE ""ProjectVariables"" ADD COLUMN IF NOT EXISTS ""Type"" varchar(30) NOT NULL DEFAULT 'text'", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectVariables"" ADD COLUMN IF NOT EXISTS ""SourceModuleId"" uuid", log);
            // Intento anterior de guardar la carpeta en la propia variable: el valor de
            // una variable lo pone la ejecucion (o la planificacion), nunca su definicion.
            RunSafe(ctx, @"ALTER TABLE ""ProjectVariables"" DROP COLUMN IF EXISTS ""FolderPath""", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ExecutionLogs"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ExecutionId"" uuid NOT NULL REFERENCES ""ProjectExecutions""(""Id"") ON DELETE CASCADE,
                    ""Level"" varchar(20) NOT NULL DEFAULT 'info',
                    ""Message"" text NOT NULL,
                    ""ProjectModuleId"" uuid,
                    ""ModuleName"" varchar(200),
                    ""Timestamp"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"ALTER TABLE ""ExecutionLogs"" ADD COLUMN IF NOT EXISTS ""ProjectModuleId"" uuid", log);
            RunSafe(ctx, @"ALTER TABLE ""ExecutionLogs"" ADD COLUMN IF NOT EXISTS ""ModuleName"" varchar(200)", log);
            RunSafe(ctx, @"ALTER TABLE ""ExecutionLogs"" DROP COLUMN IF EXISTS ""StepOrder""", log);
            RunSafe(ctx, @"ALTER TABLE ""ExecutionLogs"" DROP COLUMN IF EXISTS ""StepName""", log);
            RunSafe(ctx, @"
                CREATE INDEX IF NOT EXISTS ""IX_ExecutionLogs_ExecutionId""
                ON ""ExecutionLogs"" (""ExecutionId"")", log);
            RunSafe(ctx, "ALTER TABLE \"StepExecutions\" ADD COLUMN IF NOT EXISTS \"EstimatedCost\" numeric NOT NULL DEFAULT 0", log);
            RunSafe(ctx, @"DROP INDEX IF EXISTS ""IX_StepExecutions_ExecutionId_StepOrder""", log);
            RunSafe(ctx, @"ALTER TABLE ""StepExecutions"" DROP COLUMN IF EXISTS ""StepOrder""", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_StepExecutions_ExecutionId"" ON ""StepExecutions"" (""ExecutionId"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_StepExecutions_ExecutionId_ProjectModuleId"" ON ""StepExecutions"" (""ExecutionId"", ""ProjectModuleId"")", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"TotalEstimatedCost\" numeric NOT NULL DEFAULT 0", log);
            RunSafe(ctx, "ALTER TABLE \"ProjectExecutions\" ADD COLUMN IF NOT EXISTS \"ExecutionSummary\" text", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProjectSchedules"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""IsEnabled"" boolean NOT NULL DEFAULT true,
                    ""CronExpression"" varchar(100) NOT NULL,
                    ""TimeZone"" varchar(100) NOT NULL DEFAULT 'UTC',
                    ""UserInput"" text,
                    ""LastRunAt"" timestamp with time zone,
                    ""NextRunAt"" timestamp with time zone,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ProjectSchedules_ProjectId"" ON ""ProjectSchedules"" (""ProjectId"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ProjectSchedules_IsEnabled_NextRunAt"" ON ""ProjectSchedules"" (""IsEnabled"", ""NextRunAt"")", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""UseHistory"" boolean NOT NULL DEFAULT true", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""UsePromptQueue"" boolean NOT NULL DEFAULT false", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""AutoPlanTopics"" boolean NOT NULL DEFAULT false", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""VariablesJson"" text", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""LastSkippedAt"" timestamp with time zone", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectSchedules"" ADD COLUMN IF NOT EXISTS ""LastSkipReason"" text", log);

            // ── Planned Prompts queue (planificador de ejecuciones) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""PlannedPrompts"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""OrderIndex"" integer NOT NULL DEFAULT 0,
                    ""Content"" text NOT NULL,
                    ""Status"" varchar(20) NOT NULL DEFAULT 'Pending',
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL,
                    ""UsedAt"" timestamp with time zone,
                    ""ExecutionId"" uuid
                )", log);
            RunSafe(ctx, @"ALTER TABLE ""PlannedPrompts"" ADD COLUMN IF NOT EXISTS ""VariablesJson"" text", log);
            RunSafe(ctx, @"ALTER TABLE ""PlannedPrompts"" ADD COLUMN IF NOT EXISTS ""Topic"" text", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_PlannedPrompts_ProjectId"" ON ""PlannedPrompts"" (""ProjectId"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_PlannedPrompts_ProjectId_Status_OrderIndex"" ON ""PlannedPrompts"" (""ProjectId"", ""Status"", ""OrderIndex"")", log);

            // ── Motor de tematicas: pipeline que rellena la cola de otro ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ThemeEngines"" (
                    ""ProjectId"" uuid NOT NULL PRIMARY KEY REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""EngineProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""Count"" integer NOT NULL,
                    ""Brief"" text,
                    ""AutoRefill"" boolean NOT NULL,
                    ""NextAttemptAt"" timestamp with time zone,
                    ""LastRunAt"" timestamp with time zone,
                    ""LastAddedCount"" integer NOT NULL,
                    ""LastError"" text,
                    ""LastDiscarded"" text,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);

            // ModuleFiles: paso de AiModuleId (catalogo) a ProjectModuleId (instancia).
            // Si la tabla todavia tiene la columna vieja, se elimina y se recrea con
            // el nuevo esquema. Los archivos existentes se descartan a proposito —
            // estaban compartidos entre instancias por el bug original.
            RunSafe(ctx, @"
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM information_schema.columns
                        WHERE table_name = 'ModuleFiles' AND column_name = 'AiModuleId'
                    ) THEN
                        DROP TABLE ""ModuleFiles"" CASCADE;
                    END IF;
                END $$", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ModuleFiles"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectModuleId"" uuid NOT NULL REFERENCES ""ProjectModules""(""Id"") ON DELETE CASCADE,
                    ""FileName"" varchar(500) NOT NULL,
                    ""ContentType"" varchar(100) NOT NULL,
                    ""FilePath"" varchar(1000) NOT NULL,
                    ""FileSize"" bigint NOT NULL DEFAULT 0,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModuleFiles_ProjectModuleId"" ON ""ModuleFiles"" (""ProjectModuleId"")", log);
            // Drop legacy graph fields that are no longer part of the source model
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" DROP COLUMN IF EXISTS ""BranchId""", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" DROP COLUMN IF EXISTS ""BranchFromStep""", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectExecutions"" DROP COLUMN IF EXISTS ""PausedBranches""", log);

            RunSafe(ctx, @"DROP INDEX IF EXISTS ""IX_ProjectModules_ProjectId_StepOrder""", log);
            RunSafe(ctx, @"DROP INDEX IF EXISTS ""IX_ProjectModules_ProjectId_BranchId_StepOrder""", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" DROP COLUMN IF EXISTS ""StepOrder""", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" DROP COLUMN IF EXISTS ""InputMapping""", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ProjectModules_ProjectId"" ON ""ProjectModules"" (""ProjectId"")", log);

            // ── Visual graph: node positions on ProjectModule ──
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" ADD COLUMN IF NOT EXISTS ""PosX"" double precision NOT NULL DEFAULT 0", log);
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" ADD COLUMN IF NOT EXISTS ""PosY"" double precision NOT NULL DEFAULT 0", log);

            // ── Sub-proyectos encadenados: un nodo "SubProject" referencia otro Project
            //    que se ejecuta completo como un unico modulo. ON DELETE SET NULL para
            //    que borrar el proyecto insertado deje el nodo huerfano (fallara con un
            //    mensaje claro) en vez de arrastrar el pipeline padre. ──
            RunSafe(ctx, @"ALTER TABLE ""ProjectModules"" ADD COLUMN IF NOT EXISTS ""SubProjectId"" uuid REFERENCES ""Projects""(""Id"") ON DELETE SET NULL", log);

            // ── Visual graph: dedicated connections table ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ModuleConnections"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""FromModuleId"" uuid NOT NULL REFERENCES ""ProjectModules""(""Id"") ON DELETE CASCADE,
                    ""FromPort"" varchar(100) NOT NULL,
                    ""ToModuleId"" uuid NOT NULL REFERENCES ""ProjectModules""(""Id"") ON DELETE CASCADE,
                    ""ToPort"" varchar(100) NOT NULL,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModuleConnections_ProjectId"" ON ""ModuleConnections"" (""ProjectId"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModuleConnections_FromModuleId_FromPort"" ON ""ModuleConnections"" (""FromModuleId"", ""FromPort"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModuleConnections_ToModuleId_ToPort"" ON ""ModuleConnections"" (""ToModuleId"", ""ToPort"")", log);
            RunSafe(ctx, @"ALTER TABLE ""ModuleConnections"" ADD COLUMN IF NOT EXISTS ""Format"" text", log);

            // ── Orchestrator outputs table ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""OrchestratorOutputs"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectModuleId"" uuid NOT NULL REFERENCES ""ProjectModules""(""Id"") ON DELETE CASCADE,
                    ""OutputKey"" varchar(100) NOT NULL,
                    ""Label"" varchar(500) NOT NULL,
                    ""Prompt"" text NOT NULL,
                    ""SortOrder"" integer NOT NULL DEFAULT 0,
                    ""TargetModuleId"" uuid REFERENCES ""AiModules""(""Id"") ON DELETE SET NULL,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_OrchestratorOutputs_ProjectModuleId"" ON ""OrchestratorOutputs"" (""ProjectModuleId"")", log);
            RunSafe(ctx, @"ALTER TABLE ""OrchestratorOutputs"" ADD COLUMN IF NOT EXISTS ""DataType"" varchar(50) NOT NULL DEFAULT 'text'", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""Rules"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Title"" varchar(200) NOT NULL,
                    ""Content"" text NOT NULL,
                    ""IsActive"" boolean NOT NULL DEFAULT true,
                    ""SortOrder"" integer NOT NULL DEFAULT 0,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_Rules_IsActive_SortOrder"" ON ""Rules"" (""IsActive"", ""SortOrder"")", log);

            // ── Excepciones de regla por modulo del catalogo: ese AiModule deja de
            //    recibir la regla (constante o propia). ON DELETE CASCADE porque una
            //    excepcion de un modulo borrado no significa nada. ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""RuleExceptions"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""RuleKey"" varchar(100) NOT NULL,
                    ""AiModuleId"" uuid NOT NULL REFERENCES ""AiModules""(""Id"") ON DELETE CASCADE,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_RuleExceptions_RuleKey_AiModuleId"" ON ""RuleExceptions"" (""RuleKey"", ""AiModuleId"")", log);

            // ── Historial de versiones de prompts por modulo ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""PromptVersions"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""AiModuleId"" uuid NOT NULL REFERENCES ""AiModules""(""Id"") ON DELETE CASCADE,
                    ""Field"" varchar(50) NOT NULL,
                    ""Content"" text NOT NULL,
                    ""Source"" varchar(30) NOT NULL DEFAULT 'edit',
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_PromptVersions_AiModuleId_Field_CreatedAt"" ON ""PromptVersions"" (""AiModuleId"", ""Field"", ""CreatedAt"")", log);

            // ── Feedback humano sobre ejecuciones (base del bucle de aprendizaje) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ExecutionFeedbacks"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ExecutionId"" uuid NOT NULL REFERENCES ""ProjectExecutions""(""Id"") ON DELETE CASCADE,
                    ""StepExecutionId"" uuid,
                    ""ProjectModuleId"" uuid,
                    ""Rating"" varchar(20) NOT NULL DEFAULT 'negative',
                    ""Comment"" text,
                    ""Source"" varchar(40) NOT NULL DEFAULT 'telegram_abort',
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ExecutionFeedbacks_ExecutionId"" ON ""ExecutionFeedbacks"" (""ExecutionId"")", log);

            // ── Config del modelo analista por proyecto ──
            // Activado por defecto: al crearse la columna, todos los proyectos existentes
            // arrancan con aprendizaje automático. El usuario puede desactivarlo por proyecto.
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""LearningEnabled"" boolean NOT NULL DEFAULT true", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ALTER COLUMN ""LearningEnabled"" SET DEFAULT true", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""AnalystModelProvider"" varchar(100)", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""AnalystModelName"" varchar(200)", log);

            // ── Documento vivo de aprendizaje (uno por proyecto) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProjectLearningDocs"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""Content"" text NOT NULL DEFAULT '',
                    ""ActiveLearningsJson"" text,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_ProjectLearningDocs_ProjectId"" ON ""ProjectLearningDocs"" (""ProjectId"")", log);

            // ── Histórico de análisis de aprendizaje (append-only) ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""LearningEntries"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ProjectId"" uuid NOT NULL,
                    ""ExecutionId"" uuid NOT NULL,
                    ""FeedbackId"" uuid,
                    ""AnalystModel"" varchar(200) NOT NULL DEFAULT '',
                    ""UserComment"" text,
                    ""AttributionsJson"" text,
                    ""ImageCritique"" text,
                    ""Conclusion"" text,
                    ""DocAction"" varchar(40) NOT NULL DEFAULT 'none',
                    ""DocChange"" text,
                    ""Status"" varchar(20) NOT NULL DEFAULT 'ok',
                    ""Error"" text,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_LearningEntries_ProjectId"" ON ""LearningEntries"" (""ProjectId"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_LearningEntries_ExecutionId"" ON ""LearningEntries"" (""ExecutionId"")", log);

            // ── Catalogo de modelos: foto, historico de cambios y ejecuciones del escaneo ──
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ModelCatalogSnapshots"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ModelId"" varchar(200) NOT NULL,
                    ""Provider"" varchar(100) NOT NULL,
                    ""DisplayName"" varchar(200) NOT NULL DEFAULT '',
                    ""Kind"" varchar(20) NOT NULL DEFAULT 'text',
                    ""InputPerMTok"" numeric,
                    ""OutputPerMTok"" numeric,
                    ""ImageLow"" numeric,
                    ""ImageMedium"" numeric,
                    ""ImageHigh"" numeric,
                    ""AuxAmount"" numeric,
                    ""AuxUnit"" varchar(100),
                    ""LifecycleStatus"" varchar(20) NOT NULL DEFAULT 'active',
                    ""Source"" varchar(20) NOT NULL DEFAULT 'catalog',
                    ""AvailableUpstream"" boolean,
                    ""FirstSeenAt"" timestamp with time zone NOT NULL,
                    ""LastSeenAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_ModelCatalogSnapshots_ModelId"" ON ""ModelCatalogSnapshots"" (""ModelId"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ModelCatalogChanges"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""ScanId"" uuid NOT NULL,
                    ""ModelId"" varchar(200) NOT NULL,
                    ""Provider"" varchar(100) NOT NULL,
                    ""ChangeType"" varchar(40) NOT NULL,
                    ""Field"" varchar(60),
                    ""OldValue"" varchar(200),
                    ""NewValue"" varchar(200),
                    ""Note"" text,
                    ""DetectedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModelCatalogChanges_DetectedAt"" ON ""ModelCatalogChanges"" (""DetectedAt"")", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModelCatalogChanges_ScanId"" ON ""ModelCatalogChanges"" (""ScanId"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ModelScanRuns"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""StartedAt"" timestamp with time zone NOT NULL,
                    ""FinishedAt"" timestamp with time zone,
                    ""Status"" varchar(20) NOT NULL DEFAULT 'ok',
                    ""Trigger"" varchar(20) NOT NULL DEFAULT 'manual',
                    ""ModelsScanned"" integer NOT NULL DEFAULT 0,
                    ""ChangesDetected"" integer NOT NULL DEFAULT 0,
                    ""NewModels"" integer NOT NULL DEFAULT 0,
                    ""PriceChanges"" integer NOT NULL DEFAULT 0,
                    ""ProvidersQueried"" varchar(300),
                    ""IsBaseline"" boolean NOT NULL DEFAULT false,
                    ""Error"" text
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_ModelScanRuns_StartedAt"" ON ""ModelScanRuns"" (""StartedAt"")", log);

            // ── Agentes (docs/AGENTES.md) ──
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""SkillDescription"" text", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""SkillDescriptionHash"" varchar(64)", log);
            RunSafe(ctx, @"ALTER TABLE ""Projects"" ADD COLUMN IF NOT EXISTS ""SkillDescriptionUpdatedAt"" timestamp with time zone", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""Agents"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""Name"" varchar(200) NOT NULL,
                    ""Role"" text,
                    ""Tasks"" text,
                    ""Responsibilities"" text,
                    ""ExtraInstructions"" text,
                    ""ModelProvider"" varchar(50),
                    ""ModelName"" varchar(200),
                    ""RequireApproval"" boolean NOT NULL DEFAULT false,
                    ""MessagingConnectionId"" uuid REFERENCES ""MessagingConnections""(""Id"") ON DELETE SET NULL,
                    ""WakeEnabled"" boolean NOT NULL DEFAULT false,
                    ""WakeCron"" varchar(100),
                    ""TimeZone"" varchar(100) NOT NULL DEFAULT 'Europe/Madrid',
                    ""NextWakeAt"" timestamp with time zone,
                    ""LastWakeAt"" timestamp with time zone,
                    ""IsEnabled"" boolean NOT NULL DEFAULT true,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""AgentSkills"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""AgentId"" uuid NOT NULL REFERENCES ""Agents""(""Id"") ON DELETE CASCADE,
                    ""ProjectId"" uuid NOT NULL REFERENCES ""Projects""(""Id"") ON DELETE CASCADE,
                    ""MaxRunsPerDay"" integer,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"ALTER TABLE ""AgentSkills"" ADD COLUMN IF NOT EXISTS ""VariablesJson"" text", log);
            RunSafe(ctx, @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_AgentSkills_AgentId_ProjectId"" ON ""AgentSkills"" (""AgentId"", ""ProjectId"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""AgentSkillRuns"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""AgentId"" uuid NOT NULL,
                    ""ProjectId"" uuid NOT NULL,
                    ""Prompt"" text,
                    ""VariablesJson"" text,
                    ""Reason"" text,
                    ""Status"" varchar(50) NOT NULL,
                    ""ExecutionId"" uuid,
                    ""Error"" text,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""FinishedAt"" timestamp with time zone
                )", log);
            RunSafe(ctx, @"ALTER TABLE ""AgentSkillRuns"" ADD COLUMN IF NOT EXISTS ""ReportPending"" boolean NOT NULL DEFAULT false", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_AgentSkillRuns_AgentId_CreatedAt"" ON ""AgentSkillRuns"" (""AgentId"", ""CreatedAt"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""AgentMessages"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""AgentId"" uuid NOT NULL,
                    ""Role"" varchar(20) NOT NULL,
                    ""Content"" text NOT NULL,
                    ""CreatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_AgentMessages_AgentId_CreatedAt"" ON ""AgentMessages"" (""AgentId"", ""CreatedAt"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""AgentChanges"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""AgentId"" uuid NOT NULL,
                    ""ProjectId"" uuid NOT NULL,
                    ""Type"" varchar(50) NOT NULL,
                    ""PayloadJson"" text NOT NULL,
                    ""Summary"" text NOT NULL,
                    ""Reason"" text,
                    ""Status"" varchar(50) NOT NULL,
                    ""Error"" text,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""ResolvedAt"" timestamp with time zone
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_AgentChanges_AgentId_CreatedAt"" ON ""AgentChanges"" (""AgentId"", ""CreatedAt"")", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""TenantSettings"" (
                    ""Key"" varchar(200) NOT NULL PRIMARY KEY,
                    ""Value"" text,
                    ""UpdatedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""ProviderAccountStatuses"" (
                    ""SourceId"" uuid NOT NULL PRIMARY KEY,
                    ""State"" varchar(20) NOT NULL,
                    ""Message"" text,
                    ""Remaining"" bigint,
                    ""Limit"" bigint,
                    ""Unit"" varchar(50),
                    ""Plan"" varchar(100),
                    ""RenewsAt"" timestamp with time zone,
                    ""CheckedAt"" timestamp with time zone NOT NULL
                )", log);
            RunSafe(ctx, @"
                CREATE TABLE IF NOT EXISTS ""AiUsageRecords"" (
                    ""Id"" uuid NOT NULL PRIMARY KEY,
                    ""CreatedAt"" timestamp with time zone NOT NULL,
                    ""Provider"" varchar(50) NOT NULL,
                    ""ModelName"" varchar(200) NOT NULL,
                    ""Kind"" varchar(50) NOT NULL,
                    ""Source"" varchar(50) NOT NULL,
                    ""ApiKeyId"" uuid,
                    ""ProjectId"" uuid,
                    ""ExecutionId"" uuid,
                    ""Success"" boolean NOT NULL,
                    ""InputTokens"" bigint NOT NULL DEFAULT 0,
                    ""OutputTokens"" bigint NOT NULL DEFAULT 0,
                    ""CachedInputTokens"" bigint NOT NULL DEFAULT 0,
                    ""Images"" integer NOT NULL DEFAULT 0,
                    ""Characters"" bigint NOT NULL DEFAULT 0,
                    ""VideoSeconds"" numeric NOT NULL DEFAULT 0,
                    ""WebSearches"" integer NOT NULL DEFAULT 0,
                    ""Cost"" numeric NOT NULL DEFAULT 0
                )", log);
            RunSafe(ctx, @"CREATE INDEX IF NOT EXISTS ""IX_AiUsageRecords_CreatedAt"" ON ""AiUsageRecords"" (""CreatedAt"")", log);

            // Historial anterior a la tabla, una sola vez (con filas ya no hace nada): cada paso
            // de IA pasa a ser un registro con su coste y, si los guardo, sus tokens. OutputData
            // es texto, no jsonb: se lee con expresiones regulares y un JSON roto no lo tumba.
            RunSafe(ctx, @"
                INSERT INTO ""AiUsageRecords"" (""Id"", ""CreatedAt"", ""Provider"", ""ModelName"", ""Kind"", ""Source"",
                    ""ApiKeyId"", ""ProjectId"", ""ExecutionId"", ""Success"", ""InputTokens"", ""OutputTokens"",
                    ""CachedInputTokens"", ""Cost"")
                SELECT s.""Id"", s.""CreatedAt"", m.""ProviderType"", m.""ModelName"", m.""ModuleType"", 'Pipeline',
                    m.""ApiKeyId"", pm.""ProjectId"", s.""ExecutionId"", s.""Status"" <> 'Failed',
                    COALESCE(substring(s.""OutputData"" from '""inputTokens"":\s*([0-9]+)')::bigint, 0),
                    COALESCE(substring(s.""OutputData"" from '""outputTokens"":\s*([0-9]+)')::bigint, 0),
                    COALESCE(substring(s.""OutputData"" from '""cachedInputTokens"":\s*([0-9]+)')::bigint, 0),
                    s.""EstimatedCost""
                FROM ""StepExecutions"" s
                JOIN ""ProjectModules"" pm ON pm.""Id"" = s.""ProjectModuleId""
                JOIN ""AiModules"" m ON m.""Id"" = pm.""AiModuleId""
                WHERE m.""ApiKeyId"" IS NOT NULL
                  AND (s.""EstimatedCost"" > 0 OR s.""OutputData"" LIKE '%""inputTokens"":%')
                  AND NOT EXISTS (SELECT 1 FROM ""AiUsageRecords"")
                ON CONFLICT DO NOTHING", log);
        }

        private static void RunSafe(UserDbContext ctx, string sql, ILogger? log = null)
        {
            try { ctx.Database.ExecuteSqlRaw(sql); }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "ApplyPendingColumns failed: {Sql}",
                    sql.Length > 80 ? sql[..80] : sql);
            }
        }
    }
}
