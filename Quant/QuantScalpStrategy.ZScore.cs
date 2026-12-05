using ApexFutures.Models;

namespace ApexFutures.Quant;

/// <summary>
/// Режим "ZScore": возврат альта к BTC. Z-оценка логарифма отношения цен alt/BTC на окне 48 свечей младшего ТФ.
/// LONG при Z &lt;= -2.5 с разворотом и подтверждением свечи, SHORT при Z &gt;= +2.5.
/// </summary>
public sealed partial class QuantScalpStrategy
{
        public const int ZWindowMin = 24;
    public const int ZWindowMax = 60;

    public static bool TryGetCurrentZScore(ReadOnlySpan<Candle> ltf, ReadOnlySpan<Candle> btcLtf, out double zNow, int window = 48)
    {
        zNow = double.NaN;
        var zw = Math.Clamp(window, ZWindowMin, ZWindowMax);
        if (btcLtf.IsEmpty || ltf.Length < zw) return false;

        Span<double> ratio = stackalloc double[zw];
        var j = btcLtf.Length - 1;
        for (var k = zw - 1; k >= 0; k--)
        {
            var alt = ltf[ltf.Length - 1 - (zw - 1 - k)];
            while (j >= 0 && btcLtf[j].Timestamp > alt.Timestamp) j--;
            if (j < 0 || btcLtf[j].Timestamp != alt.Timestamp || btcLtf[j].Close <= 0 || alt.Close <= 0)
                return false;
            ratio[k] = Math.Log((double)(alt.Close / btcLtf[j].Close));
        }

        zNow = ZScoreOf(ratio);
        return !double.IsNaN(zNow);
    }

    private DetailedSignal? AnalyzeZScore(
        string symbol,
        ReadOnlySpan<Candle> ltf,
        ReadOnlySpan<Candle> btcLtf,
        OrderBookSnapshot? book,
        ScalpFilterSettings cfg,
        bool useMakerEntry)
    {
        if (btcLtf.IsEmpty || symbol.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase)) return null;
                var zw = Math.Clamp(cfg.ZWindow, ZWindowMin, ZWindowMax);
        var zEntry = (double)cfg.ZEntry;
        var zMax = (double)cfg.ZMax;
        if (ltf.Length < zw + 2) return null;

        var hist = ltf;
        var curr = hist[^1];

        // Синхронизация по времени: отношение alt/BTC для последних zw+1 свечей.
        Span<double> ratio = stackalloc double[zw + 1];
        var j = btcLtf.Length - 1;
        for (var k = zw; k >= 0; k--)
        {
            var alt = hist[hist.Length - 1 - (zw - k)];
            while (j >= 0 && btcLtf[j].Timestamp > alt.Timestamp) j--;
            if (j < 0 || btcLtf[j].Timestamp != alt.Timestamp || btcLtf[j].Close <= 0 || alt.Close <= 0) return null;
            ratio[k] = Math.Log((double)(alt.Close / btcLtf[j].Close));
        }

        var zNow = ZScoreOf(ratio.Slice(1, zw));
        var zPrev = ZScoreOf(ratio.Slice(0, zw));
        if (double.IsNaN(zNow) || double.IsNaN(zPrev)) return null;
        if (Math.Abs(zNow) > zMax) return null;
        if ((double)Efficiency(btcLtf, 20) > 0.60) return null;

        // Защита от резкого импульса BTC за последние 3 свечи (чтобы не ловить перелив ликвидности)
        if (btcLtf.Length >= 4)
        {
            var btcMove3 = (btcLtf[^1].Close - btcLtf[^4].Close) / btcLtf[^4].Close;
            if (Math.Abs(btcMove3) > cfg.BtcMoveMax) return null;
        }

        // Строгое подтверждение разворота: отскок Z-Score минимум на 0.15 + закрытие свечи в сторону сделки выше середины
        var rsi = Indicators.Rsi(hist, 14);
        var zBounce = Math.Abs(zPrev - zNow) >= 0.15;
        var bullCandle = curr.Close > curr.Open && curr.Close > (curr.High + curr.Low) / 2m;
        var bearCandle = curr.Close < curr.Open && curr.Close < (curr.High + curr.Low) / 2m;

        var bull = zNow <= -zEntry && zNow > zPrev && zBounce && bullCandle;
        var bear = zNow >= zEntry && zNow < zPrev && zBounce && bearCandle;
        if (bull == bear) return null;

        var atr = Indicators.Atr(hist, 14);
        if (atr <= 0 || curr.Close <= 0) return null;

        // Для Mean Reversion ограничиваем RR до 1.2 (возврат к среднему), чтобы тейк был достижимым
        var zCfg = cfg with { RiskRewardRatio = Math.Min(cfg.RiskRewardRatio, 1.2m) };

        var minStopDist = Math.Max(2.0m * atr, curr.Close * 0.015m);
        var roundTripFeePct = useMakerEntry
            ? (TradingCosts.MakerFee + TradingCosts.TakerFee)
            : (TradingCosts.TakerFee * 2m);
        if (minStopDist * zCfg.RiskRewardRatio / curr.Close < roundTripFeePct * TradingCosts.MinTpFeeCoverage)
            return null;

        var reasons = new List<string> { bull ? "Z-Score Long" : "Z-Score Short", $"Z={zNow:F2}" };
        var score = 60;
        if (Math.Abs(zNow) >= 3.0) score += 6;
        if (bull ? rsi < 35m : rsi > 65m) { score += 4; reasons.Add($"RSI={rsi:F0}"); }

        var structSl = bull ? curr.Low - atr * 0.3m : curr.High + atr * 0.3m;
        var sig = BuildSignal(symbol, bull, curr.Close, structSl, minStopDist, atr, zCfg, score, reasons);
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
