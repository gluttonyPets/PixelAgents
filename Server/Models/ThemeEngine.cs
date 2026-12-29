namespace Server.Models
{
    /// <summary>
    /// Motor de tematicas de un pipeline: otro pipeline que, cuando la cola del
    /// planificador se queda vacia, recibe una peticion y devuelve las siguientes
    /// tematicas en JSON (ver docs/MOTOR_TEMATICAS.md).
    /// </summary>
    public class ThemeEngine
    {
        /// <summary>Pipeline que consume las tematicas. Tiene como mucho un motor.</summary>
        public Guid ProjectId { get; set; }

        /// <summary>Pipeline que las aporta.</summary>
        public Guid EngineProjectId { get; set; }

        /// <summary>Tematicas que se piden cada vez.</summary>
        public int Count { get; set; } = 10;

        /// <summary>Indicaciones fijas del usuario que viajan en cada peticion.</summary>
        public string? Brief { get; set; }

        /// <summary>Pedir tematicas solo, en cuanto la cola se quede vacia.</summary>
        public bool AutoRefill { get; set; } = true;

        /// <summary>Antes de esta hora no se vuelve a pedir solo: frena los reintentos de un
        /// motor que falla. Null = se puede pedir ya.</summary>
        public DateTime? NextAttemptAt { get; set; }

        public DateTime? LastRunAt { get; set; }
        public int LastAddedCount { get; set; }

        /// <summary>Por que fallo la ultima peticion, o null si fue bien.</summary>
        public string? LastError { get; set; }

        /// <summary>Propuestas descartadas en la ultima peticion y su motivo, una por linea.</summary>
        public string? LastDiscarded { get; set; }

        public DateTime UpdatedAt { get; set; }
    }
}
