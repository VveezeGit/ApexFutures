using ApexFutures.Models;

namespace ApexFutures.Quant;

public static class Indicators
{
    public static decimal Sma(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period)
            throw new ArgumentException($"Для SMA{period} нужно минимум {period} свечей.");
        decimal sum = 0;
        for (var i = 0; i < period; i++) sum += c[i].Close;
        return sum / period;
    }

    public static decimal Ema(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period)
            throw new ArgumentException($"Для EMA{period} нужно минимум {period} свечей.");

        var k = 2m / (period + 1);
        var ema = Sma(c[..period], period);
        for (var i = period; i < c.Length; i++)
            ema = (c[i].Close - ema) * k + ema;
        return ema;
    }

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

    public static decimal[] AtrSeries(ReadOnlySpan<Candle> c, int period)
    {
        var res = new decimal[c.Length];
        if (c.Length <= period) return res;

        decimal sum = 0;
        for (var i = 1; i <= period; i++) sum += TrueRange(in c[i], c[i - 1].Close);

        var atr = sum / period;
        res[period] = atr;
        for (var i = period + 1; i < c.Length; i++)
        {
            atr = (atr * (period - 1) + TrueRange(in c[i], c[i - 1].Close)) / period;
            res[i] = atr;
        }
        return res;
    }

    public static bool IsVolatilityOk(ReadOnlySpan<Candle> c, int period, int smaPeriod, out decimal atr)
    {
        atr = 0;
        if (c.Length < period + smaPeriod + 1) return false;

        var series = AtrSeries(c, period);
        atr = series[^1];

        decimal sum = 0;
        for (var i = series.Length - smaPeriod; i < series.Length; i++) sum += series[i];
        var sma = sum / smaPeriod;

        return atr > 0 && atr >= sma;
    }

    private static (decimal Tr, decimal Pdm, decimal Mdm) DirectionalMove(in Candle cur, in Candle prev)
    {
        var up = cur.High - prev.High;
        var down = prev.Low - cur.Low;
        var pdm = up > down && up > 0 ? up : 0m;
        var mdm = down > up && down > 0 ? down : 0m;
        return (TrueRange(in cur, prev.Close), pdm, mdm);
    }

    public static decimal Adx(ReadOnlySpan<Candle> c, int period = 14)
    {
        if (c.Length < period * 2 + 1) return 0m;

        decimal trS = 0, pdmS = 0, mdmS = 0;
        for (var i = 1; i <= period; i++)
        {
            var (tr, pdm, mdm) = DirectionalMove(in c[i], in c[i - 1]);
            trS += tr; pdmS += pdm; mdmS += mdm;
        }

        decimal adx = 0, dxSum = 0;
        var dxCount = 0;
        for (var i = period; i < c.Length; i++)
        {
            if (i > period)
            {
                var (tr, pdm, mdm) = DirectionalMove(in c[i], in c[i - 1]);
                trS = trS - trS / period + tr;
                pdmS = pdmS - pdmS / period + pdm;
                mdmS = mdmS - mdmS / period + mdm;
            }

            var pdi = trS > 0 ? 100m * pdmS / trS : 0m;
            var mdi = trS > 0 ? 100m * mdmS / trS : 0m;
            var diSum = pdi + mdi;
            var dx = diSum > 0 ? 100m * Math.Abs(pdi - mdi) / diSum : 0m;

            dxCount++;
            if (dxCount <= period)
            {
                dxSum += dx;
                if (dxCount == period) adx = dxSum / period;
            }
            else
            {
                adx = (adx * (period - 1) + dx) / period;
            }
        }
        return adx;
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

    public static (decimal PrevHist, decimal CurrHist, decimal MacdLine) Macd(ReadOnlySpan<Candle> c)
    {
        const int Fast = 12, Slow = 26, SignalPeriod = 9;
        if (c.Length < Slow + SignalPeriod + 1) return (0m, 0m, 0m);

        const decimal k12 = 2m / 13m;
        const decimal k26 = 2m / 27m;
        const decimal k9 = 2m / 10m;

        var ema12 = Sma(c[..Fast], Fast);
        for (var i = Fast; i < Slow; i++)
            ema12 = (c[i].Close - ema12) * k12 + ema12;
        var ema26 = Sma(c[..Slow], Slow);

        Span<decimal> first = stackalloc decimal[SignalPeriod];
        var macd = ema12 - ema26;
        first[0] = macd;
        for (var n = 1; n < SignalPeriod; n++)
        {
            var i = Slow - 1 + n;
            ema12 = (c[i].Close - ema12) * k12 + ema12;
            ema26 = (c[i].Close - ema26) * k26 + ema26;
            macd = ema12 - ema26;
            first[n] = macd;
        }

        decimal signal = 0;
        for (var n = 0; n < SignalPeriod; n++) signal += first[n];
        signal /= SignalPeriod;

        var prevHist = 0m;
        var currHist = macd - signal;
        for (var i = Slow + SignalPeriod - 1; i < c.Length; i++)
        {
            ema12 = (c[i].Close - ema12) * k12 + ema12;
            ema26 = (c[i].Close - ema26) * k26 + ema26;
            macd = ema12 - ema26;
            signal = (macd - signal) * k9 + signal;
            prevHist = currHist;
            currHist = macd - signal;
        }
        return (prevHist, currHist, macd);
    }

    public static int TrendVsEma(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period) return 0;
        var ema = Ema(c, period);
        var close = c[^1].Close;
        return close > ema ? 1 : close < ema ? -1 : 0;
    }
}
