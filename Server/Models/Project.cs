namespace Server.Models
{
    public class Project
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = default!;
        public string? Description { get; set; }
        public string? Context { get; set; }
        public string? GraphLayout { get; set; }

        /// <summary>Proyecto fijado: se muestra primero en el listado de /projects.</summary>
        public bool IsPinned { get; set; }

        /// <summary>Proyecto de prueba: se agrupa en una seccion aparte al final de /projects
        /// para no mezclar los experimentos con los proyectos reales.</summary>
        public bool IsTestProject { get; set; }

        /// <summary>Proyecto (agrupacion organizativa) al que pertenece este pipeline.
        /// null = pipeline sin agrupar. Solo afecta a como se lista en /projects.</summary>
        public Guid? ProjectGroupId { get; set; }
        public ProjectGroup? ProjectGroup { get; set; }

        /// <summary>Momento en que el pipeline se movio a la papelera; null = activo.
        /// Un pipeline en la papelera no se lista, no se ejecuta y no se programa, pero
        /// se conserva intacto (modulos, conexiones, ejecuciones y archivos) hasta que
        /// el usuario lo restaure o lo elimine definitivamente. Nunca caduca solo.</summary>
        public DateTime? DeletedAt { get; set; }

        // ── Tipo de pipeline ──
        /// <summary>"Normal" (se lanza a mano o por programacion) o "Trigger" (lo lanza un
        /// evento externo). Ver <see cref="Server.Services.Triggers.ProjectTypes"/>.</summary>
        public string ProjectType { get; set; } = Server.Services.Triggers.ProjectTypes.Normal;
        /// <summary>Evento que dispara un pipeline de tipo Trigger ("DriveNewFile"...);
        /// null = aun sin elegir. Ver <see cref="Server.Services.Triggers.TriggerTypes"/>.</summary>
        public string? TriggerType { get; set; }
        /// <summary>Configuracion del trigger en JSON; su forma depende de TriggerType.</summary>
        public string? TriggerConfig { get; set; }

        // ── Aprendizaje: modelo "analista" que procesa el feedback de abortos ──
        /// <summary>Si está activo, cada abort con comentario dispara el analista de aprendizaje.
        /// Activado por defecto: sin configurar nada, el aprendizaje funciona con un modelo por defecto.</summary>
        public bool LearningEnabled { get; set; } = true;
        /// <summary>Proveedor del modelo analista (OpenAI, Anthropic, Google, xAI).</summary>
        public string? AnalystModelProvider { get; set; }
        /// <summary>Nombre del modelo analista (debe ser multimodal para analizar imágenes).</summary>
        public string? AnalystModelName { get; set; }

        // ── Conexiones asignadas (credenciales reutilizables definidas globalmente) ──
        public Guid? InstagramConnectionId { get; set; }
        public Guid? TikTokConnectionId { get; set; }
        public Guid? PinterestConnectionId { get; set; }
        public Guid? ThreadsConnectionId { get; set; }
        public Guid? TelegramConnectionId { get; set; }
        public Guid? ShopifyConnectionId { get; set; }

        public SocialConnection? InstagramConnection { get; set; }
        public SocialConnection? TikTokConnection { get; set; }
        public SocialConnection? PinterestConnection { get; set; }
        public SocialConnection? ThreadsConnection { get; set; }
        public MessagingConnection? TelegramConnection { get; set; }
        public ShopifyConnection? ShopifyConnection { get; set; }

        // ── Descripcion como skill de agente ──
        /// <summary>Descripcion exacta de lo que hace el pipeline, generada por un modelo
        /// barato. Es lo que leen los agentes para decidir si usarlo.</summary>
        public string? SkillDescription { get; set; }
        /// <summary>Huella del grafo con la que se genero la descripcion; si cambia, la
        /// descripcion esta desactualizada.</summary>
        public string? SkillDescriptionHash { get; set; }
        public DateTime? SkillDescriptionUpdatedAt { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public ICollection<ProjectVariable> Variables { get; set; } = new List<ProjectVariable>();
        public ICollection<ProjectModule> ProjectModules { get; set; } = new List<ProjectModule>();
        public ICollection<ProjectExecution> Executions { get; set; } = new List<ProjectExecution>();
    }
}
