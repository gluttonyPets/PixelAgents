using System.Text.Json;

namespace Client.Models;

/// <summary>
/// Configuracion del modulo "Shopify": un unico modulo que ejecuta, en orden, la
/// lista de acciones que le llega por la entrada. Se guarda como JSON en
/// <c>AiModule.Configuration</c>; las claves coinciden con las que lee
/// <c>ShopifyModuleHandler</c> en el servidor. La credencial no es una API key:
/// es una conexion de Shopify (<see cref="ConnectionId"/>, o la del proyecto).
/// </summary>
public class ShopifyStoreConfig
{
    public const string ModuleType = "Shopify";
    public const string Provider = "Shopify";
    /// <summary>Unico "modelo" del modulo.</summary>
    public const string Model = "shopify-acciones";
    public const string InputPort = "input_data";
    /// <summary>Campo de primer nivel obligatorio en el formato de la conexion de entrada.</summary>
    public const string ActionsField = "acciones";

    public const string HelpText =
        "La entrada del modulo Shopify es una lista de acciones en JSON ({\"acciones\": [...]}). " +
        "La conexion tiene que llevar el Formato de Shopify, que se rellena solo con las acciones permitidas; " +
        "el modulo de Texto de delante recibe ademas las instrucciones de cada accion.";

    /// <summary>Conexion de Shopify elegida; vacio = la asignada al proyecto.</summary>
    public string ConnectionId { get; set; } = "";

    /// <summary>Acciones permitidas. null = sin decidir (el servidor deja las de lectura).</summary>
    public List<string>? Actions { get; set; }

    /// <summary>Sin esto, las acciones que cambian la tienda solo dicen lo que harian.</summary>
    public bool ApplyChanges { get; set; }

    /// <summary>"stop" (por defecto): un paso con error para el resto. "continue": se sigue.</summary>
    public string OnError { get; set; } = "stop";

    public string OutputFormat { get; set; } = "table";

    public static readonly (string Value, string Label)[] OutputFormatOptions =
    [
        ("table", "Informe legible (un apartado por accion)"),
        ("json", "JSON (para otro modulo)"),
    ];

    public static readonly (string Value, string Label)[] OnErrorOptions =
    [
        ("stop", "Parar: no se ejecutan las siguientes"),
        ("continue", "Seguir con las demas"),
    ];

    /// <summary>Nombre de cada grupo de acciones en el formulario.</summary>
    public static string GroupLabel(string group) => group switch
    {
        "lectura" => "Consultar la tienda",
        "escritura" => "Cambiar productos y descuentos",
        "blog" => "Blog",
        "avanzado" => "Avanzado",
        _ => group,
    };

    public bool Allows(string action) => Actions?.Contains(action) ?? false;

    public void Toggle(string action, bool allowed)
    {
        Actions ??= [];
        if (allowed && !Actions.Contains(action)) Actions.Add(action);
        else if (!allowed) Actions.Remove(action);
    }

    public string ToJson()
    {
        var map = new Dictionary<string, string>
        {
            ["outputFormat"] = OutputFormat,
            ["onError"] = OnError,
        };
        if (Actions is not null) map["acciones"] = string.Join(",", Actions);
        if (ApplyChanges) map["applyChanges"] = "true";
        if (!string.IsNullOrWhiteSpace(ConnectionId)) map["connectionId"] = ConnectionId.Trim();
        return JsonSerializer.Serialize(map);
    }

    public static ShopifyStoreConfig FromJson(string? json)
    {
        var cfg = new ShopifyStoreConfig();
        if (string.IsNullOrWhiteSpace(json)) return cfg;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return cfg;

            string? Read(string key) =>
                root.TryGetProperty(key, out var v)
                    ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()
                    : null;

            cfg.ConnectionId = Read("connectionId") ?? "";
            cfg.OutputFormat = Read("outputFormat") ?? cfg.OutputFormat;
            cfg.OnError = Read("onError") ?? cfg.OnError;
            cfg.ApplyChanges = Read("applyChanges")?.Trim().ToLowerInvariant() == "true";
            if (Read("acciones") is { } actions)
                cfg.Actions = actions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }
        catch (JsonException) { }

        return cfg;
    }

    /// <summary>Lee las acciones permitidas de la config del nodo y, si no las tiene, de la del modulo.</summary>
    public static List<string>? ActionsFrom(string? nodeConfig, string? moduleConfig) =>
        FromJson(nodeConfig).Actions ?? FromJson(moduleConfig).Actions;

    /// <summary>True si el formato es un objeto JSON con "acciones" en el primer nivel.</summary>
    public static bool HasActionsField(string? format)
    {
        if (string.IsNullOrWhiteSpace(format)) return false;
        try
        {
            using var doc = JsonDocument.Parse(format);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p => p.Name.Trim().Equals(ActionsField, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Error de validacion al crear el modulo, o null.</summary>
    public string? Validate() =>
        Actions is { Count: 0 } ? "Permite al menos una accion." : null;
}
