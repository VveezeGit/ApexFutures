namespace ApexFutures.Models;

public readonly record struct Candle(
    DateTime Timestamp,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume)
{
    public decimal TotalRange => High - Low;
    public decimal BodySize => Math.Abs(Close - Open);
    public decimal UpperShadow => High - (IsBullish ? Close : Open);
    public decimal LowerShadow => (IsBullish ? Open : Close) - Low;
    public bool IsBullish => Close > Open;
    public bool IsBearish => Close < Open;
    public bool IsDoji => TotalRange > 0 && BodySize <= TotalRange * 0.05m;
}
