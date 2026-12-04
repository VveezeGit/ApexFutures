namespace ApexFutures.Quant;

public static class TradingCosts
{
    public const decimal MakerFee = 0.0002m;
    public const decimal TakerFee = 0.00055m;
    public const decimal TakerSlippagePct = 0.0001m;
    public const decimal MinTpFeeCoverage = 4m;

    public static decimal LossPerUnitAtSl(decimal entry, decimal sl, bool makerEntry = false, bool includeSlippage = true)
    {
        var entryFee = makerEntry ? MakerFee : TakerFee;
        var entrySlip = includeSlippage && !makerEntry ? entry * TakerSlippagePct : 0m;
        var exitSlip = includeSlippage ? sl * TakerSlippagePct : 0m;
        return Math.Abs(entry - sl) + entry * entryFee + sl * TakerFee + entrySlip + exitSlip;
    }

    public static decimal ProfitPerUnitAtTp(decimal entry, decimal tp, bool makerEntry = false, bool makerExit = true, bool includeSlippage = true)
    {
        var entryFee = makerEntry ? MakerFee : TakerFee;
        var exitFee = makerExit ? MakerFee : TakerFee;
        var entrySlip = includeSlippage && !makerEntry ? entry * TakerSlippagePct : 0m;
        var exitSlip = includeSlippage && !makerExit ? tp * TakerSlippagePct : 0m;
        return Math.Abs(tp - entry) - entry * entryFee - tp * exitFee - entrySlip - exitSlip;
    }

    public static decimal CalcQty(decimal riskUsdt, decimal entry, decimal sl, bool makerEntry = false)
    {
        var perUnit = LossPerUnitAtSl(entry, sl, makerEntry);
        return perUnit > 0 ? riskUsdt / perUnit : 0m;
    }

    public static decimal FundingPerUnit(decimal entryPrice, decimal ratePerInterval, int intervals) =>
        entryPrice * ratePerInterval * intervals;

    public static int FundingIntervals(DateTime entryUtc, DateTime exitUtc)
    {
        const long ticks = 8 * TimeSpan.TicksPerHour;
        return (int)(exitUtc.Ticks / ticks - entryUtc.Ticks / ticks);
    }
}
