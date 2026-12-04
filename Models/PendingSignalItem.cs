namespace ApexFutures.Models;

public sealed record PendingSignalItem(
    string Id,
    TradingSignal Signal,
    DateTime QueuedAt);