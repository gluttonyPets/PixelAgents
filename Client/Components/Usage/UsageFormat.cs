using System.Globalization;
using Client.Models;

namespace Client.Components.Usage;

/// <summary>Numeros de la pagina Uso, siempre con formato español sea cual sea el navegador.</summary>
public static class UsageFormat
{
    private static readonly NumberFormatInfo Es = new() { NumberGroupSeparator = ".", NumberDecimalSeparator = "," };

    /// <summary>Con mas decimales cuanto mas pequeño: muchas llamadas cuestan menos de un centimo.</summary>
    public static string Money(decimal value) => value switch
    {
        0m => "0 $",
        < 0.0001m => "<0,0001 $",
        < 0.1m => value.ToString("0.0000", Es) + " $",
        _ => value.ToString("#,0.00", Es) + " $",
    };

    public static string Number(long value) => value.ToString("#,0", Es);

    public static string Compact(decimal value) => value switch
    {
        >= 1_000_000m => (value / 1_000_000m).ToString("0.#", Es) + " M",
        >= 10_000m => (value / 1_000m).ToString("0.#", Es) + " K",
        _ => value.ToString("#,0", Es),
    };

    public static string Percent(decimal part, decimal total) =>
        total <= 0m ? "—" : (100m * part / total).ToString("0.#", Es) + " %";

    /// <summary>Lo consumido que no son tokens: imagenes, segundos de video, caracteres, busquedas.</summary>
    public static string OtherUnits(UsageTotals t)
    {
        var parts = new List<string>();
        if (t.Images > 0) parts.Add($"{Number(t.Images)} img");
        if (t.VideoSeconds > 0) parts.Add($"{Number((long)t.VideoSeconds)} s video");
        if (t.Characters > 0) parts.Add($"{Number(t.Characters)} caract.");
        if (t.WebSearches > 0) parts.Add($"{Number(t.WebSearches)} busq.");
        return parts.Count == 0 ? "—" : string.Join(" · ", parts);
    }
}
