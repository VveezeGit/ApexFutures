using System.Globalization;

namespace ApexFutures.Quant;

public static class Timeframes
{
    public const string DefaultPair = "1h + 15m";
    public static readonly string[] AllowedPairs = { "15m + 5m", "1h + 15m" };

    private static readonly int[] AllowedBybitMinutes = { 1, 3, 5, 15, 30, 60 };

    public static bool IsUltraScalp(string pair) => Duration(Split(pair).Lower) <= TimeSpan.FromMinutes(1);

    public static bool IsAllowed(string pair)
    {
        try
        {
            var (h, l) = Split(pair);
            foreach (var p in AllowedPairs)
            {
                var (ah, al) = Split(p);
                if (ah == h && al == l) return true;
            }
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static (string Higher, string Lower) Split(string pair)
    {
        var parts = pair.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            throw new ArgumentException($"Неверная связка таймфреймов: {pair}");
        return (parts[0], parts[1]);
    }

    public static TimeSpan Duration(string tf)
    {
        var (n, u) = Parse(tf);
        return u switch
        {
            'm' => TimeSpan.FromMinutes(n),
            'h' => TimeSpan.FromHours(n),
            _ => throw new ArgumentException($"Таймфреймы старше 1h отключены: {tf}")
        };
    }

    public static string ToBybit(string tf)
    {
        var (n, u) = Parse(tf);
        var minutes = u switch
        {
            'm' => n,
            'h' => n * 60,
            _ => throw new ArgumentException($"Таймфреймы старше 1h отключены: {tf}")
        };

        if (Array.IndexOf(AllowedBybitMinutes, minutes) < 0)
            throw new ArgumentException($"Интервал {tf} не принимается Bybit (в пределах 1h). Допустимо: {string.Join(", ", AllowedBybitMinutes)} мин.");

        return minutes.ToString(CultureInfo.InvariantCulture);
    }

    private static (int N, char Unit) Parse(string tf)
    {
        tf = tf.Trim().ToLowerInvariant();
        if (tf.Length < 2 || !int.TryParse(tf[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
            throw new ArgumentException($"Неверный таймфрейм: {tf}");

        var unit = tf[^1];
        if (unit is not ('m' or 'h'))
            throw new ArgumentException($"Поддерживаются только минутные и часовые ТФ: {tf}");

        return (n, unit);
    }
}
