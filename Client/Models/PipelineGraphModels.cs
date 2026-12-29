using System.Text.Json.Serialization;

namespace Client.Models;

// ── Port data types (determines color and connection compatibility) ──
public static class PortDataType
{
    public const string Text = "text";
    public const string Image = "image";
    public const string Audio = "audio";
    public const string Video = "video";
    public const string File = "file";
    public const string Config = "config";
    public const string Scene = "scene";
    public const string Any = "any";

    public static string GetColor(string type) => type switch
    {
        Text => "#6c63ff",
        Image => "#4caf50",
        Audio => "#e91e63",
        Video => "#d81b60",
        File => "#888",
        Config => "#ffc107",
        Scene => "#ff7043",
        Any => "#e0e0e0",
        _ => "#e0e0e0"
    };

    public static string GetLabel(string type) => type switch
    {
        Text => "Texto",
        Image => "Imagen",
        Audio => "Audio",
        Video => "Video",
        File => "Archivo",
        Config => "Config",
        Scene => "Escena",
        Any => "Cualquiera",
        _ => type
    };

    public static bool AreCompatible(string output, string input)
    {
        // Any module can receive any input type: if it's an image it sends the image,
        // if it's text it sends the text, and a port can receive both simultaneously.
        return true;
    }
}

// ── Port definition ──
public class PortDefinition
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string DataType { get; set; } = PortDataType.Any;
    public bool IsInput { get; set; }
    public bool IsRequired { get; set; }
    /// <summary>When true, this input port accepts multiple connections (data is aggregated).
    /// Defaults to true for all input ports — every module can receive multiple inputs.</summary>
    public bool AllowMultiple { get; set; } = true;

    public PortDefinition() { }
    public PortDefinition(string id, string label, string dataType, bool isInput, bool isRequired = false, bool allowMultiple = true)
    {
        Id = id; Label = label; DataType = dataType; IsInput = isInput; IsRequired = isRequired; AllowMultiple = allowMultiple;
    }
}

// ── Template/scene field variable (used by Scene module fields) ──
public class TemplateVariable
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "text"; // "text", "file", or "scene"

    /// <summary>Sub-fields when Type is "scene". Each field defines a variable inside each scene instance.</summary>
    [JsonPropertyName("fields")]
    public List<SceneField>? Fields { get; set; }
}

public class SceneField
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("type")]
    public string Type { get; set; } = "text"; // "text" or "file"
}

// ── Graph persistence ──
public class PipelineGraph
{
    [JsonPropertyName("nodes")]
    public List<PipelineNodeState> Nodes { get; set; } = [];

    [JsonPropertyName("connections")]
    public List<PipelineConnection> Connections { get; set; } = [];
}

public class PipelineNodeState
{
    [JsonPropertyName("moduleId")]
    public Guid ModuleId { get; set; }

    [JsonPropertyName("x")]
    public double X { get; set; }

    [JsonPropertyName("y")]
    public double Y { get; set; }

    /// <summary>Extra config like sceneCount for multi-port modules</summary>
    [JsonPropertyName("nodeConfig")]
    public Dictionary<string, object>? NodeConfig { get; set; }
}

public class PipelineConnection
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    [JsonPropertyName("fromModuleId")]
    public Guid FromModuleId { get; set; }

    [JsonPropertyName("fromPort")]
    public string FromPort { get; set; } = "";

    [JsonPropertyName("toModuleId")]
    public Guid ToModuleId { get; set; }

    [JsonPropertyName("toPort")]
    public string ToPort { get; set; } = "";
}

// ── Module port registry ──
public static class ModulePortRegistry
{
    /// <summary>Salida del loop del orquestador (Server/Services/Ai/LoopFrames.cs).</summary>
    public const string LoopOutputPort = "output_loop";

    /// <param name="loopMode">Orquestador en modo loop: aparece la entrada Locucion,
    /// por la que llega la voz en off cuya duracion decide las vueltas (ver
    /// Server/Services/Ai/LoopPlanner.cs).</param>
    /// <param name="loopFrame">El orquestador loop tiene rectangulo: anade la salida
    /// del loop, que el editor dibuja en el rectangulo y no en el nodo.</param>
    public static List<PortDefinition> GetPorts(string moduleType, string providerType = "", int sceneCount = 0, List<OrchestratorOutputResponse>? orchestratorOutputs = null, List<TemplateVariable>? templateVars = null, string modelName = "", bool loopMode = false, bool loopFrame = false)
    {
        var ports = new List<PortDefinition>();

        switch (moduleType)
        {
            case "Text":
                ports.Add(new("input_prompt", "Prompt", PortDataType.Text, isInput: true));
                ports.Add(new("output_text", "Texto", PortDataType.Text, isInput: false));
                break;

            case "Image":
                ports.Add(new("input_prompt", "Prompt", PortDataType.Any, isInput: true));
                var imgCount = Math.Max(sceneCount, 1);
                if (imgCount == 1)
                {
                    ports.Add(new("output_image", "Imagen", PortDataType.Image, isInput: false));
                }
                else
                {
                    for (int i = 1; i <= imgCount; i++)
                        ports.Add(new($"output_image_{i}", $"Imagen {i}", PortDataType.Image, isInput: false));
                }
                break;

            case "Audio":
                ports.Add(new("input_text", "Texto", PortDataType.Text, isInput: true, isRequired: true));
                ports.Add(new("output_audio", "Audio", PortDataType.Audio, isInput: false));
                break;

            case "Video":
                // La imagen entra por su propio puerto y el movimiento por el de
                // prompt: son dos cosas distintas y mezclarlas en un puerto unico
                // obligaria al handler a adivinar cual es cual.
                ports.Add(new("input_image", "Imagen", PortDataType.Image, isInput: true, isRequired: true));
                ports.Add(new("input_prompt", "Movimiento", PortDataType.Text, isInput: true));
                ports.Add(new("output_video", "Video", PortDataType.Video, isInput: false));
                break;

            case "VideoAssembly":
                ports.Add(new("input_videos", "Clips", PortDataType.Video, isInput: true, isRequired: true));
                // La voz en off: si llega, es la pista del video y marca su duracion.
                ports.Add(new("input_audio", "Voz", PortDataType.Audio, isInput: true));
                ports.Add(new("output_video", "Video", PortDataType.Video, isInput: false));
                break;

            case "Transcription":
                ports.Add(new("input_audio", "Audio", PortDataType.Audio, isInput: true, isRequired: true));
                ports.Add(new("output_text", "Texto", PortDataType.Text, isInput: false));
                break;

            case "Subtitles":
                ports.Add(new("input_video", "Video", PortDataType.Video, isInput: true, isRequired: true));
                // El texto de la locucion: con el, los subtitulos salen con el texto
                // exacto (se alinea con el audio) en vez de transcribirlo.
                ports.Add(new("input_text", "Texto", PortDataType.Text, isInput: true));
                ports.Add(new("output_video", "Video", PortDataType.Video, isInput: false));
                break;

            case "Orchestrator":
                ports.Add(new("input_prompt", "Instrucciones", PortDataType.Text, isInput: true, isRequired: true));
                if (loopMode)
                {
                    // La voz en off (audio o video): su duracion decide cuantas vueltas
                    // da el loop. Si llega tambien su texto, dice que se oye en cada una.
                    ports.Add(new("input_narration", "Locucion", PortDataType.Any, isInput: true, isRequired: true));
                }
                if (orchestratorOutputs?.Count > 0)
                {
                    foreach (var o in orchestratorOutputs)
                        ports.Add(new(o.OutputKey, o.Label, o.DataType, isInput: false));
                }
                else
                {
                    ports.Add(new("output_plan", "Plan", PortDataType.Text, isInput: false));
                }
                if (loopMode && loopFrame)
                    ports.Add(new(LoopOutputPort, "Salida del loop", PortDataType.Any, isInput: false));
                break;

            case "Design":
                ports.Add(new("input_prompt", "Instrucciones", PortDataType.Text, isInput: true, isRequired: true));
                ports.Add(new("output_file", "Diseno", PortDataType.File, isInput: false));
                break;

            case "Interaction":
                // input_message acepta PortDataType.Any para soportar tanto texto como imagen
                // (fix: tipos incompatibles Imagen -> Texto al conectar modulo Image con Interaction)
                ports.Add(new("input_message", "Mensaje", PortDataType.Any, isInput: true));
                ports.Add(new("output_response", "Respuesta", PortDataType.Text, isInput: false));
                break;

            case "Checkpoint":
                var checkpointPorts = Math.Max(sceneCount, 1);
                for (int i = 1; i <= checkpointPorts; i++)
                {
                    ports.Add(new($"input_{i}", $"Entrada {i}", PortDataType.Any, isInput: true));
                    ports.Add(new($"output_{i}", $"Salida {i}", PortDataType.Any, isInput: false));
                }
                break;

            case "Conditional":
                // Una entrada y dos salidas: la rama que se ejecuta depende de
                // si la condicion escrita en el nodo se cumple o no.
                ports.Add(new("input", "Entrada", PortDataType.Any, isInput: true, isRequired: true));
                ports.Add(new("output_true", "Se cumple", PortDataType.Any, isInput: false));
                ports.Add(new("output_false", "No se cumple", PortDataType.Any, isInput: false));
                break;

            case "Coordinator":
                var coordInputs = Math.Max(sceneCount, 1);
                for (int i = 1; i <= coordInputs; i++)
                    ports.Add(new($"input_{i}", $"Entrada {i}", PortDataType.Any, isInput: true, allowMultiple: true));
                ports.Add(new("output_result", "Resultado", PortDataType.Text, isInput: false));
                break;

            case "Publish":
                ports.Add(new("input_content", "Contenido", PortDataType.Any, isInput: true, isRequired: true));
                ports.Add(new("input_caption", "Descripción", PortDataType.Text, isInput: true, isRequired: false));
                ports.Add(new("output_result", "Resultado", PortDataType.Text, isInput: false));
                break;

            case "ShopifyBlog":
                ports.Add(new("input_content", "Contenido", PortDataType.Any, isInput: true, isRequired: true));
                ports.Add(new("input_image", "Imagen destacada", PortDataType.Image, isInput: true, isRequired: false));
                ports.Add(new("output_result", "Resultado", PortDataType.Text, isInput: false));
                break;

            case "Embeddings":
                ports.Add(new("input_text", "Texto", PortDataType.Text, isInput: true, isRequired: true));
                ports.Add(new("output_embedding", "Embedding", PortDataType.File, isInput: false));
                break;

            case "FileUpload":
                ports.Add(new("output_file", "Archivo", PortDataType.Any, isInput: false));
                break;

            case "FileDirectory":
                // Solo salida: el modulo emite el indice del directorio, no los ficheros.
                ports.Add(new("output_index", "Indice", PortDataType.Text, isInput: false));
                break;

            case "Scene":
                // Dynamic input ports from configured scene fields
                if (templateVars is { Count: > 0 })
                {
                    foreach (var field in templateVars)
                    {
                        var dataType = field.Type == "file" ? PortDataType.File : PortDataType.Text;
                        ports.Add(new($"input_field_{field.Name}", field.Name, dataType, isInput: true, isRequired: false, allowMultiple: false));
                    }
                }
                ports.Add(new("output_scene", "Escena", PortDataType.Scene, isInput: false));
                break;

            case "StaticText":
                ports.Add(new("output_text", "Texto", PortDataType.Text, isInput: false));
                break;

            case "SearchConsole":
            case "SocialStats":
                // Fuentes de datos: no necesitan entrada, emiten su informe.
                ports.Add(new("output_text", "Datos", PortDataType.Text, isInput: false));
                break;

            case ShopifyStoreConfig.ModuleType:
                // Ejecuta la lista de acciones ({"acciones": [...]}) que le llega por la
                // entrada, normalmente de un modulo de Texto. La conexion tiene que llevar
                // el Formato de Shopify (ShopifyStoreConfig.HasActionsField).
                ports.Add(new(ShopifyStoreConfig.InputPort, "Acciones", PortDataType.Text, isInput: true, isRequired: true));
                ports.Add(new("output_text", "Datos", PortDataType.Text, isInput: false));
                break;

            case AmazonSellerConfig.ModuleType:
                // Fuente de datos de la SP-API. La entrada es opcional: segun la operacion
                // aporta ASINs, SKUs, IDs de pedido, palabras clave o el JSON de cambios de
                // un listing. Sin ella conectada el nodo arranca solo.
                ports.Add(new("input_data", "Entrada", PortDataType.Text, isInput: true, isRequired: false, allowMultiple: true));
                ports.Add(new("output_text", "Datos", PortDataType.Text, isInput: false));
                break;

            case "Start":
                ports.Add(new("output_prompt", "Prompt", PortDataType.Text, isInput: false));
                break;

            case "SubProject":
                // Un unico puerto de entrada (alimenta el Inicio del proyecto insertado)
                // y un unico puerto de salida (la salida terminal de ese proyecto).
                ports.Add(new("input", "Entrada", PortDataType.Any, isInput: true, isRequired: true, allowMultiple: true));
                ports.Add(new("output", "Salida", PortDataType.Any, isInput: false));
                break;

            default:
                ports.Add(new("input_data", "Entrada", PortDataType.Any, isInput: true));
                ports.Add(new("output_data", "Salida", PortDataType.Any, isInput: false));
                break;
        }

        return ports;
    }

    /// <summary>
    /// Modulos de duracion: los que producen ficheros con duracion (de momento
    /// audio y video). El editor los marca con un color propio porque son los que
    /// el orquestador loop mide y los que marcan su ritmo.
    /// </summary>
    public static bool IsDurationModule(string moduleType) =>
        moduleType is "Audio" or "Video" or "VideoAssembly";

    public static string GetModuleIcon(string moduleType) => moduleType switch
    {
        "Text" => "bi-chat-left-text",
        "Image" => "bi-image",
        "Audio" => "bi-volume-up",
        "Video" => "bi-camera-reels",
        "VideoAssembly" => "bi-film",
        "Transcription" => "bi-mic",
        "Subtitles" => "bi-badge-cc",
        "Orchestrator" => "bi-diagram-3",
        "Design" => "bi-palette",
        "Interaction" => "bi-chat-dots",
        "Publish" => "bi-send",
        "ShopifyBlog" => "bi-shop",
        "Embeddings" => "bi-grid-3x3",
        "Checkpoint" => "bi-check-circle",
        "Conditional" => "bi-signpost-split",
        "FileUpload" => "bi-paperclip",
        "FileDirectory" => "bi-folder2-open",
        "Scene" => "bi-layers",
        "StaticText" => "bi-fonts",
        "SearchConsole" => "bi-graph-up",
        "SocialStats" => "bi-bar-chart-line",
        AmazonSellerConfig.ModuleType => "bi-amazon",
        ShopifyStoreConfig.ModuleType => "bi-bag",
        "Start" => "bi-play-circle",
        "SubProject" => "bi-diagram-2",
        _ => "bi-gear"
    };

    // En un pipeline de tipo Trigger el modulo de entrada ("Start") se pinta como
    // Trigger: rayo y color propio, para distinguirlo a simple vista.
    public const string TriggerIcon = "bi-lightning-charge";
    public const string TriggerColor = "#f9a825";

    public static string GetNodeIcon(string moduleType, string? projectType) =>
        moduleType == "Start" && projectType == "Trigger" ? TriggerIcon : GetModuleIcon(moduleType);

    public static string GetNodeColor(string moduleType, string? projectType) =>
        moduleType == "Start" && projectType == "Trigger" ? TriggerColor : GetModuleColor(moduleType);

    public static string GetModuleColor(string moduleType) => moduleType switch
    {
        "Text" => "#6c63ff",
        "Image" => "#4caf50",
        "Audio" => "#e91e63",
        "Video" => "#d81b60",
        "VideoAssembly" => "#880e4f",
        "Transcription" => "#ad1457",
        "Subtitles" => "#f9a825",
        "Orchestrator" => "#7c4dff",
        "Design" => "#00bcd4",
        "Interaction" => "#26a69a",
        "Publish" => "#ab47bc",
        "ShopifyBlog" => "#95bf47",
        "Embeddings" => "#78909c",
        "Checkpoint" => "#f44336",
        "Conditional" => "#ff9800",
        "FileUpload" => "#607d8b",
        "FileDirectory" => "#8d6e63",
        "Scene" => "#ff7043",
        "StaticText" => "#5c6bc0",
        "SearchConsole" => "#4285f4",
        "SocialStats" => "#ec407a",
        AmazonSellerConfig.ModuleType => "#ff9900",
        ShopifyStoreConfig.ModuleType => "#95bf47",
        "Start" => "#43a047",
        "SubProject" => "#3f51b5",
        _ => "#888"
    };
}

// ── Active rules catalog ──

/// <summary>A rule entry shown in the inspector so the user knows what is
/// being injected into the prompt for a given module.</summary>
public class ActiveRule
{
    public string Id { get; set; } = "";
    /// <summary>Clave con la que se excepciona la regla para un modulo del catalogo
    /// ("text-format" o "tenant:GUID"). Null cuando no se puede quitar: el prompt de
    /// sistema es del propio modulo y el reparto multi-imagen describe lo que hace.</summary>
    public string? Key { get; set; }
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Full text of the rule as it is sent to the provider. Null when
    /// the rule body is dynamic or comes from the tenant DB.</summary>
    public string? Body { get; set; }
}

/// <summary>
/// Resolves which rules are active for a given module. Three sources:
///   - tenant rules from /api/rules (user-managed)
///   - built-in text formatting/brand/behavior rules (server-side
///     OutputSchemaHelper.GetTextContentRules, mirrored here as user-facing
///     summary)
///   - context-dependent rules (multi-image disaggregation, per-module
///     system prompt)
/// Keep the text summaries in sync with Server/Services/Ai/OutputSchema.cs.
/// </summary>
public static class ActiveRulesRegistry
{
    private static readonly HashSet<string> AiCallingModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "Text", "Coordinator", "Orchestrator", "Image",
        "Audio", "Transcription", "Design", "Embeddings",
    };

    private static readonly HashSet<string> TextPathModules = new(StringComparer.OrdinalIgnoreCase)
    {
        "Text", "Coordinator", "Orchestrator",
    };

    /// <summary>
    /// Reglas integradas en el producto: no viven en la BD del tenant, son
    /// constantes de compilacion que el servidor inyecta en el system prompt de
    /// todo modulo con salida de texto (espejo de
    /// Server/Services/Ai/OutputSchema.cs -> GetTextContentRules).
    ///
    /// Se exponen aqui para que las pinten tanto el inspector del pipeline como
    /// Configuracion -> Reglas: son las que el usuario ve "activas" en un modulo
    /// y no puede encontrar en el listado de reglas propias.
    /// </summary>
    public static IReadOnlyList<ActiveRule> BuiltInTextRules { get; } =
    [
        new ActiveRule
        {
            Id = "text-behavior",
            Key = "text-behavior",
            Category = "Comportamiento",
            Title = "Respuesta directa",
            Description = "No hace preguntas; decide y responde sin pedir aclaraciones.",
            Body = "- NUNCA hagas preguntas al usuario. Si hay varias opciones posibles, elige la mejor opcion tu mismo y da directamente la respuesta final.\n- Se concreto y directo. No pidas aclaraciones, no ofrezcas alternativas, no preguntes preferencias. Decide y responde.",
        },
        new ActiveRule
        {
            Id = "text-format",
            Key = "text-format",
            Category = "Formato",
            Title = "ASCII plano, sin markdown ni emojis",
            Description = "Sin emojis, ni formato markdown (**, #, listas), ni caracteres decorativos.",
            Body = "- NO uses emojis ni emoticonos de ningun tipo (ni unicode ni shortcodes).\n- NO uses formato markdown: nada de **, *, #, ##, ```, >, -, ni listas con vinetas.\n- NO uses caracteres especiales decorativos: flechas, bullets, guiones largos, comillas tipograficas, simbolos como estrella, circulo, rombo, triangulo, flecha, etc.\n- Usa solo texto plano ASCII basico: letras, numeros, puntuacion normal (. , ; : ! ? ' \").",
        },
        new ActiveRule
        {
            Id = "text-brands",
            Key = "text-brands",
            Category = "Marcas",
            Title = "Sin menciones de marcas",
            Description = "Nunca nombra marcas, empresas ni productos. Usa descripciones genericas.",
            Body = "- NUNCA menciones marcas, empresas, productos, servicios o nombres comerciales de ningun tipo. Esto incluye marcas de tecnologia, redes sociales, ropa, alimentacion, automocion, software, hardware, o cualquier otro sector.\n- Si necesitas referirte a un concepto asociado a una marca, usa una descripcion generica. Por ejemplo: en vez de \"Instagram\" di \"redes sociales\", en vez de \"iPhone\" di \"telefono movil\", en vez de \"Photoshop\" di \"editor de imagenes\".\n- No uses nombres de marcas ni siquiera como referencia, comparacion, ejemplo o metafora.",
        },
    ];

    /// <summary>Modulos a los que se aplican <see cref="BuiltInTextRules"/>, en
    /// el nombre que ve el usuario.</summary>
    public static string BuiltInTextRulesScope => "texto, coordinador y orquestador";

    /// <summary>Clave con la que se excepciona una regla propia del tenant. Tiene que
    /// dar lo mismo que BuiltInRules.TenantKey en el servidor.</summary>
    public static string TenantKey(Guid ruleId) => $"tenant:{ruleId}";

    public static bool IsBuiltInKey(string ruleKey) =>
        BuiltInTextRules.Any(r => string.Equals(r.Key, ruleKey, StringComparison.Ordinal));

    /// <summary>
    /// Si una regla puede llegar a un modulo de ese tipo. Sirve para no ofrecer como
    /// excepcion un modulo al que la regla no se le manda igualmente: las constantes
    /// solo viajan por el camino de texto, y las propias a todo modulo que llama a IA.
    /// </summary>
    public static bool RuleAppliesToModuleType(string ruleKey, string moduleType) =>
        IsBuiltInKey(ruleKey)
            ? TextPathModules.Contains(moduleType)
            : AiCallingModules.Contains(moduleType);

    /// <summary>Build the full list of rules that act on a module.</summary>
    /// <param name="suppressedKeys">Claves que este modulo del catalogo no recibe
    /// (sus excepciones). Las reglas con esa clave no se listan: el panel tiene que
    /// ensenar lo que de verdad se le manda al modelo.</param>
    public static List<ActiveRule> GetActiveRules(
        string moduleType,
        int sceneCount,
        string? systemPrompt,
        IReadOnlyList<RuleResponse>? tenantRules,
        IReadOnlyCollection<string>? suppressedKeys = null)
    {
        var rules = new List<ActiveRule>();

        var usesProvider = AiCallingModules.Contains(moduleType);
        var usesTextPath = TextPathModules.Contains(moduleType);

        // Tenant rules: injected as MandatoryRules on every provider call.
        if (usesProvider && tenantRules is { Count: > 0 })
        {
            foreach (var r in tenantRules.Where(r => r.IsActive).OrderBy(r => r.SortOrder))
            {
                rules.Add(new ActiveRule
                {
                    Id = $"tenant:{r.Id}",
                    Key = TenantKey(r.Id),
                    Category = "Reglas del proyecto",
                    Title = r.Title,
                    Description = "Regla propia del tenant (Configuracion -> Reglas) aplicada a todos los modulos con llamada a IA.",
                    Body = r.Content,
                });
            }
        }

        // Per-module system prompt override.
        if (usesProvider && !string.IsNullOrWhiteSpace(systemPrompt))
        {
            rules.Add(new ActiveRule
            {
                Id = "systemPrompt",
                Category = "Prompt de sistema",
                Title = "Prompt de sistema personalizado",
                Description = "Directiva configurada en este modulo; tiene prioridad sobre las reglas del proyecto.",
                Body = systemPrompt,
            });
        }

        // Text formatting / brand / behavior rules (OpenAI, Gemini, Grok, Anthropic).
        if (usesTextPath)
            rules.AddRange(BuiltInTextRules);

        // Multi-image disaggregation (Image module with n>1). No es una regla que
        // se mande al modelo de imagen: describe lo que hace el modulo, que reparte
        // el texto de entrada y lanza una llamada por parte. La instruccion que
        // pide los N prompts se inyecta en el modulo de texto anterior.
        if (string.Equals(moduleType, "Image", StringComparison.OrdinalIgnoreCase) && sceneCount > 1)
        {
            rules.Add(new ActiveRule
            {
                Id = "multi-image",
                Category = "Imagen",
                Title = $"Reparto multi-imagen ({sceneCount} imagenes)",
                Description = "Una llamada por imagen: el texto de entrada se reparte en partes y cada parte genera su imagen.",
                Body = $"Este modulo genera {sceneCount} imagenes con {sceneCount} llamadas independientes, no con una llamada de n={sceneCount} (para el proveedor, n son copias del mismo prompt y saldrian todas iguales).\n\nPara repartir busca en el texto de entrada las marcas ===IMAGEN 1===, ===IMAGEN 2===, ... : lo que hay antes de la primera marca se manda como contexto comun a todas las imagenes y cada bloque posterior se manda como prompt de su imagen.\n\nSi la conexion de entrada declara un contrato JSON (donde las marcas romperian el JSON), el reparto se hace por la lista del contrato: cada elemento de la lista es el prompt de una imagen y las claves sueltas que la acompanan son contexto comun.\n\nLas marcas o los elementos los escribe el modulo de texto conectado a la entrada, al que se le inyecta automaticamente la instruccion de planificar {sceneCount} prompts. Si el texto llega sin separar no hay reparto posible: se avisa en el log de la ejecucion y las {sceneCount} imagenes salen del mismo prompt.",
            });
        }

        if (suppressedKeys is { Count: > 0 })
            rules.RemoveAll(r => r.Key is not null && suppressedKeys.Contains(r.Key));

        return rules;
    }
}
