namespace ApexFutures.Models;

public sealed record TradingSignal(
    string Symbol,
    string Side,
    decimal EntryPrice,
    decimal StopLoss,
    decimal TakeProfit,
    int Confidence,
    string Rank,
    string Reason,
    DateTime Timestamp)
{
    /// <summary>β спреда на момент сигнала (если включена β-коррекция).</summary>
    public double? Beta { get; init; }
    /// <summary>Сигнал разрешено исполнять только на учебном счёте.</summary>
    public bool PaperOnly { get; init; }
}
