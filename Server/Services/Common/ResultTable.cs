using System.Text;
using System.Text.Json;

namespace Server.Services;

/// <summary>
/// Resultado tabular de una operacion de un modulo de datos (Amazon Seller,
/// Shopify): columnas fijas por operacion, filas de texto y unas lineas de resumen
/// (totales, avisos). Se formatea igual para todas las operaciones, como tabla
/// legible para un modulo de Texto, JSON o CSV.
/// </summary>
public sealed class ResultTable
{
    public List<string> Columns { get; }
    public List<Dictionary<string, string>> Rows { get; } = [];
    public List<string> Summary { get; } = [];

    public ResultTable(params string[] columns) => Columns = [.. columns];

    public void Add(params (string Column, string? Value)[] values)
    {
        var row = new Dictionary<string, string>();
        foreach (var (column, value) in values)
            row[column] = value ?? "";
        Rows.Add(row);
    }

    public string Format(string format, string title) => format switch
    {
        "json" => FormatJson(title),
        "csv" => FormatCsv(),
        _ => FormatTable(title),
    };

    private string FormatTable(string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}");
        foreach (var line in Summary) sb.AppendLine(line);
        if (Summary.Count > 0) sb.AppendLine();

        if (Rows.Count == 0)
        {
            sb.AppendLine("(sin resultados)");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("| " + string.Join(" | ", Columns) + " |");
        sb.AppendLine("|" + string.Concat(Columns.Select(_ => "---|")));
        foreach (var row in Rows)
            sb.AppendLine("| " + string.Join(" | ", Columns.Select(c => Cell(row.GetValueOrDefault(c, "")))) + " |");
        return sb.ToString().TrimEnd();
    }

    private static string Cell(string value) =>
        value.Replace("|", "/").Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>La tabla como objeto serializable (titulo, numero de filas, resumen y filas).</summary>
    public Dictionary<string, object> ToPayload(string title) => new()
    {
        ["title"] = title,
        ["rowCount"] = Rows.Count,
        ["summary"] = Summary,
        ["rows"] = Rows.Select(r => Columns.ToDictionary(c => c, c => r.GetValueOrDefault(c, ""))).ToList(),
    };

    private string FormatJson(string title)
    {
        return JsonSerializer.Serialize(ToPayload(title), new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private string FormatCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Columns.Select(Csv)));
        foreach (var row in Rows)
            sb.AppendLine(string.Join(",", Columns.Select(c => Csv(row.GetValueOrDefault(c, "")))));
        return sb.ToString().TrimEnd();
    }

    private static string Csv(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
