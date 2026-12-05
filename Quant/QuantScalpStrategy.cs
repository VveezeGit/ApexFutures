using CandleSpan = System.ReadOnlySpan<ApexFutures.Models.Candle>;
using ApexFutures.Models;

namespace ApexFutures.Quant;

public sealed record ScalpFilterSettings(
    bool UseOrderBook = true,
    bool UseLiquiditySweep = true,
    bool UseRsi = true,
    bool UseMacd = true,
    decimal RiskRewardRatio = 2.0m,
    string MinRank = "B",
    string Mode = "ZScore",
    bool UseFvg = true,
    bool UsePullbackFilter = true,
    bool UseTrendStrengthFilter = true,
    bool UseSessionFilter = false,
    decimal StopAtrMult = 0.5m,
    decimal StopPriceFloorPct = 0.004m,
    decimal FvgMinAtrMult = 0.3m,
    decimal SweepMinAtrMult = 0.1m,
    decimal MinEmaGapPct = 0.002m,
    decimal PartialTakeProfitR = 1.6m,
    decimal PartialCloseFraction = 0.0m,
    bool MoveStopToBeAfterPartial = false,
    int TimeStopBars = 8,
    decimal TimeStopMinProgressR = 0.25m,
    decimal BookBonusRatio = 1.25m,
    decimal BookBonusRatioShort = 0.80m,
    decimal SweepMinDepthAtr = 0.2m,
    decimal StopBufferAtr = 0.3m,
    decimal VolumeRatioMin = 1.1m,
    bool RequireBarConfirmation = true,
    decimal Session1From = 8.0m, decimal Session1To = 13.0m,
    decimal Session2From = 13.0m, decimal Session2To = 21.0m,
    decimal RsiBuyMin = 25m, decimal RsiBuyMax = 50m,
    decimal RsiSellMin = 50m, decimal RsiSellMax = 75m,
    decimal ZEntry = 2.5m,
    decimal ZMax = 4.5m,
    int ZWindow = 48,
    decimal BtcMoveMax = 0.012m,
    decimal RegimeMaxPhi = 0m,
    decimal BtcTrendMax = 0m,
    bool BetaAdjust = false);

public sealed record DetailedSignal(
    TradingSignal Signal,
    string PatternFamily,
    bool HasFvg,
    bool HasSweep);

public sealed partial class QuantScalpStrategy(int maxTradesPerDay = 10)
{
    public const int MinHtfCandles = 210;
    public const int MinLtfCandles = 55;
    public const int HtfWindow = 320;
    public const int LtfWindow = 70;

    private int _tradesToday;
    private DateOnly _currentDay = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly object _capLock = new();

    public bool CanOpenMoreToday()
    {
        lock (_capLock) { RollDayIfNeeded(); return _tradesToday < maxTradesPerDay; }
    }

    public bool TryReserveTradeSlot()
    {
        lock (_capLock)
        {
            RollDayIfNeeded();
            if (_tradesToday >= maxTradesPerDay) return false;
            _tradesToday++;
            return true;
        }
    }

    public void ReleaseTradeSlot()
    {
        lock (_capLock) { RollDayIfNeeded(); if (_tradesToday > 0) _tradesToday--; }
    }

    private void RollDayIfNeeded()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != _currentDay) { _currentDay = today; _tradesToday = 0; }
    }

    public TradingSignal? Analyze(
        string symbol, ReadOnlySpan<Candle> htf, ReadOnlySpan<Candle> ltf,
        OrderBookSnapshot? book, ScalpFilterSettings cfg, bool ignoreDailyCap = false,
        bool lastBarIsForming = false, DateTime? nowUtc = null, bool useMakerEntry = false,
        ReadOnlySpan<Candle> btcLtf = default) =>
        AnalyzeDetailed(symbol, htf, ltf, book, cfg, ignoreDailyCap, lastBarIsForming, nowUtc, useMakerEntry, btcLtf)?.Signal;

    public DetailedSignal? AnalyzeDetailed(
        string symbol, ReadOnlySpan<Candle> htf, ReadOnlySpan<Candle> ltf,
        OrderBookSnapshot? book, ScalpFilterSettings cfg, bool ignoreDailyCap = false,
        bool lastBarIsForming = false, DateTime? nowUtc = null, bool useMakerEntry = false,
        ReadOnlySpan<Candle> btcLtf = default)
    {
        if (!ignoreDailyCap && !CanOpenMoreToday()) return null;
        if (cfg.UseSessionFilter && !InSession(nowUtc ?? DateTime.UtcNow, cfg)) return null;
        var upTo = ltf.Length - (lastBarIsForming ? 1 : 0);
        return upTo < 2 ? null : AnalyzeZScore(symbol, ltf[..upTo], btcLtf, book, cfg, useMakerEntry);
    }

    private static TradingSignal? BuildSignal(string symbol, bool bull, decimal entry, decimal structSl,
        decimal minStopDist, decimal atr, ScalpFilterSettings cfg, int score, List<string> reasons)
    {
        score = Math.Clamp(score, 40, 95);
        var rank = ToRank(score);
        if (!MeetsMinRank(rank, cfg.MinRank)) return null;

        var sl = structSl;
        if (bull) { if (entry - sl < minStopDist) sl = entry - minStopDist; }
        else { if (sl - entry < minStopDist) sl = entry + minStopDist; }

        var stopDist = Math.Abs(entry - sl);
        if (stopDist <= 0 || stopDist > Math.Max(minStopDist * 1.8m, atr * 4m)) return null;

        var tp = bull ? entry + stopDist * cfg.RiskRewardRatio : entry - stopDist * cfg.RiskRewardRatio;
        return new TradingSignal(symbol, bull ? "Buy" : "Sell", entry, sl, tp, score, rank,
            string.Join(" + ", reasons), DateTime.UtcNow);
    }

    private static decimal Efficiency(CandleSpan c, int n)
    {
        if (c.Length <= n) return 0m;
        var net = Math.Abs(c[^1].Close - c[c.Length - 1 - n].Close);
        decimal path = 0m;
        for (var i = c.Length - n; i < c.Length; i++)
            path += Math.Abs(c[i].Close - c[i - 1].Close);
        return path > 0 ? net / path : 0m;
    }

    private static bool InSession(DateTime utc, ScalpFilterSettings cfg)
    {
        var h = (decimal)utc.TimeOfDay.TotalHours;
        return (h >= cfg.Session1From && h < cfg.Session1To)
            || (h >= cfg.Session2From && h < cfg.Session2To);
    }

    public static string ToRank(int confidence) => confidence switch
    {
        >= 85 => "SS", >= 75 => "S+", >= 65 => "A", >= 55 => "B", _ => "C"
    };

    public static bool MeetsMinRank(string rank, string minRank) => RankWeight(rank) >= RankWeight(minRank);

    private static int RankWeight(string rank) => rank.ToUpperInvariant() switch
    {
        "SS" => 5, "S+" => 4, "A" => 3, "B" => 2, "C" => 1, _ => 1
    };
}
