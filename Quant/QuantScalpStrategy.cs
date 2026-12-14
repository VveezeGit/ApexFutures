using ApexFutures.Models;

namespace ApexFutures.Quant;

public sealed record ScalpFilterSettings(
    bool UseOrderBook = false,
    bool UseRsi = false,
    decimal RiskRewardRatio = 2.5m,
    string MinRank = "-",
    decimal PartialTakeProfitR = 0.75m,
    decimal PartialCloseFraction = 0m,
    bool MoveStopToBeAfterPartial = false,
    int TimeStopBars = 0,
    decimal TimeStopMinProgressR = 0.25m,
    decimal BookBonusRatio = 1.25m,
    bool UseFvg = true,
    bool UseLiquiditySweep = true,
    bool UseSinglePatterns = true,
    bool UseDoublePatterns = true,
    bool UseTriplePatterns = true,
    bool UsePullback = true,
    bool UseTrendStrength = true,
    bool UseSmcThresholds = true,
    bool SkipBadHours = false,
    bool ConfirmSingle = true,
    bool StopBehindPattern = true,
    bool TrendSlope = true,
    bool BtcFilter = true);

public sealed partial class QuantScalpStrategy(int maxTradesPerDay = 10)
{
    /// <summary>Входы разрешены с этого часа UTC до полуночи (Азия и Европа пропускаются).</summary>
    public const int TradeFromHourUtc = 13;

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

    public static string ToRank(int confidence) => confidence switch
    {
        >= 95 => "ZN", >= 85 => "SS", >= 75 => "S+", >= 65 => "S", >= 55 => "A", _ => "-"
    };

    public static bool MeetsMinRank(string rank, string minRank) => RankWeight(rank) >= RankWeight(minRank);

    private static int RankWeight(string rank) => rank.ToUpperInvariant() switch
    {
        "ZN" => 6, "SS" => 5, "S+" => 4, "S" => 3, "A" => 2, "B" => 2, "C" => 0, _ => 0
    };
}
