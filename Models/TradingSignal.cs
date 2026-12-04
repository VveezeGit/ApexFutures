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
    DateTime Timestamp);
