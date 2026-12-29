namespace Client.Models;

/// <summary>Dias de la semana de una programacion semanal, en la notacion del cron (0 = domingo).</summary>
public static class WeeklyDays
{
    public static readonly IReadOnlyList<(int Day, string Name)> All =
    [
        (1, "Lunes"), (2, "Martes"), (3, "Miercoles"), (4, "Jueves"),
        (5, "Viernes"), (6, "Sabado"), (0, "Domingo"),
    ];

    public static string ToCron(IEnumerable<int> days) => string.Join(",", days.Order());

    /// <summary>
    /// Lee listas y rangos numericos ("1,3,6", "1-5"). Devuelve null si el campo usa otra
    /// notacion (MON, */2, 1#2...), que se edita como cron personalizado.
    /// </summary>
    public static HashSet<int>? Parse(string field)
    {
        var days = new HashSet<int>();
        foreach (var part in field.Split(','))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !TryDay(ends[0], out var from) || !TryDay(ends[^1], out var to) || from > to)
                return null;
            for (var d = from; d <= to; d++) days.Add(d % 7); // en cron, 7 tambien es domingo
        }
        return days;
    }

    private static bool TryDay(string text, out int day) =>
        int.TryParse(text, out day) && day is >= 0 and <= 7;
}
