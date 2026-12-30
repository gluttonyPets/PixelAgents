namespace Server.Models
{
    /// <summary>
    /// Una llamada a un proveedor de IA y lo que gasto. Sin claves foraneas a proposito: el
    /// gasto sigue contando aunque se borre el pipeline o la clave. Ver docs/USO_Y_COSTES.md.
    /// </summary>
    public class AiUsageRecord
    {
        public Guid Id { get; set; }
        public DateTime CreatedAt { get; set; }

        public string Provider { get; set; } = "";
        public string ModelName { get; set; } = "";

        /// <summary>Text, Image, Video, Audio...</summary>
        public string Kind { get; set; } = "";

        /// <summary>Quien hizo la llamada: uno de <see cref="AiUsageSource"/>.</summary>
        public string Source { get; set; } = "";

        public Guid? ApiKeyId { get; set; }
        public Guid? ProjectId { get; set; }
        public Guid? ExecutionId { get; set; }
        public bool Success { get; set; }

        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }

        /// <summary>Parte de <see cref="InputTokens"/> servida desde cache.</summary>
        public long CachedInputTokens { get; set; }

        public int Images { get; set; }

        /// <summary>Caracteres locutados (texto a voz).</summary>
        public long Characters { get; set; }

        public decimal VideoSeconds { get; set; }
        public int WebSearches { get; set; }

        /// <summary>Coste estimado en USD con la tarifa del catalogo.</summary>
        public decimal Cost { get; set; }
    }

    public static class AiUsageSource
    {
        public const string Pipeline = "Pipeline";
        public const string Planner = "Planificador";
        public const string PromptAssistant = "Asistente de prompts";
        public const string Learning = "Aprendizaje";
        public const string Agent = "Agentes";
        public const string VoicePreview = "Prueba de voz";
    }
}
