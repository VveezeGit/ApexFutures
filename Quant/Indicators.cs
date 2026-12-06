using ApexFutures.Models;

namespace ApexFutures.Quant;

public static class Indicators
{
    private static decimal TrueRange(in Candle cur, decimal prevClose) =>
        Math.Max(cur.High - cur.Low, Math.Max(Math.Abs(cur.High - prevClose), Math.Abs(cur.Low - prevClose)));

    public static decimal Atr(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length <= period) return 0;

        decimal sum = 0;
        for (var i = 1; i <= period; i++) sum += TrueRange(in c[i], c[i - 1].Close);

        var atr = sum / period;
        for (var i = period + 1; i < c.Length; i++)
            atr = (atr * (period - 1) + TrueRange(in c[i], c[i - 1].Close)) / period;
        return atr;
    }

    public static decimal Rsi(ReadOnlySpan<Candle> c, int period = 14)
    {
        if (c.Length <= period) return 50m;

        decimal avgGain = 0, avgLoss = 0;
        for (var i = 1; i <= period; i++)
        {
            var diff = c[i].Close - c[i - 1].Close;
            if (diff > 0) avgGain += diff;
            else avgLoss -= diff;
        }
        avgGain /= period;
        avgLoss /= period;

        for (var i = period + 1; i < c.Length; i++)
        {
            var diff = c[i].Close - c[i - 1].Close;
            var gain = diff > 0 ? diff : 0m;
            var loss = diff < 0 ? -diff : 0m;
            avgGain = (avgGain * (period - 1) + gain) / period;
            avgLoss = (avgLoss * (period - 1) + loss) / period;
        }

        if (avgGain == 0 && avgLoss == 0) return 50m;
        return avgLoss == 0 ? 100m : 100m - 100m / (1m + avgGain / avgLoss);
    }

}
