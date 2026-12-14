using ApexFutures.Models;

namespace ApexFutures.Quant;

public enum SignalType { None, Buy, Sell }

public readonly record struct TradeSignal(
    SignalType Type, decimal EntryPrice, decimal StopLoss, decimal TakeProfit, string Reason, int Confidence,
    string Pattern = "", bool HasFvg = false, bool HasSweep = false);

/// <summary>Стратегия TradingCountBot: тренд EMA50/200 на старшем ТФ, FVG / снятие ликвидности и свечи Нисона.</summary>
public sealed partial class QuantScalpStrategy
{
    private const int FvgLookback = 20;

    public const int EmaFast = 50;
    public const int EmaSlow = 200;
    public const int AtrPeriod = 14;
    public const int AtrSmaPeriod = 20;
    public const decimal AtrStopBuffer = 0.5m;
    public const decimal MinStopPct = 0.004m;

    public const int PullbackEmaPeriod = 20;
    public const int PullbackMinCandles = 2;
    public const decimal MinEmaGapPct = 0.0025m;
    public static readonly bool TrendStrengthUseAdx = false;
    public const int AdxPeriod = 14;
    public const decimal AdxMin = 20m;
    public const decimal FvgMinAtrMult = 0.3m;
    public const decimal SweepMinAtrMult = 0.1m;

    public const decimal ScalpMinStopPct = 0.0025m;
    public const decimal ScalpMinEmaGapPct = 0.001m;

    public const int MinHtfCandles = 250;
    public const int HtfWindow = 500;
    public const int MinLtfCandles = 40;
    public const int LtfWindow = 60;

    public TradeSignal Analyze(ReadOnlySpan<Candle> candlesHigher, ReadOnlySpan<Candle> candlesLower, ScalpFilterSettings settings)
    {
        if (candlesHigher.Length < MinHtfCandles || candlesLower.Length < MinLtfCandles)
            return default;

        ref readonly Candle curr = ref candlesLower[^1];
        ref readonly Candle prev1 = ref candlesLower[^2];
        ref readonly Candle prev2 = ref candlesLower[^3];
        decimal rr = settings.RiskRewardRatio;

        // Час открытия сигнальной свечи — тот же, что в разбивке по сессиям.
        if (settings.SkipBadHours && curr.Timestamp.Hour < TradeFromHourUtc)
            return default;

        bool scalp = false;
        decimal minStopPct = scalp ? ScalpMinStopPct : MinStopPct;

        if (!IsVolatilityOk(candlesLower, AtrPeriod, AtrSmaPeriod, out decimal atr))
            return default;

        decimal ema50 = Ema(candlesHigher, EmaFast);
        decimal ema200 = Ema(candlesHigher, EmaSlow);
        bool uptrend = curr.Close > ema200 && ema50 > ema200;
        bool downtrend = curr.Close < ema200 && ema50 < ema200;
        // Тренд должен продолжаться: EMA50 растёт (для Short — падает) за последние 10 свечей старшего ТФ.
        if (settings.TrendSlope)
        {
            decimal ema50Before = Ema(candlesHigher[..^10], EmaFast);
            uptrend = uptrend && ema50 > ema50Before;
            downtrend = downtrend && ema50 < ema50Before;
        }
        if (!uptrend && !downtrend)
            return default;

        if (settings.UseTrendStrength && !IsTrendStrong(candlesHigher, ema50, ema200, scalp ? ScalpMinEmaGapPct : MinEmaGapPct))
            return default;

        decimal htfAtr = settings.UseSmcThresholds ? Atr(candlesHigher, AtrPeriod) : 0m;
        decimal minFvgGap = htfAtr * FvgMinAtrMult;
        decimal minSweepDepth = htfAtr * SweepMinAtrMult;

        if (uptrend)
        {
            var smc = GetBullishSmcContext(candlesHigher, curr.Low, curr.Close, settings, minFvgGap, minSweepDepth);
            if (smc.Context != null)
            {
                if (DetectBullishNisonPattern(in prev2, in prev1, in curr, settings) is { } pat)
                {
                    if (settings.UsePullback && !HasPullbackBefore(candlesLower, pat.Length, true))
                        return default;

                    decimal low = Math.Min(prev1.Low, curr.Low);
                    if (settings.StopBehindPattern && pat.Length == 3) low = Math.Min(low, prev2.Low);
                    decimal sl = low - AtrStopBuffer * atr;
                    decimal risk = curr.Close - sl;
                    decimal minRisk = curr.Close * minStopPct;
                    if (risk < minRisk) { risk = minRisk; sl = curr.Close - risk; }

                    int confidence = CalcConfidence(candlesLower, smc.Bonus, pat.Bonus);
                    if (MeetsMinRank(ToRank(confidence), settings.MinRank))
                    {
                        decimal tp = curr.Close + (risk * rr);
                        return new TradeSignal(SignalType.Buy, curr.Close, sl, tp, $"{smc.Context} + {pat.Name} (тренд ↑ EMA50/200)", confidence,
                            pat.Family, smc.Fvg, smc.Sweep);
                    }
                }
            }
        }
        else
        {
            var smc = GetBearishSmcContext(candlesHigher, curr.High, curr.Close, settings, minFvgGap, minSweepDepth);
            if (smc.Context != null)
            {
                if (DetectBearishNisonPattern(in prev2, in prev1, in curr, settings) is { } pat)
                {
                    if (settings.UsePullback && !HasPullbackBefore(candlesLower, pat.Length, false))
                        return default;

                    decimal high = Math.Max(prev1.High, curr.High);
                    if (settings.StopBehindPattern && pat.Length == 3) high = Math.Max(high, prev2.High);
                    decimal sl = high + AtrStopBuffer * atr;
                    decimal risk = sl - curr.Close;
                    decimal minRisk = curr.Close * minStopPct;
                    if (risk < minRisk) { risk = minRisk; sl = curr.Close + risk; }

                    int confidence = CalcConfidence(candlesLower, smc.Bonus, pat.Bonus);
                    if (MeetsMinRank(ToRank(confidence), settings.MinRank))
                    {
                        decimal tp = curr.Close - (risk * rr);
                        return new TradeSignal(SignalType.Sell, curr.Close, sl, tp, $"{smc.Context} + {pat.Name} (тренд ↓ EMA50/200)", confidence,
                            pat.Family, smc.Fvg, smc.Sweep);
                    }
                }
            }
        }

        return default;
    }

    private static bool IsTrendStrong(ReadOnlySpan<Candle> higher, decimal ema50, decimal ema200, decimal minGapPct)
    {
        if (TrendStrengthUseAdx)
            return Adx(higher, AdxPeriod) > AdxMin;
        return ema200 > 0 && Math.Abs(ema50 - ema200) / ema200 >= minGapPct;
    }

    private static bool HasPullbackBefore(ReadOnlySpan<Candle> lower, int patternLen, bool isLong)
    {
        int pre = lower.Length - 1 - patternLen;
        if (pre + 1 < PullbackEmaPeriod) return false;

        decimal ema20 = Ema(lower[..(pre + 1)], PullbackEmaPeriod);
        decimal preClose = lower[pre].Close;
        if (isLong ? preClose < ema20 : preClose > ema20)
            return true;

        int streak = 0;
        for (int k = pre; k >= 0 && streak < PullbackMinCandles; k--)
        {
            bool against = isLong ? lower[k].IsBearish : lower[k].IsBullish;
            if (!against) break;
            streak++;
        }
        return streak >= PullbackMinCandles;
    }

    private static int CalcConfidence(ReadOnlySpan<Candle> lower, int smcBonus, int patBonus)
    {
        int score = 40 + smcBonus + patBonus;

        if (lower.Length >= 10)
        {
            decimal sumVol = 0;
            int start = lower.Length - 10;
            for (int i = start; i < lower.Length - 1; i++) sumVol += lower[i].Volume;
            decimal avgVol = sumVol / 9m;
            if (avgVol > 0)
            {
                decimal ratio = lower[^1].Volume / avgVol;
                if (ratio > 1.2m) score += 15;
                if (ratio > 1.5m) score += 10;
            }
        }

        return Math.Clamp(score, 40, 95);
    }

    private (string? Context, int Bonus, bool Fvg, bool Sweep) GetBullishSmcContext(ReadOnlySpan<Candle> candles, decimal currentLow, decimal currentClose, ScalpFilterSettings settings, decimal minFvgGap, decimal minSweepDepth)
    {
        bool fvg = settings.UseFvg && IsPriceInBullishFvg(candles, currentLow, currentClose, minFvgGap);
        bool sweep = settings.UseLiquiditySweep && HasBullishLiquiditySweep(candles, minSweepDepth);

        if (fvg && sweep) return ("Bullish FVG + Sweep", 15, true, true);
        if (fvg) return ("Bullish FVG", 0, true, false);
        if (sweep) return ("Liquidity Sweep (Low)", 0, false, true);
        return (null, 0, false, false);
    }

    private (string? Context, int Bonus, bool Fvg, bool Sweep) GetBearishSmcContext(ReadOnlySpan<Candle> candles, decimal currentHigh, decimal currentClose, ScalpFilterSettings settings, decimal minFvgGap, decimal minSweepDepth)
    {
        bool fvg = settings.UseFvg && IsPriceInBearishFvg(candles, currentHigh, currentClose, minFvgGap);
        bool sweep = settings.UseLiquiditySweep && HasBearishLiquiditySweep(candles, minSweepDepth);

        if (fvg && sweep) return ("Bearish FVG + Sweep", 15, true, true);
        if (fvg) return ("Bearish FVG", 0, true, false);
        if (sweep) return ("Liquidity Sweep (High)", 0, false, true);
        return (null, 0, false, false);
    }

    private bool IsPriceInBullishFvg(ReadOnlySpan<Candle> candles, decimal currentLow, decimal currentClose, decimal minGap)
    {
        int minIndex = Math.Max(2, candles.Length - FvgLookback);
        for (int i = candles.Length - 1; i >= minIndex; i--)
        {
            ref readonly Candle c1 = ref candles[i - 2];
            ref readonly Candle c2 = ref candles[i - 1];
            ref readonly Candle c3 = ref candles[i];

            if (c2.IsBullish && c3.Low > c1.High && c3.Low - c1.High >= minGap)
            {
                bool filled = false;
                for (int k = i + 1; k < candles.Length; k++)
                {
                    if (candles[k].Close < c1.High) { filled = true; break; }
                }
                if (filled) continue;

                if (currentLow <= c3.Low && currentClose >= c1.High)
                    return true;
            }
        }
        return false;
    }

    private bool IsPriceInBearishFvg(ReadOnlySpan<Candle> candles, decimal currentHigh, decimal currentClose, decimal minGap)
    {
        int minIndex = Math.Max(2, candles.Length - FvgLookback);
        for (int i = candles.Length - 1; i >= minIndex; i--)
        {
            ref readonly Candle c1 = ref candles[i - 2];
            ref readonly Candle c2 = ref candles[i - 1];
            ref readonly Candle c3 = ref candles[i];

            if (c2.IsBearish && c3.High < c1.Low && c1.Low - c3.High >= minGap)
            {
                bool filled = false;
                for (int k = i + 1; k < candles.Length; k++)
                {
                    if (candles[k].Close > c1.Low) { filled = true; break; }
                }
                if (filled) continue;

                if (currentHigh >= c3.High && currentClose <= c1.Low)
                    return true;
            }
        }
        return false;
    }

    private bool HasBullishLiquiditySweep(ReadOnlySpan<Candle> candles, decimal minDepth)
    {
        if (candles.Length < 12) return false;
        ref readonly Candle last = ref candles[^1];
        decimal recentLow = decimal.MaxValue;

        for (int i = candles.Length - 11; i < candles.Length - 1; i++)
        {
            if (candles[i].Low < recentLow)
                recentLow = candles[i].Low;
        }

        return last.Low < recentLow && last.Close > recentLow && recentLow - last.Low >= minDepth;
    }

    private bool HasBearishLiquiditySweep(ReadOnlySpan<Candle> candles, decimal minDepth)
    {
        if (candles.Length < 12) return false;
        ref readonly Candle last = ref candles[^1];
        decimal recentHigh = decimal.MinValue;

        for (int i = candles.Length - 11; i < candles.Length - 1; i++)
        {
            if (candles[i].High > recentHigh)
                recentHigh = candles[i].High;
        }

        return last.High > recentHigh && last.Close < recentHigh && last.High - recentHigh >= minDepth;
    }

    private readonly record struct PatternHit(string Name, string Family, int Bonus, int Length);

    private PatternHit? DetectBullishNisonPattern(in Candle c1, in Candle c2, in Candle c3, ScalpFilterSettings settings)
    {
        if (settings.UseTriplePatterns)
        {
            if (IsMorningStar(in c1, in c2, in c3)) return new PatternHit("Morning Star (Утренняя звезда)", "Morning/Evening Star", 15, 3);
            if (IsThreeWhiteSoldiers(in c1, in c2, in c3)) return new PatternHit("Three White Soldiers (Три белых солдата)", "Three Soldiers/Crows", 15, 3);
        }

        if (settings.UseDoublePatterns)
        {
            if (IsBullishEngulfing(in c2, in c3)) return new PatternHit("Bullish Engulfing (Бычье поглощение)", "Engulfing", 10, 2);
            if (IsPiercingLine(in c2, in c3)) return new PatternHit("Piercing Line (Просвет в облаках)", "Piercing/Dark Cloud", 10, 2);
            if (IsBullishHarami(in c2, in c3)) return new PatternHit("Bullish Harami (Бычье харами)", "Harami", 10, 2);
            if (IsTweezersBottom(in c2, in c3)) return new PatternHit("Tweezers Bottom (Пинцет снизу)", "Tweezers", 10, 2);
        }

        if (settings.UseSinglePatterns)
        {
            // На дне рынка (после падения) формируются Молот, Перевернутый молот и Доджи-стрекоза
            if (settings.ConfirmSingle)
            {
                // Одиночная свеча сама по себе не сигнал: ждём, пока следующая закроется за её краем.
                if (!(c3.Close > c2.High)) return null;
                if (IsHammerShape(in c2)) return new PatternHit("Hammer (Молот)", "Hammer/Hanging Man", 0, 2);
                if (IsShootingStarShape(in c2)) return new PatternHit("Inverted Hammer (Перевернутый молот)", "Inverted Hammer/Shooting Star", 0, 2);
                if (IsDragonflyDoji(in c2)) return new PatternHit("Dragonfly Doji (Доджи-стрекоза)", "Doji", 0, 2);
                return null;
            }
            if (IsHammerShape(in c3)) return new PatternHit("Hammer (Молот)", "Hammer/Hanging Man", 0, 1);
            if (IsShootingStarShape(in c3)) return new PatternHit("Inverted Hammer (Перевернутый молот)", "Inverted Hammer/Shooting Star", 0, 1);
            if (IsDragonflyDoji(in c3)) return new PatternHit("Dragonfly Doji (Доджи-стрекоза)", "Doji", 0, 1);
        }

        return null;
    }

    private PatternHit? DetectBearishNisonPattern(in Candle c1, in Candle c2, in Candle c3, ScalpFilterSettings settings)
    {
        if (settings.UseTriplePatterns)
        {
            if (IsEveningStar(in c1, in c2, in c3)) return new PatternHit("Evening Star (Вечерняя звезда)", "Morning/Evening Star", 15, 3);
            if (IsThreeBlackCrows(in c1, in c2, in c3)) return new PatternHit("Three Black Crows (Три черные вороны)", "Three Soldiers/Crows", 15, 3);
        }
        if (settings.UseDoublePatterns)
        {
            if (IsBearishEngulfing(in c2, in c3)) return new PatternHit("Bearish Engulfing (Медвежье поглощение)", "Engulfing", 10, 2);
            if (IsDarkCloudCover(in c2, in c3)) return new PatternHit("Dark Cloud Cover (Завеса из темных облаков)", "Piercing/Dark Cloud", 10, 2);
            if (IsBearishHarami(in c2, in c3)) return new PatternHit("Bearish Harami (Медвежье харами)", "Harami", 10, 2);
            if (IsTweezersTop(in c2, in c3)) return new PatternHit("Tweezers Top (Пинцет сверху)", "Tweezers", 10, 2);
        }
        if (settings.UseSinglePatterns)
        {
            // На вершине рынка (после роста) формируются Падающая звезда, Повешенный и Доджи-надгробие
            if (settings.ConfirmSingle)
            {
                // Одиночная свеча сама по себе не сигнал: ждём, пока следующая закроется за её краем.
                if (!(c3.Close < c2.Low)) return null;
                if (IsShootingStarShape(in c2)) return new PatternHit("Shooting Star (Падающая звезда)", "Inverted Hammer/Shooting Star", 0, 2);
                if (IsHammerShape(in c2)) return new PatternHit("Hanging Man (Повешенный)", "Hammer/Hanging Man", 0, 2);
                if (IsGravestoneDoji(in c2)) return new PatternHit("Gravestone Doji (Доджи-надгробие)", "Doji", 0, 2);
                return null;
            }
            if (IsShootingStarShape(in c3)) return new PatternHit("Shooting Star (Падающая звезда)", "Inverted Hammer/Shooting Star", 0, 1);
            if (IsHammerShape(in c3)) return new PatternHit("Hanging Man (Повешенный)", "Hammer/Hanging Man", 0, 1);
            if (IsGravestoneDoji(in c3)) return new PatternHit("Gravestone Doji (Доджи-надгробие)", "Doji", 0, 1);
        }
        return null;
    }

    // Убраны дублирующиеся методы: форма свечи с длинной нижней тенью и длинной верхней тенью
    private bool IsHammerShape(in Candle c) =>
        c.TotalRange > 0 && !c.IsDoji && c.LowerShadow >= c.BodySize * 2m && c.UpperShadow <= c.TotalRange * 0.1m;

    private bool IsShootingStarShape(in Candle c) =>
        c.TotalRange > 0 && !c.IsDoji && c.UpperShadow >= c.BodySize * 2m && c.LowerShadow <= c.TotalRange * 0.1m;

    private bool IsDragonflyDoji(in Candle c) =>
        c.IsDoji && c.LowerShadow >= c.TotalRange * 0.7m && c.UpperShadow <= c.TotalRange * 0.1m;

    private bool IsGravestoneDoji(in Candle c) =>
        c.IsDoji && c.UpperShadow >= c.TotalRange * 0.7m && c.LowerShadow <= c.TotalRange * 0.1m;

    private bool IsBullishEngulfing(in Candle prev, in Candle curr) =>
        prev.IsBearish && curr.IsBullish && curr.Open <= prev.Close && curr.Close >= prev.Open;

    private bool IsBearishEngulfing(in Candle prev, in Candle curr) =>
        prev.IsBullish && curr.IsBearish && curr.Open >= prev.Close && curr.Close <= prev.Open;

    private bool IsPiercingLine(in Candle prev, in Candle curr)
    {
        if (!prev.IsBearish || !curr.IsBullish) return false;
        decimal prevMid = prev.Close + (prev.BodySize / 2m);
        return curr.Low < prev.Low && curr.Close > prevMid && curr.Close < prev.Open;
    }

    private bool IsDarkCloudCover(in Candle prev, in Candle curr)
    {
        if (!prev.IsBullish || !curr.IsBearish) return false;
        decimal prevMid = prev.Close - (prev.BodySize / 2m);
        return curr.High > prev.High && curr.Close < prevMid && curr.Close > prev.Open;
    }

    private bool IsBullishHarami(in Candle prev, in Candle curr) =>
        prev.IsBearish && curr.IsBullish && curr.Open > prev.Close && curr.Close < prev.Open && curr.BodySize < prev.BodySize * 0.5m;

    private bool IsBearishHarami(in Candle prev, in Candle curr) =>
        prev.IsBullish && curr.IsBearish && curr.Open < prev.Close && curr.Close > prev.Open && curr.BodySize < prev.BodySize * 0.5m;

    private bool IsTweezersBottom(in Candle prev, in Candle curr)
    {
        decimal tolerance = prev.Low * 0.0002m;
        return prev.IsBearish && curr.IsBullish && Math.Abs(prev.Low - curr.Low) <= tolerance;
    }

    private bool IsTweezersTop(in Candle prev, in Candle curr)
    {
        decimal tolerance = prev.High * 0.0002m;
        return prev.IsBullish && curr.IsBearish && Math.Abs(prev.High - curr.High) <= tolerance;
    }

    private bool IsMorningStar(in Candle first, in Candle second, in Candle third)
    {
        bool firstBearish = first.IsBearish && first.BodySize > first.TotalRange * 0.5m;
        bool secondSmall = second.BodySize < first.BodySize * 0.35m;
        decimal mid = first.Close + (first.BodySize / 2m);
        return firstBearish && secondSmall && third.IsBullish && third.Close > mid;
    }

    private bool IsEveningStar(in Candle first, in Candle second, in Candle third)
    {
        bool firstBullish = first.IsBullish && first.BodySize > first.TotalRange * 0.5m;
        bool secondSmall = second.BodySize < first.BodySize * 0.35m;
        decimal mid = first.Close - (first.BodySize / 2m);
        return firstBullish && secondSmall && third.IsBearish && third.Close < mid;
    }

    private bool IsThreeWhiteSoldiers(in Candle c1, in Candle c2, in Candle c3)
    {
        bool allBullish = c1.IsBullish && c2.IsBullish && c3.IsBullish;
        bool risingCloses = c2.Close > c1.Close && c3.Close > c2.Close;
        bool strongBodies = c1.UpperShadow < c1.BodySize * 0.25m &&
            c2.UpperShadow < c2.BodySize * 0.25m &&
            c3.UpperShadow < c3.BodySize * 0.25m;
        return allBullish && risingCloses && strongBodies;
    }

    private bool IsThreeBlackCrows(in Candle c1, in Candle c2, in Candle c3)
    {
        bool allBearish = c1.IsBearish && c2.IsBearish && c3.IsBearish;
        bool fallingCloses = c2.Close < c1.Close && c3.Close < c2.Close;
        bool strongBodies = c1.LowerShadow < c1.BodySize * 0.25m &&
            c2.LowerShadow < c2.BodySize * 0.25m &&
            c3.LowerShadow < c3.BodySize * 0.25m;
        return allBearish && fallingCloses && strongBodies;
    }

    /// <summary>Сигнал на последней ЗАКРЫТОЙ свече младшего ТФ; в higher тоже только закрытые свечи.</summary>
    public TradingSignal? Evaluate(string symbol, ReadOnlySpan<Candle> higher, ReadOnlySpan<Candle> lower, ScalpFilterSettings cfg)
    {
        if (higher.Length > HtfWindow) higher = higher[^HtfWindow..];
        if (lower.Length > LtfWindow) lower = lower[^LtfWindow..];
        var s = Analyze(higher, lower, cfg);
        if (s.Type == SignalType.None) return null;
        return new TradingSignal(symbol, s.Type == SignalType.Buy ? "Buy" : "Sell", s.EntryPrice, s.StopLoss, s.TakeProfit,
            s.Confidence, ToRank(s.Confidence), s.Reason, DateTime.UtcNow);
    }

    public static bool LeaderAllows(string side, ReadOnlySpan<Candle> btcHigher)
    {
        if (btcHigher.Length < MinHtfCandles) return false;
        if (btcHigher.Length > HtfWindow) btcHigher = btcHigher[^HtfWindow..];
        var trend = TrendVsEma(btcHigher, EmaSlow);
        return side == "Buy" ? trend > 0 : trend < 0;
    }

    /// <summary>Последнее значение EMA(period) по Close. Затравка — SMA первых period свечей. Нужно ≥ period свечей.</summary>
    public static decimal Ema(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period) throw new ArgumentException($"Для EMA{period} нужно минимум {period} свечей.");

        decimal k = 2m / (period + 1);
        decimal sum = 0;
        for (int i = 0; i < period; i++) sum += c[i].Close;

        decimal ema = sum / period;
        for (int i = period; i < c.Length; i++)
            ema = (c[i].Close - ema) * k + ema;
        return ema;
    }

    private static decimal TrueRange(in Candle cur, decimal prevClose) =>
        Math.Max(cur.High - cur.Low, Math.Max(Math.Abs(cur.High - prevClose), Math.Abs(cur.Low - prevClose)));

    /// <summary>ATR по Уайлдеру для каждой свечи (значения до индекса period равны 0).</summary>
    public static decimal[] AtrSeries(ReadOnlySpan<Candle> c, int period)
    {
        var res = new decimal[c.Length];
        if (c.Length <= period) return res;

        decimal sum = 0;
        for (int i = 1; i <= period; i++) sum += TrueRange(in c[i], c[i - 1].Close);

        decimal atr = sum / period;
        res[period] = atr;
        for (int i = period + 1; i < c.Length; i++)
        {
            atr = (atr * (period - 1) + TrueRange(in c[i], c[i - 1].Close)) / period;
            res[i] = atr;
        }
        return res;
    }

    /// <summary>[НОВОЕ] Последнее значение ATR (Уайлдер) без выделения массива. 0, если свечей мало.</summary>
    public static decimal Atr(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length <= period) return 0;

        decimal sum = 0;
        for (int i = 1; i <= period; i++) sum += TrueRange(in c[i], c[i - 1].Close);

        decimal atr = sum / period;
        for (int i = period + 1; i < c.Length; i++)
            atr = (atr * (period - 1) + TrueRange(in c[i], c[i - 1].Close)) / period;
        return atr;
    }

    private static (decimal Tr, decimal Pdm, decimal Mdm) DirectionalMove(in Candle cur, in Candle prev)
    {
        decimal up = cur.High - prev.High;
        decimal down = prev.Low - cur.Low;
        decimal pdm = up > down && up > 0 ? up : 0;
        decimal mdm = down > up && down > 0 ? down : 0;
        return (TrueRange(in cur, prev.Close), pdm, mdm);
    }

    /// <summary>
    /// [НОВОЕ] ADX(period) по Уайлдеру — последнее значение (0..100). Нужно ≥ 2*period + 1 свечей, иначе 0.
    /// ADX &gt; 20 — тренд есть, &lt; 20 — флэт/переплетение.
    /// </summary>
    public static decimal Adx(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period * 2 + 1) return 0;

        decimal trS = 0, pdmS = 0, mdmS = 0;
        for (int i = 1; i <= period; i++)
        {
            var (tr, pdm, mdm) = DirectionalMove(in c[i], in c[i - 1]);
            trS += tr; pdmS += pdm; mdmS += mdm;
        }

        decimal adx = 0, dxSum = 0;
        int dxCount = 0;
        for (int i = period; i < c.Length; i++)
        {
            if (i > period)
            {
                var (tr, pdm, mdm) = DirectionalMove(in c[i], in c[i - 1]);
                trS = trS - trS / period + tr;
                pdmS = pdmS - pdmS / period + pdm;
                mdmS = mdmS - mdmS / period + mdm;
            }

            decimal pdi = trS > 0 ? 100m * pdmS / trS : 0;
            decimal mdi = trS > 0 ? 100m * mdmS / trS : 0;
            decimal diSum = pdi + mdi;
            decimal dx = diSum > 0 ? 100m * Math.Abs(pdi - mdi) / diSum : 0;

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

    /// <summary>[НОВОЕ] Положение последней закрытой свечи относительно EMA(period): +1 выше, −1 ниже, 0 — мало данных.</summary>
    public static int TrendVsEma(ReadOnlySpan<Candle> c, int period)
    {
        if (c.Length < period) return 0;
        decimal ema = Ema(c, period);
        decimal close = c[^1].Close;
        return close > ema ? 1 : close < ema ? -1 : 0;
    }

    /// <summary>
    /// [ПРАВКА №3] Фильтр флэта: true, если ATR(period) текущей свечи ≥ SMA(ATR, smaPeriod).
    /// Нужно минимум period + smaPeriod + 1 свечей (14 + 20 + 1 = 35).
    /// </summary>
    public static bool IsVolatilityOk(ReadOnlySpan<Candle> c, int period, int smaPeriod, out decimal atr)
    {
        atr = 0;
        if (c.Length < period + smaPeriod + 1) return false;

        decimal[] series = AtrSeries(c, period);
        atr = series[^1];

        decimal sum = 0;
        for (int i = series.Length - smaPeriod; i < series.Length; i++) sum += series[i];
        decimal sma = sum / smaPeriod;

        return atr > 0 && atr >= sma;
    }
}
