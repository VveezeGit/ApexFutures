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

    /// <summary>Выход по возврату: |Z| не выше этого значения. Единый для live и бэктеста.</summary>
    public const double ZExitBand = 0.2;
    /// <summary>Порог «мягкого» выхода по Z: за средней (−0.25), чтобы не резать профит до тейка (аудит v9).</summary>
    public const double ZSoftExit = -0.25;

    /// <summary>
    /// Уровень «срыва» связи с BTC. Должен лежать строго выше максимального входного |Z| (ZMax), иначе сделки с |Z| между
    /// порогом срыва и ZMax закрывались бы на следующей же свече. Раньше было ZMax − 0.3.
    /// </summary>
    public static double ZBreakLevel(decimal zMax) => (double)zMax + 0.5;

    /// <summary>
    /// Спред для последних count свечей альта, синхронизированных по времени с BTC.
    /// betaAdjust=false: ln(alt/BTC) (бета = 1). betaAdjust=true: ln(alt) − β·ln(BTC), где β — регрессия
    /// доходностей альта на доходности BTC в этом же окне (ограничена 0.3..2.5). Так из спреда убирается
    /// доля движения альта, которая объясняется самим BTC — стандартный подход парного арбитража.
    /// </summary>
    private static bool FillSpread(ReadOnlySpan<Candle> alt, ReadOnlySpan<Candle> btc, int count, bool betaAdjust, Span<double> spread)
        => FillSpread(alt, btc, count, betaAdjust, spread, null, out _);

    /// <summary>fixedBeta — β, зафиксированная при входе (не пересчитывается в открытой сделке, аудит v9 п.3).</summary>
    private static bool FillSpread(ReadOnlySpan<Candle> alt, ReadOnlySpan<Candle> btc, int count, bool betaAdjust, Span<double> spread, double? fixedBeta, out double betaUsed)
    {
        betaUsed = 1.0;
        if (btc.IsEmpty || alt.Length < count || count < 8) return false;
        Span<double> la = stackalloc double[count];
        Span<double> lb = stackalloc double[count];
        var j = btc.Length - 1;
        for (var k = count - 1; k >= 0; k--)
        {
            var a = alt[alt.Length - 1 - (count - 1 - k)];
            while (j >= 0 && btc[j].Timestamp > a.Timestamp) j--;
            if (j < 0 || btc[j].Timestamp != a.Timestamp || btc[j].Close <= 0 || a.Close <= 0) return false;
            la[k] = Math.Log((double)a.Close);
            lb[k] = Math.Log((double)btc[j].Close);
        }
        var beta = 1.0;
        if (betaAdjust && fixedBeta is { } fb) beta = fb;
        else if (betaAdjust)
        {
            double sxy = 0, sxx = 0;
            for (var i = 1; i < count; i++)
            {
                var x = lb[i] - lb[i - 1];
                var y = la[i] - la[i - 1];
                sxy += x * y;
                sxx += x * x;
            }
            if (sxx > 0) beta = Math.Clamp(sxy / sxx, 0.3, 2.5);
        }
        betaUsed = beta;
        for (var k = 0; k < count; k++) spread[k] = la[k] - beta * lb[k];
        return true;
    }

    public static bool TryGetCurrentZScore(ReadOnlySpan<Candle> ltf, ReadOnlySpan<Candle> btcLtf, out double zNow, int window = 48, bool betaAdjust = false, double? fixedBeta = null)
    {
        zNow = double.NaN;
        var zw = Math.Clamp(window, ZWindowMin, ZWindowMax);
        if (btcLtf.IsEmpty || ltf.Length < zw) return false;

        Span<double> ratio = stackalloc double[zw];
        if (!FillSpread(ltf, btcLtf, zw, betaAdjust, ratio, fixedBeta, out _)) return false;

        zNow = ZScoreOf(ratio);
        return !double.IsNaN(zNow);
    }

    /// <summary>Диагностика для бэктеста: |Z| и автокорреляция спреда на последних window свечах (те же формулы, что во входе).</summary>
    public static bool TryGetSignalDiagnostics(ReadOnlySpan<Candle> ltf, ReadOnlySpan<Candle> btcLtf, int window, bool betaAdjust, out double z, out double phi, out double revPct)
    {
        z = double.NaN; phi = double.NaN; revPct = double.NaN;
        var zw = Math.Clamp(window, ZWindowMin, ZWindowMax);
        if (btcLtf.IsEmpty || ltf.Length < zw) return false;
        Span<double> spread = stackalloc double[zw];
        if (!FillSpread(ltf, btcLtf, zw, betaAdjust, spread)) return false;
        z = ZScoreOf(spread);
        phi = Ar1(spread);
        revPct = (Math.Abs(z) - ZExitBand) * SdOf(spread[..(zw - 1)]);
        return !double.IsNaN(z);
    }

    private DetailedSignal? AnalyzeZScore(
        string symbol,
        ReadOnlySpan<Candle> ltf,
        ReadOnlySpan<Candle> btcLtf,
        OrderBookSnapshot? book,
        ScalpFilterSettings cfg,
        bool useMakerEntry,
        decimal? fundingRate = null)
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
        if (!FillSpread(hist, btcLtf, zw + 1, cfg.BetaAdjust, ratio, null, out var betaEntry)) return null;

        var zNow = ZScoreOf(ratio.Slice(1, zw));
        var zPrev = ZScoreOf(ratio.Slice(0, zw));
        if (double.IsNaN(zNow) || double.IsNaN(zPrev)) return null;
        if (Math.Abs(zNow) > zMax) return null;
        if ((double)Efficiency(btcLtf, 20) > 0.60) return null;

        // Фильтр режима 1: ряд отношения должен быть «возвращающимся к среднему».
        // phi — автокорреляция отклонений на 1 шаг: у случайного блуждания близка к 1, у возвращающегося ряда ниже.
        if (cfg.RegimeMaxPhi > 0m && Ar1(ratio.Slice(1, zw)) > (double)cfg.RegimeMaxPhi) return null;
        // Фильтр режима 2: сильный тренд BTC за ~2 часа (24 свечи) — возврат к среднему там ломается.
        if (cfg.BtcTrendMax > 0m && btcLtf.Length >= 25)
        {
            var trend = (btcLtf[^1].Close - btcLtf[^25].Close) / btcLtf[^25].Close;
            if (Math.Abs(trend) > cfg.BtcTrendMax) return null;
        }

        // Строгое подтверждение разворота: отскок Z-Score минимум на 0.08 (0.05 при глубоком отклонении) + закрытие свечи в сторону сделки выше середины
        var rsi = Indicators.Rsi(hist, 14);
        var zDelta = Math.Abs(zPrev - zNow);
                var bullCandle = curr.Close > curr.Open && curr.Close > (curr.High + curr.Low) / 2m;
        var bearCandle = curr.Close < curr.Open && curr.Close < (curr.High + curr.Low) / 2m;

        var deepPrev = Math.Abs(zPrev) >= zEntry + 0.3;
        var bullBounce = zDelta >= 0.08 || (deepPrev && zNow > zPrev && zDelta >= 0.05);
        var bearBounce = zDelta >= 0.08 || (deepPrev && zNow < zPrev && zDelta >= 0.05);
        var bull = zNow <= -(zEntry + (double)cfg.LongZExtra) && zNow > zPrev && bullBounce;
        var bear = zNow >= zEntry && zNow < zPrev && bearBounce;
        if (bull == bear) return null;
        if (cfg.ShortOnly && bull) return null;

        // Защита от импульса BTC за последние 3 свечи — теперь НАПРАВЛЕННАЯ. Mean reversion торгует против
        // момента BTC: лонг альта (низкий Z) возникает, когда BTC резко растёт — если импульс продолжится,
        // расхождение усилится и лонг будет ловлей падающего ножа. Поэтому лонг блокируется сильным РОСТОМ BTC,
        // шорт — сильным падением; экстремум (2× лимита) блокирует обе стороны (риск ликвидационного каскада).
        // Лимит масштабируется ATR% BTC: в бурный день фильтр слабеет вместе с рынком, а не против него.
        if (cfg.BtcMoveMax > 0m && btcLtf.Length >= 4 && btcLtf[^4].Close > 0)
        {
            var btcMove3 = (btcLtf[^1].Close - btcLtf[^4].Close) / btcLtf[^4].Close;
            var btcAtrPct = btcLtf.Length >= 15 && btcLtf[^1].Close > 0
                ? Indicators.Atr(btcLtf, 14) / btcLtf[^1].Close
                : 0m;
            var moveLimit = Math.Max(cfg.BtcMoveMax, 1.5m * btcAtrPct);
            var extreme = Math.Abs(btcMove3) > moveLimit * 2m;
            if (extreme || (bull && btcMove3 > moveLimit) || (bear && btcMove3 < -moveLimit)) return null;
        }

        var atr = Indicators.Atr(hist, 14);
        if (atr <= 0 || curr.Close <= 0) return null;
        // Отсечение мёртвого флэта (только 15m и старше): иначе комиссии съедают профит.
        if (cfg.MinAtrPct > 0m && hist.Length >= 2 && hist[^1].Timestamp - hist[^2].Timestamp >= TimeSpan.FromMinutes(15)
            && atr / curr.Close < cfg.MinAtrPct) return null;
        // Ожидаемый ход к среднему (в долях цены): (|Z| − порог выхода) × σ спреда. Сравнивается со стопом ниже.
        // σ — та же, что в знаменателе Z (окно без текущей свечи), иначе ход к среднему завышается ≈ на 14%.
        var revPct = (Math.Abs(zNow) - ZExitBand) * SdOf(ratio.Slice(1, zw - 1));

        // Для Mean Reversion ограничиваем RR до 1.2 (возврат к среднему), чтобы тейк был достижимым
        var zCfg = cfg with { RiskRewardRatio = Math.Min(cfg.RiskRewardRatio, cfg.ZRrCap > 0m ? cfg.ZRrCap : 1.2m) };

        var roundTripFeePct = useMakerEntry
            ? (TradingCosts.MakerFee + TradingCosts.TakerFee)
            : (TradingCosts.TakerFee * 2m);
        // Спред стакана — такие же реальные издержки, как комиссии: maker-вход стоит половину спреда
        // (исполнение на лимитной стороне), taker-вход и любой taker-выход — по половине за каждую ногу.
        if (book is { BestBid: > 0m, BestAsk: > 0m } && curr.Close > 0m && book.BestAsk >= book.BestBid)
        {
            var halfSpreadPct = (book.BestAsk - book.BestBid) / (2m * curr.Close);
            roundTripFeePct += useMakerEntry ? halfSpreadPct : 2m * halfSpreadPct;
        }
        var minPctFloor = Math.Max(0.008m, roundTripFeePct * 6m);
        var minStopDist = Math.Max(2.2m * atr, curr.Close * minPctFloor);
        if (minStopDist * zCfg.RiskRewardRatio / curr.Close < roundTripFeePct * TradingCosts.MinTpFeeCoverage)
            return null;

        // Фактический стоп (структурный, не уже минимального) считаем ДО проверки MinReversionToRisk.
        var structSl = bull ? curr.Low - atr * 0.6m : curr.High + atr * 0.6m;
        var actualStopDist = Math.Max(minStopDist, Math.Abs(curr.Close - structSl));
        if (cfg.MinReversionToRisk > 0m && revPct / (double)(actualStopDist / curr.Close) < (double)cfg.MinReversionToRisk) return null;

        var reasons = new List<string> { bull ? "Z-Score Long" : "Z-Score Short", $"Z={zNow:F2}" };
        // Скоринг (диапазон 60..87): без стакана (бэктест) максимум 82 — ранги A и S+ достижимы, SS только вживую при сильном стакане.
        //   |Z| >= 3.0: +6, |Z| >= 3.5: ещё +4 (экстремальное отклонение)
        //   RSI в зоне перепроданности/перекупленности: +4
        //   низкая автокорреляция спреда (phi < 0.80, ряд реально возвращается к среднему): +4
        //   всплеск объёма на свече разворота (>= 1.5x от среднего за 20 свечей): +4
        //   дисбаланс стакана в сторону сделки (>= BookBonusRatio): +5
        // Новая шкала (v1.7): база 55 (любой прошедший фильтры сигнал = B), ранги B>=55, A>=65, S+>=75, SS>=85. Вес дают факторы, реально связанные с
        // возвратом к среднему (глубина, скорость возврата phi, сила разворота, запас хода к стопу), а бинарные
        // подтверждения (объём, стакан, паттерны) ограничены суммарно +12, чтобы не раздувать ранг «шумом».
        var score = 55;
        var confirm = 0;
        var absZ = Math.Abs(zNow);
        // По бэктестам (94 дня) единственный устойчивый фактор — абсолютная глубина |Z|: <3.0 = -34.7R (t=-2.6),
        // 3.0–3.5 = +5.1R, >3.5 почти нулевой. Ранг на это опирается, а не на «глубину относительно порога».
        // После перехода на несмещённый Z (σ без текущей свечи) величины |Z| выросли ≈ на 15%: прежняя зона 3.0–3.5 теперь 3.5–4.5,
        // а прежняя убыточная <3.0 теперь <3.5. Полосы сдвинуты, иначе ранг поощрял убыточную зону.
        var depth = absZ >= 3.5 && absZ <= 4.5 ? 12 : absZ > 4.5 ? 6 : absZ >= 3.1 ? 3 : 0;
        if (depth > 0) { score += depth; reasons.Add($"Глубина +{depth}"); }
        var bounceStrength = zDelta >= 0.30 ? 6 : zDelta >= 0.18 ? 4 : zDelta >= 0.10 ? 2 : 0;
        if (bounceStrength > 0) { score += bounceStrength; reasons.Add($"Разворот Z {zDelta:F2}"); }
        var reversionToRisk = revPct / (double)(actualStopDist / curr.Close);
        var runway = reversionToRisk >= 1.5 ? 8 : reversionToRisk >= 1.0 ? 5 : reversionToRisk >= 0.7 ? 2 : 0;
        if (runway > 0) { score += runway; reasons.Add($"Запас {reversionToRisk:F1}R"); }
        else if (reversionToRisk < 0.6) { score -= 6; reasons.Add($"Мало хода {reversionToRisk:F2}R"); } // ход/стоп ≤0.59: -16.3R, t=-2.4
        if (cfg.UseRsi && (bull ? rsi < 35m : rsi > 65m)) { confirm += 4; reasons.Add($"RSI={rsi:F0}"); }

        var phi = Ar1(ratio.Slice(1, zw));
        var phiPts = phi < 0.60 ? 8 : phi < 0.80 ? 5 : phi < 0.90 ? 2 : 0;
        if (phiPts > 0) { score += phiPts; reasons.Add($"phi={phi:F2}"); }

        if (hist.Length >= 22)
        {
            decimal volSum = 0m;
            for (var k = hist.Length - 21; k < hist.Length - 1; k++) volSum += hist[k].Volume;
            var volAvg = volSum / 20m;
            if (volAvg > 0 && curr.Volume >= volAvg * 1.5m) { confirm += 4; reasons.Add("Vol x" + (curr.Volume / volAvg).ToString("F1")); }
        }

        if (book is not null)
        {
            var imb = book.ImbalanceRatio;
            var ratioNeed = cfg.BookBonusRatio > 1m ? cfg.BookBonusRatio : 1.25m;
            if (bull ? imb >= ratioNeed : imb > 0m && imb <= 1m / ratioNeed)
            {
                confirm += 5;
                reasons.Add($"Book {imb:F2}");
            }
        }

        // Свечной анализ (Нисон) + SMC-контекст на сигнальной (последней закрытой) свече:
        //   разворотный паттерн в сторону сделки: +3
        //   FVG (дисбаланс честной цены) в сторону сделки: +2
        //   снятие ликвидности (тень за экстремум 10 свечей с закрытием обратно): +2
        // Всё считается по закрытым свечам — look-ahead нет.
        var pattern = CandlePatterns.DetectReversal(hist, bull);
        var hasPattern = pattern != CandlePatterns.Kind.None;
        if (hasPattern) { confirm += 3; reasons.Add(CandlePatterns.Label(pattern)); }
        var hasFvg = bull ? CandlePatterns.BullishFvg(hist) : CandlePatterns.BearishFvg(hist);
        if (hasFvg) { confirm += 2; reasons.Add(bull ? "FVG↑" : "FVG↓"); }
        var hasSweep = bull ? CandlePatterns.SweepLow(hist) : CandlePatterns.SweepHigh(hist);
        if (hasSweep) { confirm += 2; reasons.Add(bull ? "Sweep Low" : "Sweep High"); }
        score += Math.Min(12, confirm);

        // Funding Rate Edge: попутный фандинг — бонус, встречный аномальный — штраф. Нет данных (бэктест) — скоринг без изменений.
        if (fundingRate is { } fr)
        {
            if (bull && fr <= -0.0003m) { score += 5; reasons.Add($"Fund {fr * 100m:F2}%"); }
            else if (!bull && fr >= 0.0005m) { score += 5; reasons.Add($"Fund +{fr * 100m:F2}%"); }
            if ((bull && fr >= 0.0008m) || (!bull && fr <= -0.0008m)) score -= 6;
        }

        var sig = BuildSignal(symbol, bull, curr.Close, structSl, minStopDist, atr, zCfg, score, reasons);
        if (sig is null) return null;
        if (cfg.BetaAdjust) sig = sig with { Beta = betaEntry };
        // PatternFamily попадает в отчёт бэктеста (секции «Паттерны» и «Контекст SMC»).
        var family = hasPattern ? "ZScore·" + CandlePatterns.Label(pattern) : "ZScore";
        return new DetailedSignal(sig, family, hasFvg, hasSweep);
    }

    private static double Ar1(ReadOnlySpan<double> w)
    {
        var n = w.Length;
        if (n < 8) return 0;
        double mean = 0;
        for (var i = 0; i < n; i++) mean += w[i];
        mean /= n;
        double num = 0, den = 0;
        for (var i = 0; i < n; i++)
        {
            var d = w[i] - mean;
            den += d * d;
            if (i > 0) num += d * (w[i - 1] - mean);
        }
        return den > 0 ? num / den : 0;
    }

    private static double SdOf(ReadOnlySpan<double> w)
    {
        var n = w.Length;
        if (n < 2) return 0;
        double mean = 0;
        for (var i = 0; i < n; i++) mean += w[i];
        mean /= n;
        double v = 0;
        for (var i = 0; i < n; i++) v += (w[i] - mean) * (w[i] - mean);
        return Math.Sqrt(v / n);
    }

    /// <summary>Несмещённый Z: среднее и σ считаются по окну БЕЗ текущей свечи (аудит v9, п.2).</summary>
    private static double ZScoreOf(ReadOnlySpan<double> w)
    {
        var n = w.Length;
        if (n < 4) return double.NaN;
        var m = n - 1;
        double mean = 0;
        for (var i = 0; i < m; i++) mean += w[i];
        mean /= m;
        double v = 0;
        for (var i = 0; i < m; i++) v += (w[i] - mean) * (w[i] - mean);
        var sd = Math.Sqrt(v / m);
        return sd > 0 ? (w[n - 1] - mean) / sd : double.NaN;
    }
}
