using ApexFutures.Models;

namespace ApexFutures.Quant;

/// <summary>
/// Режим "ZScore": возврат альта к BTC. Z-оценка логарифма отношения цен alt/BTC на окне 48 свечей младшего ТФ.
/// LONG при Z &lt;= -2.5 с разворотом, SHORT при Z &gt;= +2.5. Фильтры: |Z| &gt; 4.5 (возможны новости), ER BTC &gt; 0.65.
/// </summary>
public sealed partial class QuantScalpStrategy
{
    private const int ZWindow = 48;
    private const double ZEntry = 2.5;
    private const double ZMax = 4.5;

    private DetailedSignal? AnalyzeZScore(
        string symbol,
        ReadOnlySpan<Candle> ltf,
        ReadOnlySpan<Candle> btcLtf,
        OrderBookSnapshot? book,
        ScalpFilterSettings cfg,
        bool useMakerEntry)
    {
        if (btcLtf.IsEmpty || symbol.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase)) return null;
        if (ltf.Length < ZWindow + 2) return null;

        var hist = ltf;
        var curr = hist[^1];

        // Синхронизация по времени: отношение alt/BTC для последних ZWindow+1 свечей.
        Span<double> ratio = stackalloc double[ZWindow + 1];
        var j = btcLtf.Length - 1;
        for (var k = ZWindow; k >= 0; k--)
        {
            var alt = hist[hist.Length - 1 - (ZWindow - k)];
            while (j >= 0 && btcLtf[j].Timestamp > alt.Timestamp) j--;
            if (j < 0 || btcLtf[j].Timestamp != alt.Timestamp || btcLtf[j].Close <= 0 || alt.Close <= 0) return null;
            ratio[k] = Math.Log((double)(alt.Close / btcLtf[j].Close));
        }

        var zNow = ZScoreOf(ratio.Slice(1, ZWindow));
        var zPrev = ZScoreOf(ratio.Slice(0, ZWindow));
        if (double.IsNaN(zNow) || double.IsNaN(zPrev)) return null;
        if (Math.Abs(zNow) > ZMax) return null;
        if ((double)Efficiency(btcLtf, 20) > 0.65) return null;

        var rsi = Indicators.Rsi(hist, 14);
        var bull = zNow <= -ZEntry && zNow > zPrev && (curr.Close > curr.Open || rsi < 35m);
        var bear = zNow >= ZEntry && zNow < zPrev && (curr.Close < curr.Open || rsi > 65m);
        if (bull == bear) return null;

        var atr = Indicators.Atr(hist, 14);
        if (atr <= 0 || curr.Close <= 0) return null;

        var minStopDist = Math.Max(2.0m * atr, curr.Close * 0.015m);
        var roundTripFeePct = useMakerEntry
            ? (TradingCosts.MakerFee + TradingCosts.TakerFee)
            : (TradingCosts.TakerFee * 2m);
        if (minStopDist * cfg.RiskRewardRatio / curr.Close < roundTripFeePct * TradingCosts.MinTpFeeCoverage)
            return null;

        var reasons = new List<string> { bull ? "Z-Score Long" : "Z-Score Short", $"Z={zNow:F2}" };
        var score = 60;
        if (Math.Abs(zNow) >= 3.0) score += 6;
        if (bull ? rsi < 35m : rsi > 65m) { score += 4; reasons.Add($"RSI={rsi:F0}"); }

        var structSl = bull ? curr.Low - atr * 0.3m : curr.High + atr * 0.3m;
        var sig = BuildSignal(symbol, bull, curr.Close, structSl, minStopDist, atr, cfg, score, reasons);
        return sig is null ? null : new DetailedSignal(sig, "ZScore", false, false);
    }

    private static double ZScoreOf(ReadOnlySpan<double> w)
    {
        var n = w.Length;
        double mean = 0;
        for (var i = 0; i < n; i++) mean += w[i];
        mean /= n;
        double v = 0;
        for (var i = 0; i < n; i++) v += (w[i] - mean) * (w[i] - mean);
        var sd = Math.Sqrt(v / n);
        return sd > 0 ? (w[n - 1] - mean) / sd : double.NaN;
    }
}
