using System.Text.RegularExpressions;

namespace Client.Models;

/// <summary>
/// Parte la descripcion de una skill ("QUE HACE: ... ENTRADA: ... PASOS: ...") en el
/// resumen que se ve en la tarjeta y el resto, que se despliega.
/// </summary>
public static class SkillText
{
    private const int LongSummary = 180;

    public static (string? Summary, string? Details) Split(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return (null, null);
        var text = description.Trim();
        var parts = Regex.Split(text, @"\n\s*(?=\n|ENTRADA:)");
        var summary = Regex.Replace(parts[0], @"^QU[EÉ] HACE:\s*", "", RegexOptions.IgnoreCase).Trim();
        var details = text[parts[0].Length..].Trim();
        // La tarjeta recorta los resumenes largos: enteros solo se leen desplegando.
        if (summary.Length > LongSummary) details = text;
        return (summary, details.Length == 0 ? null : details);
    }
}
