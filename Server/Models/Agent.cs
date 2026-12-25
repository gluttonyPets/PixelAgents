namespace Server.Models
{
    /// <summary>
    /// Agente: capa por encima de los pipelines. Tiene unas indicaciones (rol, tareas,
    /// responsabilidades), un conjunto de skills (pipelines que puede lanzar con un prompt),
    /// un bot de Telegram propio para hablar con el usuario y una frecuencia con la que se
    /// despierta a trabajar solo. Ver docs/AGENTES.md.
    /// </summary>
    public class Agent
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = default!;

        // ── Indicaciones ──
        /// <summary>"Quiero que actues como...": el papel que interpreta el agente.</summary>
        public string? Role { get; set; }
        /// <summary>"Cuales son tus tareas": lo que hace cuando se despierta o se le pide.</summary>
        public string? Tasks { get; set; }
        /// <summary>"De que te responsabilizas": el resultado del que responde.</summary>
        public string? Responsibilities { get; set; }
        /// <summary>Indicaciones libres adicionales (tono, limites...).</summary>
        public string? ExtraInstructions { get; set; }

        // ── Cerebro ──
        /// <summary>Proveedor del modelo que razona (OpenAI, Anthropic, Google, xAI).
        /// null = el modelo por defecto de Configuracion &gt; Agentes.</summary>
        public string? ModelProvider { get; set; }
        public string? ModelName { get; set; }

        /// <summary>true = antes de lanzar una skill pide aprobacion por Telegram;
        /// false = la lanza sola y avisa de lo que ha hecho.</summary>
        public bool RequireApproval { get; set; }

        // ── Telegram: un bot por agente ──
        public Guid? MessagingConnectionId { get; set; }
        public MessagingConnection? MessagingConnection { get; set; }

        // ── Despertar ──
        public bool WakeEnabled { get; set; }
        /// <summary>Cron de 5 campos (p. ej. "0 9 * * *").</summary>
        public string? WakeCron { get; set; }
        public string TimeZone { get; set; } = "Europe/Madrid";
        public DateTime? NextWakeAt { get; set; }
        public DateTime? LastWakeAt { get; set; }

        /// <summary>Agente pausado: no se despierta ni responde por Telegram.</summary>
        public bool IsEnabled { get; set; } = true;

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public ICollection<AgentSkill> Skills { get; set; } = new List<AgentSkill>();
    }

    /// <summary>Skill asignada a un agente: un pipeline que puede lanzar, con un tope diario.</summary>
    public class AgentSkill
    {
        public Guid Id { get; set; }
        public Guid AgentId { get; set; }
        public Guid ProjectId { get; set; }

        /// <summary>Usos maximos por dia (en la zona horaria del agente). null = sin limite.</summary>
        public int? MaxRunsPerDay { get; set; }

        /// <summary>
        /// Valores de las variables del pipeline que el responsable ha dado al agente, como
        /// JSON {clave: valor}. Se reutilizan en cada uso para no volver a preguntarlos.
        /// </summary>
        public string? VariablesJson { get; set; }

        public DateTime CreatedAt { get; set; }

        public Agent Agent { get; set; } = null!;
        public Project Project { get; set; } = null!;
    }

    /// <summary>Cada vez que un agente decide usar una skill.</summary>
    public class AgentSkillRun
    {
        public Guid Id { get; set; }
        public Guid AgentId { get; set; }
        public Guid ProjectId { get; set; }
        public string? Prompt { get; set; }
        public string? VariablesJson { get; set; }
        /// <summary>Por que la usa, segun el propio agente.</summary>
        public string? Reason { get; set; }
        /// <summary>Ver <see cref="AgentRunStatus"/>.</summary>
        public string Status { get; set; } = AgentRunStatus.Running;
        public Guid? ExecutionId { get; set; }
        public string? Error { get; set; }
        /// <summary>true desde que se ejecuta hasta que el agente cuenta el resultado. Cubre
        /// las ejecuciones que se quedan en pausa y terminan mas tarde.</summary>
        public bool ReportPending { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
    }

    public static class AgentRunStatus
    {
        public const string PendingApproval = "PendingApproval";
        public const string Rejected = "Rejected";
        public const string Running = "Running";
        public const string Completed = "Completed";
        public const string Failed = "Failed";
        /// <summary>Rechazada por el sistema (sin cupo, skill no asignada...).</summary>
        public const string Blocked = "Blocked";

        /// <summary>Estados que consumen cupo diario. Una propuesta pendiente tambien lo
        /// reserva, para que el agente no proponga mas usos de los permitidos.</summary>
        public static readonly string[] CountsTowardsQuota = [PendingApproval, Running, Completed, Failed];
    }

    /// <summary>
    /// Cambio que el agente propone sobre un pipeline que tiene como skill: su programacion,
    /// su cola del planificador o sus ajustes. Nunca toca la estructura del pipeline y
    /// siempre espera la confirmacion del responsable. Ver docs/AGENTES.md.
    /// </summary>
    public class AgentChange
    {
        public Guid Id { get; set; }
        public Guid AgentId { get; set; }
        public Guid ProjectId { get; set; }
        /// <summary>Ver <see cref="AgentChangeTypes"/>.</summary>
        public string Type { get; set; } = default!;
        /// <summary>Datos del cambio tal como los propuso el agente (JSON).</summary>
        public string PayloadJson { get; set; } = "{}";
        /// <summary>Resumen legible del cambio, el que se ensena al pedir confirmacion.</summary>
        public string Summary { get; set; } = default!;
        public string? Reason { get; set; }
        /// <summary>Ver <see cref="AgentChangeStatus"/>.</summary>
        public string Status { get; set; } = AgentChangeStatus.Pending;
        public string? Error { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? ResolvedAt { get; set; }
    }

    public static class AgentChangeTypes
    {
        public const string ScheduleSet = "schedule_set";
        public const string ScheduleDelete = "schedule_delete";
        public const string PlannedAdd = "planned_add";
        public const string PlannedUpdate = "planned_update";
        public const string PlannedDelete = "planned_delete";
        public const string SettingsUpdate = "settings_update";

        public static readonly string[] All =
            [ScheduleSet, ScheduleDelete, PlannedAdd, PlannedUpdate, PlannedDelete, SettingsUpdate];
    }

    public static class AgentChangeStatus
    {
        public const string Pending = "Pending";
        public const string Applied = "Applied";
        public const string Rejected = "Rejected";
        /// <summary>Aprobado pero no se pudo aplicar (el pipeline cambio entretanto...).</summary>
        public const string Failed = "Failed";
    }

    /// <summary>Mensaje de la conversacion con el agente (Telegram o sistema).</summary>
    public class AgentMessage
    {
        public Guid Id { get; set; }
        public Guid AgentId { get; set; }
        /// <summary>"user", "agent" o "system" (despertares y resultados de skills).</summary>
        public string Role { get; set; } = default!;
        public string Content { get; set; } = default!;
        public DateTime CreatedAt { get; set; }
    }

    /// <summary>Ajuste clave/valor del tenant (p. ej. el modelo de las descripciones de skills).</summary>
    public class TenantSetting
    {
        public string Key { get; set; } = default!;
        public string? Value { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
