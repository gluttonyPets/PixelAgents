using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Server.Services.ShopifyStore;

/// <summary>
/// Instrucciones del modulo Shopify para la IA del modulo que lo alimenta
/// (<c>Server/Assets/Shopify/instrucciones.md</c>, incrustado en el ensamblado) y
/// el "Formato de la conexion" que exige su entrada.
///
/// El .md tiene una introduccion y una seccion "## `id` — titulo" por accion. Al
/// modulo de delante solo se le mandan la introduccion y las secciones de las
/// acciones que el modulo Shopify tiene permitidas: asi la IA no propone lo que
/// no se va a poder ejecutar.
/// </summary>
public static class ShopifyInstructions
{
    public const string ResourceName = "Server.Assets.Shopify.instrucciones.md";
    /// <summary>Campo de primer nivel que tiene que tener el formato de la conexion de entrada.</summary>
    public const string ActionsField = "acciones";

    private static readonly Lazy<(string Intro, List<(string Id, string Text)> Sections)> Parsed = new(() => Split(Load()));

    /// <summary>Texto completo del .md.</summary>
    public static string Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Falta el recurso {ResourceName}.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    /// <summary>Ids de las acciones que tienen seccion en el .md (para los tests).</summary>
    public static IReadOnlyList<string> SectionIds => Parsed.Value.Sections.Select(s => s.Id).ToList();

    /// <summary>Introduccion + secciones de las acciones permitidas, en el orden del .md.</summary>
    public static string For(IReadOnlyCollection<string> allowed)
    {
        var (intro, sections) = Parsed.Value;
        var sb = new StringBuilder(intro.TrimEnd());
        sb.Append("\n\n## Acciones permitidas\n\nSolo puedes usar estas: ")
          .Append(allowed.Count == 0 ? "(ninguna)" : string.Join(", ", sections.Where(s => Contains(allowed, s.Id)).Select(s => $"`{s.Id}`")))
          .Append('.');
        foreach (var (id, text) in sections)
            if (Contains(allowed, id))
                sb.Append("\n\n").Append(text.TrimEnd());
        return sb.ToString();
    }

    /// <summary>
    /// "Formato de la conexion" para la entrada de un modulo Shopify con esas
    /// acciones permitidas. Se inyecta en el prompt del modulo de delante.
    /// </summary>
    public static string Format(IReadOnlyCollection<string> allowed)
    {
        var ids = ShopifyActions.All.Where(a => Contains(allowed, a.Id)).Select(a => a.Id).ToList();
        var format = new Dictionary<string, object>
        {
            [ActionsField] = new[]
            {
                new Dictionary<string, object>
                {
                    ["accion"] = ids.Count == 0 ? "(ninguna permitida)" : "una de: " + string.Join(", ", ids),
                    ["parametros"] = new Dictionary<string, string> { ["<parametro>"] = "<valor>, los de esa accion (ver instrucciones)" },
                },
            },
        };
        return JsonSerializer.Serialize(format, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>True si el formato es un objeto JSON con el campo "acciones" en el primer nivel.</summary>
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

    private static bool Contains(IReadOnlyCollection<string> allowed, string id) =>
        allowed.Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Parte el .md: todo lo anterior a la primera "## `id`" es la introduccion.</summary>
    internal static (string Intro, List<(string Id, string Text)> Sections) Split(string md)
    {
        var intro = new StringBuilder();
        var sections = new List<(string Id, StringBuilder Text)>();
        foreach (var line in md.Split('\n'))
        {
            if (line.StartsWith("## `") && line.IndexOf('`', 4) is var end and > 4)
                sections.Add((line[4..end], new StringBuilder()));
            if (sections.Count == 0) intro.Append(line).Append('\n');
            else sections[^1].Text.Append(line).Append('\n');
        }
        return (intro.ToString(), sections.Select(s => (s.Id, s.Text.ToString())).ToList());
    }
}
