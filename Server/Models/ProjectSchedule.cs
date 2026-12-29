namespace Server.Models
{
    public class ProjectSchedule
    {
        public Guid Id { get; set; }
        public Guid ProjectId { get; set; }
        public bool IsEnabled { get; set; } = true;

        /// <summary>Cron expression (e.g. "0 9 * * *" = every day at 09:00 UTC)</summary>
        public string CronExpression { get; set; } = default!;

        /// <summary>IANA timezone (e.g. "Europe/Madrid")</summary>
        public string TimeZone { get; set; } = "UTC";

        /// <summary>Optional input text sent to the pipeline on each scheduled run</summary>
        public string? UserInput { get; set; }

        /// <summary>Valores de las variables del pipeline para las ejecuciones
        /// programadas, como objeto JSON { "clave": "valor" }. Las variables sin
        /// valor aqui caen a su valor por defecto.</summary>
        public string? VariablesJson { get; set; }

        /// <summary>When true, a summary of previous executions is included to avoid repeating topics</summary>
        public bool UseHistory { get; set; } = true;

        /// <summary>When true, the scheduler consumes the next pending PlannedPrompt
        /// from the project queue and uses it as UserInput for that run.</summary>
        public bool UsePromptQueue { get; set; } = false;

        /// <summary>Con la cola de prompts activa: cada vez que la cola se queda sin
        /// ejecuciones pendientes, el planificador lee todas las ejecuciones pasadas y
        /// genera solo las siguientes tematicas, sin que nadie las escriba.</summary>
        public bool AutoPlanTopics { get; set; } = false;

        /// <summary>Ultima vez que la programacion lanzo de verdad una ejecucion.</summary>
        public DateTime? LastRunAt { get; set; }

        /// <summary>Ultima vez que tocaba ejecutar y no se llego a crear la ejecucion.</summary>
        public DateTime? LastSkippedAt { get; set; }

        /// <summary>Motivo, para el usuario, de <see cref="LastSkippedAt"/>.</summary>
        public string? LastSkipReason { get; set; }

        public DateTime? NextRunAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public Project Project { get; set; } = null!;
    }
}
