using Microsoft.EntityFrameworkCore;
using Server.Models;

namespace Server.Data
{
    public class UserDbContext : DbContext
    {
        public UserDbContext(DbContextOptions<UserDbContext> options) : base(options) { }

        public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
        public DbSet<AiModule> AiModules => Set<AiModule>();
        public DbSet<SocialConnection> SocialConnections => Set<SocialConnection>();
        public DbSet<MessagingConnection> MessagingConnections => Set<MessagingConnection>();
        public DbSet<ShopifyConnection> ShopifyConnections => Set<ShopifyConnection>();
        public DbSet<ProjectGroup> ProjectGroups => Set<ProjectGroup>();
        public DbSet<Agent> Agents => Set<Agent>();
        public DbSet<AgentSkill> AgentSkills => Set<AgentSkill>();
        public DbSet<AgentSkillRun> AgentSkillRuns => Set<AgentSkillRun>();
        public DbSet<AgentMessage> AgentMessages => Set<AgentMessage>();
        public DbSet<AgentChange> AgentChanges => Set<AgentChange>();
        public DbSet<TenantSetting> TenantSettings => Set<TenantSetting>();
        public DbSet<AiUsageRecord> AiUsageRecords => Set<AiUsageRecord>();
        public DbSet<ProviderAccountStatus> ProviderAccountStatuses => Set<ProviderAccountStatus>();
        public DbSet<Project> Projects => Set<Project>();
        public DbSet<ProjectVariable> ProjectVariables => Set<ProjectVariable>();
        public DbSet<ProjectModule> ProjectModules => Set<ProjectModule>();
        public DbSet<ProjectExecution> ProjectExecutions => Set<ProjectExecution>();
        public DbSet<StepExecution> StepExecutions => Set<StepExecution>();
        public DbSet<ExecutionFile> ExecutionFiles => Set<ExecutionFile>();
        public DbSet<ExecutionLog> ExecutionLogs => Set<ExecutionLog>();
        public DbSet<ProjectSchedule> ProjectSchedules => Set<ProjectSchedule>();
        public DbSet<ModuleFile> ModuleFiles => Set<ModuleFile>();
        public DbSet<ModuleConnection> ModuleConnections => Set<ModuleConnection>();
        public DbSet<OrchestratorOutput> OrchestratorOutputs => Set<OrchestratorOutput>();
        public DbSet<Rule> Rules => Set<Rule>();
        public DbSet<RuleException> RuleExceptions => Set<RuleException>();
        public DbSet<PlannedPrompt> PlannedPrompts => Set<PlannedPrompt>();
        public DbSet<PromptVersion> PromptVersions => Set<PromptVersion>();
        public DbSet<ExecutionFeedback> ExecutionFeedbacks => Set<ExecutionFeedback>();
        public DbSet<ProjectLearningDoc> ProjectLearningDocs => Set<ProjectLearningDoc>();
        public DbSet<LearningEntry> LearningEntries => Set<LearningEntry>();
        public DbSet<ModelCatalogSnapshot> ModelCatalogSnapshots => Set<ModelCatalogSnapshot>();
        public DbSet<ModelCatalogChange> ModelCatalogChanges => Set<ModelCatalogChange>();
        public DbSet<ModelScanRun> ModelScanRuns => Set<ModelScanRun>();
        public DbSet<ThemeEngine> ThemeEngines => Set<ThemeEngine>();
        public DbSet<ProjectTriggerState> ProjectTriggerStates => Set<ProjectTriggerState>();
        public DbSet<TriggerSeenItem> TriggerSeenItems => Set<TriggerSeenItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // ── ApiKey ──
            modelBuilder.Entity<ApiKey>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.ProviderType).IsRequired().HasMaxLength(100);
                e.Property(x => x.EncryptedKey).IsRequired();
            });

            // ── AiModule ──
            modelBuilder.Entity<AiModule>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Description).HasMaxLength(2000);
                e.Property(x => x.ProviderType).IsRequired().HasMaxLength(100);
                e.Property(x => x.ModuleType).IsRequired().HasMaxLength(100);
                e.Property(x => x.ModelName).IsRequired().HasMaxLength(200);
                e.Property(x => x.Configuration).HasColumnType("text");
                e.Property(x => x.IsEnabled).HasDefaultValue(true);

                e.HasOne(x => x.ApiKey)
                    .WithMany(k => k.AiModules)
                    .HasForeignKey(x => x.ApiKeyId)
                    .OnDelete(DeleteBehavior.SetNull);

                e.HasIndex(x => x.ProviderType);
                e.HasIndex(x => x.ModuleType);
            });

            // ── SocialConnection ──
            modelBuilder.Entity<SocialConnection>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Platform).IsRequired().HasMaxLength(50);
                e.Property(x => x.ApiKey).IsRequired();
                e.Property(x => x.ChannelId).IsRequired().HasMaxLength(200);
                e.Property(x => x.ChannelName).HasMaxLength(200);
                e.HasIndex(x => x.Platform);
            });

            // ── MessagingConnection ──
            modelBuilder.Entity<MessagingConnection>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Provider).IsRequired().HasMaxLength(50);
                e.Property(x => x.BotToken).IsRequired();
                e.Property(x => x.ChatId).IsRequired().HasMaxLength(200);
                e.HasIndex(x => x.Provider);
            });

            // ── ShopifyConnection ──
            modelBuilder.Entity<ShopifyConnection>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.ShopDomain).IsRequired().HasMaxLength(255);
                e.Property(x => x.ClientId).IsRequired().HasMaxLength(255);
                e.Property(x => x.ClientSecret).IsRequired();
            });

            // ── Triggers: estado del vigilante y elementos ya vistos ──
            modelBuilder.Entity<ProjectTriggerState>(e =>
            {
                e.HasKey(x => x.ProjectId);
                e.Property(x => x.ConfigKey).IsRequired().HasMaxLength(500);
                e.Property(x => x.LastError).HasColumnType("text");
                e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<TriggerSeenItem>(e =>
            {
                e.HasKey(x => new { x.ProjectId, x.ItemKey });
                e.Property(x => x.ItemKey).HasMaxLength(500);
                e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            });

            // ── ProjectGroup (el "Proyecto" de alto nivel que agrupa pipelines) ──
            modelBuilder.Entity<ProjectGroup>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Description).HasMaxLength(2000);
                e.Property(x => x.SortOrder).HasDefaultValue(0);
                e.HasIndex(x => x.SortOrder);
            });

            // ── Project ──
            modelBuilder.Entity<Project>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Description).HasMaxLength(2000);
                e.Property(x => x.Context).HasColumnType("text");
                e.Property(x => x.GraphLayout).HasColumnType("text");
                e.Property(x => x.ProjectType).IsRequired().HasMaxLength(50).HasDefaultValue("Normal");
                e.Property(x => x.TriggerType).HasMaxLength(100);
                e.Property(x => x.TriggerConfig).HasColumnType("text");
                e.Property(x => x.LearningEnabled).HasDefaultValue(true);
                e.Property(x => x.SkillDescription).HasColumnType("text");
                e.Property(x => x.SkillDescriptionHash).HasMaxLength(64);

                // La agrupacion es organizativa: borrar el proyecto deja sus pipelines
                // sin agrupar, nunca los borra.
                e.HasOne(x => x.ProjectGroup)
                    .WithMany(g => g.Projects)
                    .HasForeignKey(x => x.ProjectGroupId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasIndex(x => x.ProjectGroupId);
                // Todos los listados filtran por "activo": la papelera es la excepcion.
                e.HasIndex(x => x.DeletedAt);

                e.HasOne(x => x.InstagramConnection)
                    .WithMany()
                    .HasForeignKey(x => x.InstagramConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasOne(x => x.TikTokConnection)
                    .WithMany()
                    .HasForeignKey(x => x.TikTokConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasOne(x => x.PinterestConnection)
                    .WithMany()
                    .HasForeignKey(x => x.PinterestConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasOne(x => x.ThreadsConnection)
                    .WithMany()
                    .HasForeignKey(x => x.ThreadsConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasOne(x => x.TelegramConnection)
                    .WithMany()
                    .HasForeignKey(x => x.TelegramConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
                e.HasOne(x => x.ShopifyConnection)
                    .WithMany()
                    .HasForeignKey(x => x.ShopifyConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            // ── ProjectVariable ──
            modelBuilder.Entity<ProjectVariable>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Key).IsRequired().HasMaxLength(50);
                e.Property(x => x.Description).HasMaxLength(500);
                e.Property(x => x.Type).IsRequired().HasMaxLength(30)
                    .HasDefaultValue(ProjectVariableTypes.Text);
                e.Property(x => x.SortOrder).HasDefaultValue(0);

                e.HasOne(x => x.Project)
                    .WithMany(p => p.Variables)
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                // Una clave, una variable: dos filas con el mismo nombre harian
                // que el valor sustituido dependiese del orden de carga.
                e.HasIndex(x => new { x.ProjectId, x.Key }).IsUnique();
            });

            // ── ProjectModule ──
            modelBuilder.Entity<ProjectModule>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.StepName).HasMaxLength(200);
                e.Property(x => x.Configuration).HasColumnType("text");
                e.Property(x => x.IsActive).HasDefaultValue(true);
                e.Property(x => x.PosX).HasDefaultValue(0.0);
                e.Property(x => x.PosY).HasDefaultValue(0.0);

                e.HasOne(x => x.Project)
                    .WithMany(p => p.ProjectModules)
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasOne(x => x.AiModule)
                    .WithMany(m => m.ProjectModules)
                    .HasForeignKey(x => x.AiModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectId);
            });

            // ── ModuleConnection ──
            modelBuilder.Entity<ModuleConnection>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.FromPort).IsRequired().HasMaxLength(100);
                e.Property(x => x.ToPort).IsRequired().HasMaxLength(100);
                e.Property(x => x.Format).HasColumnType("text");

                e.HasOne(x => x.Project)
                    .WithMany()
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasOne(x => x.FromModule)
                    .WithMany(m => m.OutgoingConnections)
                    .HasForeignKey(x => x.FromModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasOne(x => x.ToModule)
                    .WithMany(m => m.IncomingConnections)
                    .HasForeignKey(x => x.ToModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectId);
                e.HasIndex(x => new { x.FromModuleId, x.FromPort });
                e.HasIndex(x => new { x.ToModuleId, x.ToPort });
            });

            // ── ProjectExecution ──
            modelBuilder.Entity<ProjectExecution>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Status).IsRequired().HasMaxLength(50);
                e.Property(x => x.WorkspacePath).IsRequired().HasMaxLength(500);

                e.HasOne(x => x.Project)
                    .WithMany(p => p.Executions)
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectId);
                e.Property(x => x.PausedAtModuleId);
                e.Property(x => x.PausedStepData).HasColumnType("text");
                e.Property(x => x.UserInput).HasColumnType("text");
                e.Property(x => x.VariablesJson).HasColumnType("text");
            });

            // ── StepExecution ──
            modelBuilder.Entity<StepExecution>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Status).IsRequired().HasMaxLength(50);
                e.Property(x => x.InputData).HasColumnType("text");
                e.Property(x => x.OutputData).HasColumnType("text");
                e.Property(x => x.ErrorMessage).HasColumnType("text");

                e.HasOne(x => x.Execution)
                    .WithMany(ex => ex.StepExecutions)
                    .HasForeignKey(x => x.ExecutionId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasOne(x => x.ProjectModule)
                    .WithMany(pm => pm.StepExecutions)
                    .HasForeignKey(x => x.ProjectModuleId)
                    .OnDelete(DeleteBehavior.Restrict);

                e.HasIndex(x => x.ExecutionId);
                e.HasIndex(x => new { x.ExecutionId, x.ProjectModuleId });
            });

            // ── ProjectSchedule ──
            modelBuilder.Entity<ProjectSchedule>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.CronExpression).IsRequired().HasMaxLength(100);
                e.Property(x => x.TimeZone).IsRequired().HasMaxLength(100).HasDefaultValue("UTC");
                e.Property(x => x.UserInput).HasColumnType("text");
                e.Property(x => x.VariablesJson).HasColumnType("text");
                e.Property(x => x.IsEnabled).HasDefaultValue(true);
                e.Property(x => x.UseHistory).HasDefaultValue(true);
                e.Property(x => x.UsePromptQueue).HasDefaultValue(false);
                e.Property(x => x.AutoPlanTopics).HasDefaultValue(false);
                e.Property(x => x.LastSkipReason).HasColumnType("text");

                e.HasOne(x => x.Project)
                    .WithMany()
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectId);
                e.HasIndex(x => new { x.IsEnabled, x.NextRunAt });
            });

            // ── ThemeEngine ──
            modelBuilder.Entity<ThemeEngine>(e =>
            {
                e.HasKey(x => x.ProjectId);
                e.Property(x => x.Brief).HasColumnType("text");
                e.Property(x => x.LastError).HasColumnType("text");
                e.Property(x => x.LastDiscarded).HasColumnType("text");
                e.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<Project>().WithMany().HasForeignKey(x => x.EngineProjectId).OnDelete(DeleteBehavior.Cascade);
            });

            // ── PlannedPrompt ──
            modelBuilder.Entity<PlannedPrompt>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Content).IsRequired().HasColumnType("text");
                e.Property(x => x.Topic).HasColumnType("text");
                e.Property(x => x.VariablesJson).HasColumnType("text");
                e.Property(x => x.Status).IsRequired().HasMaxLength(20).HasDefaultValue(PlannedPromptStatus.Pending);
                e.Property(x => x.OrderIndex).HasDefaultValue(0);

                e.HasOne(x => x.Project)
                    .WithMany()
                    .HasForeignKey(x => x.ProjectId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectId);
                e.HasIndex(x => new { x.ProjectId, x.Status, x.OrderIndex });
            });

            // ── ExecutionLog ──
            modelBuilder.Entity<ExecutionLog>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Level).IsRequired().HasMaxLength(20);
                e.Property(x => x.Message).IsRequired().HasColumnType("text");
                e.Property(x => x.ModuleName).HasMaxLength(200);

                e.HasOne(x => x.Execution)
                    .WithMany()
                    .HasForeignKey(x => x.ExecutionId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ExecutionId);
            });

            // ── ExecutionFile ──
            modelBuilder.Entity<ExecutionFile>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.FileName).IsRequired().HasMaxLength(500);
                e.Property(x => x.ContentType).IsRequired().HasMaxLength(100);
                e.Property(x => x.FilePath).IsRequired().HasMaxLength(1000);
                e.Property(x => x.Direction).IsRequired().HasMaxLength(20);

                e.HasOne(x => x.StepExecution)
                    .WithMany(s => s.Files)
                    .HasForeignKey(x => x.StepExecutionId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.StepExecutionId);
            });

            // ── OrchestratorOutput ──
            modelBuilder.Entity<OrchestratorOutput>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.OutputKey).IsRequired().HasMaxLength(100);
                e.Property(x => x.Label).IsRequired().HasMaxLength(500);
                e.Property(x => x.Prompt).IsRequired().HasColumnType("text");
                e.Property(x => x.DataType).IsRequired().HasMaxLength(50).HasDefaultValue("text");

                e.HasOne(x => x.ProjectModule)
                    .WithMany(pm => pm.OrchestratorOutputs)
                    .HasForeignKey(x => x.ProjectModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectModuleId);

                e.Ignore(x => x.TargetModuleId);
            });

            // ── Rule ──
            modelBuilder.Entity<Rule>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Title).IsRequired().HasMaxLength(200);
                e.Property(x => x.Content).IsRequired().HasColumnType("text");
                e.Property(x => x.IsActive).HasDefaultValue(true);
                e.HasIndex(x => new { x.IsActive, x.SortOrder });
            });

            // ── RuleException ──
            modelBuilder.Entity<RuleException>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.RuleKey).IsRequired().HasMaxLength(100);

                // Una excepcion por regla y modulo: pulsar dos veces la x no duplica.
                e.HasIndex(x => new { x.RuleKey, x.AiModuleId }).IsUnique();

                e.HasOne(x => x.AiModule)
                    .WithMany()
                    .HasForeignKey(x => x.AiModuleId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // ── PromptVersion ──
            modelBuilder.Entity<PromptVersion>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Field).IsRequired().HasMaxLength(50);
                e.Property(x => x.Content).HasColumnType("text");
                e.Property(x => x.Source).IsRequired().HasMaxLength(30).HasDefaultValue("edit");

                e.HasOne(x => x.AiModule)
                    .WithMany()
                    .HasForeignKey(x => x.AiModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => new { x.AiModuleId, x.Field, x.CreatedAt });
            });

            // ── ExecutionFeedback ──
            modelBuilder.Entity<ExecutionFeedback>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Rating).IsRequired().HasMaxLength(20).HasDefaultValue("negative");
                e.Property(x => x.Comment).HasColumnType("text");
                e.Property(x => x.Source).IsRequired().HasMaxLength(40).HasDefaultValue("telegram_abort");

                e.HasOne(x => x.Execution)
                    .WithMany()
                    .HasForeignKey(x => x.ExecutionId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ExecutionId);
            });

            // ── ProjectLearningDoc ──
            modelBuilder.Entity<ProjectLearningDoc>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Content).HasColumnType("text");
                e.Property(x => x.ActiveLearningsJson).HasColumnType("text");
                e.HasIndex(x => x.ProjectId).IsUnique();
            });

            // ── LearningEntry ──
            modelBuilder.Entity<LearningEntry>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.AnalystModel).HasMaxLength(200);
                e.Property(x => x.UserComment).HasColumnType("text");
                e.Property(x => x.AttributionsJson).HasColumnType("text");
                e.Property(x => x.ImageCritique).HasColumnType("text");
                e.Property(x => x.Conclusion).HasColumnType("text");
                e.Property(x => x.DocAction).IsRequired().HasMaxLength(40).HasDefaultValue("none");
                e.Property(x => x.DocChange).HasColumnType("text");
                e.Property(x => x.Status).IsRequired().HasMaxLength(20).HasDefaultValue("ok");
                e.Property(x => x.Error).HasColumnType("text");
                e.HasIndex(x => x.ProjectId);
                e.HasIndex(x => x.ExecutionId);
            });

            // ── Catalogo de modelos: foto, historico de cambios y ejecuciones ──
            modelBuilder.Entity<ModelCatalogSnapshot>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.ModelId).IsRequired().HasMaxLength(200);
                e.Property(x => x.Provider).IsRequired().HasMaxLength(100);
                e.Property(x => x.DisplayName).IsRequired().HasMaxLength(200);
                e.Property(x => x.Kind).IsRequired().HasMaxLength(20).HasDefaultValue("text");
                e.Property(x => x.AuxUnit).HasMaxLength(100);
                e.Property(x => x.LifecycleStatus).IsRequired().HasMaxLength(20).HasDefaultValue("active");
                e.Property(x => x.Source).IsRequired().HasMaxLength(20).HasDefaultValue("catalog");
                // Un modelo, una foto: el diff se hace buscando por id, y dos filas para
                // el mismo id harian que un cambio se detectase (o se perdiese) dos veces.
                e.HasIndex(x => x.ModelId).IsUnique();
            });

            modelBuilder.Entity<ModelCatalogChange>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.ModelId).IsRequired().HasMaxLength(200);
                e.Property(x => x.Provider).IsRequired().HasMaxLength(100);
                e.Property(x => x.ChangeType).IsRequired().HasMaxLength(40);
                e.Property(x => x.Field).HasMaxLength(60);
                e.Property(x => x.OldValue).HasMaxLength(200);
                e.Property(x => x.NewValue).HasMaxLength(200);
                e.Property(x => x.Note).HasColumnType("text");
                e.HasIndex(x => x.DetectedAt);
                e.HasIndex(x => x.ScanId);
            });

            modelBuilder.Entity<ModelScanRun>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Status).IsRequired().HasMaxLength(20).HasDefaultValue("ok");
                e.Property(x => x.Trigger).IsRequired().HasMaxLength(20).HasDefaultValue("manual");
                e.Property(x => x.ProvidersQueried).HasMaxLength(300);
                e.Property(x => x.Error).HasColumnType("text");
                e.HasIndex(x => x.StartedAt);
            });

            // ── Agentes ──
            modelBuilder.Entity<Agent>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name).IsRequired().HasMaxLength(200);
                e.Property(x => x.Role).HasColumnType("text");
                e.Property(x => x.Tasks).HasColumnType("text");
                e.Property(x => x.Responsibilities).HasColumnType("text");
                e.Property(x => x.ExtraInstructions).HasColumnType("text");
                e.Property(x => x.ModelProvider).HasMaxLength(50);
                e.Property(x => x.ModelName).HasMaxLength(200);
                e.Property(x => x.WakeCron).HasMaxLength(100);
                e.Property(x => x.TimeZone).IsRequired().HasMaxLength(100);
                // Borrar la conexion de Telegram deja al agente sin canal, no lo borra.
                e.HasOne(x => x.MessagingConnection)
                    .WithMany()
                    .HasForeignKey(x => x.MessagingConnectionId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<AgentSkill>(e =>
            {
                e.HasKey(x => x.Id);
                e.HasOne(x => x.Agent).WithMany(a => a.Skills)
                    .HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne(x => x.Project).WithMany()
                    .HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
                e.HasIndex(x => new { x.AgentId, x.ProjectId }).IsUnique();
            });

            modelBuilder.Entity<AgentSkillRun>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Prompt).HasColumnType("text");
                e.Property(x => x.VariablesJson).HasColumnType("text");
                e.Property(x => x.Reason).HasColumnType("text");
                e.Property(x => x.Status).IsRequired().HasMaxLength(50);
                e.Property(x => x.Error).HasColumnType("text");
                e.HasIndex(x => new { x.AgentId, x.CreatedAt });
            });

            modelBuilder.Entity<AgentChange>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Type).IsRequired().HasMaxLength(50);
                e.Property(x => x.PayloadJson).IsRequired().HasColumnType("text");
                e.Property(x => x.Summary).IsRequired().HasColumnType("text");
                e.Property(x => x.Reason).HasColumnType("text");
                e.Property(x => x.Status).IsRequired().HasMaxLength(50);
                e.Property(x => x.Error).HasColumnType("text");
                e.HasIndex(x => new { x.AgentId, x.CreatedAt });
            });

            modelBuilder.Entity<AgentMessage>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Role).IsRequired().HasMaxLength(20);
                e.Property(x => x.Content).IsRequired().HasColumnType("text");
                e.HasIndex(x => new { x.AgentId, x.CreatedAt });
            });

            modelBuilder.Entity<TenantSetting>(e =>
            {
                e.HasKey(x => x.Key);
                e.Property(x => x.Key).HasMaxLength(200);
                e.Property(x => x.Value).HasColumnType("text");
            });

            modelBuilder.Entity<AiUsageRecord>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).ValueGeneratedNever();
                e.Property(x => x.Provider).IsRequired().HasMaxLength(50);
                e.Property(x => x.ModelName).IsRequired().HasMaxLength(200);
                e.Property(x => x.Kind).IsRequired().HasMaxLength(50);
                e.Property(x => x.Source).IsRequired().HasMaxLength(50);
                e.HasIndex(x => x.CreatedAt);
            });

            modelBuilder.Entity<ProviderAccountStatus>(e =>
            {
                e.HasKey(x => x.SourceId);
                e.Property(x => x.SourceId).ValueGeneratedNever();
                e.Property(x => x.State).IsRequired().HasMaxLength(20);
                e.Property(x => x.Message).HasColumnType("text");
                e.Property(x => x.Unit).HasMaxLength(50);
                e.Property(x => x.Plan).HasMaxLength(100);
            });

            // ── ModuleFile ──
            modelBuilder.Entity<ModuleFile>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.FileName).IsRequired().HasMaxLength(500);
                e.Property(x => x.ContentType).IsRequired().HasMaxLength(100);
                e.Property(x => x.FilePath).IsRequired().HasMaxLength(1000);

                e.HasOne(x => x.ProjectModule)
                    .WithMany(m => m.Files)
                    .HasForeignKey(x => x.ProjectModuleId)
                    .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(x => x.ProjectModuleId);
            });
        }
    }
}
