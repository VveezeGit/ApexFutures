namespace ApexFutures.Models;

public sealed class Position
{
    public string OrderId { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal StopLoss { get; set; }
    public decimal TakeProfit { get; set; }
    public string Rank { get; set; } = "A";
    /// <summary>β, зафиксированная при входе (null — старые позиции).</summary>
    public double? Beta { get; set; }
    public string Reason { get; set; } = string.Empty;
    public int Confidence { get; set; }
    public DateTime OpenedAt { get; set; }
    public bool IsPaper { get; set; }
    public decimal InitialRiskDistance { get; set; }
    public bool PartialTaken { get; set; }

    /// <summary>Вход по лимитке (maker): комиссия входной ноги считается по maker-ставке, без проскальзывания.</summary>
    public bool MakerEntry { get; set; }
}
