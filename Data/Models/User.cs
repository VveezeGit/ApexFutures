using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ApexFutures.Data.Models;

public enum TradingMode { Paper = 0, Demo = 1, Live = 2 }

public class User
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    [Required, MaxLength(50)]
    public string Username { get; set; } = string.Empty;

    [Required, MaxLength(256)]
    public byte[] PasswordHash { get; set; } = [];

    [Required, MaxLength(32)]
    public byte[] Salt { get; set; } = [];

    [MaxLength(100)]
    public string? Email { get; set; }

    public long? TelegramId { get; set; }

    [MaxLength(64)]
    public string? TelegramUsername { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    [MaxLength(256)]
    public byte[]? RecoveryKey { get; set; }

    [MaxLength(32)]
    public byte[]? RecoveryKeySalt { get; set; }

    public UserSettings? Settings { get; set; }

    public long? PlanId { get; set; }
    public SubscriptionPlan? Plan { get; set; }
    public DateTime? PlanExpiresAt { get; set; }
    public bool IsLifetime { get; set; }

    public UserRole Role { get; set; } = UserRole.User;

    [MaxLength(16)]
    public string? TgLinkCode { get; set; }
    public DateTime? TgLinkCodeExpiresAt { get; set; }

    [NotMapped]
    public bool HasActiveSubscription =>
        IsLifetime || (PlanId is not null && PlanExpiresAt is not null && PlanExpiresAt > DateTime.UtcNow);
}

public class UserSettings
{
    [Key]
    public long UserId { get; set; }

    [ForeignKey(nameof(UserId))]
    public User User { get; set; } = null!;

    [MaxLength(32)]
    public string? TelegramChatId { get; set; }

    [MaxLength(1024)]
    public byte[]? ApiKeyEncrypted { get; set; }

    [MaxLength(1024)]
    public byte[]? ApiSecretEncrypted { get; set; }

    [MaxLength(32)]
    public byte[]? ApiEncryptionSalt { get; set; }

    public decimal RiskPerTrade { get; set; } = 10m;
    public string PreferredSymbols { get; set; } = "BTCUSDT,ETHUSDT,SOLUSDT,XRPUSDT";
    public bool IsPaperTrading { get; set; } = true;

    public TradingMode TradingMode { get; set; } = TradingMode.Paper;
    public bool IsScannerRunning { get; set; }

    [MaxLength(1024)]
    public byte[]? DemoApiKeyEncrypted { get; set; }

    [MaxLength(1024)]
    public byte[]? DemoApiSecretEncrypted { get; set; }

    [MaxLength(32)]
    public byte[]? DemoApiEncryptionSalt { get; set; }

    public string? PrefsJson { get; set; }

    public string? StrategyJson { get; set; }

    public bool NotifySignals { get; set; } = true;
    public bool NotifyExecutions { get; set; } = true;
    public bool NotifyRiskAlerts { get; set; } = true;
}

public class SubscriptionPlan
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    [Required, MaxLength(50)]
    public string PlanName { get; set; } = string.Empty;

    [Required]
    public decimal PriceRUB { get; set; }

    public int? DurationDays { get; set; }

    [MaxLength(120)]
    public string? Description { get; set; }

    public bool IsActive { get; set; } = true;
    public bool IsHidden { get; set; }

    public int MaxAccounts { get; set; } = 1;
    public bool IncludesBacktest { get; set; } = true;
    public bool IncludesPrioritySignals { get; set; } = true;
    public bool IncludesApiAccess { get; set; } = true;

    [MaxLength(50)]
    public string? PromoCodePrefix { get; set; }
}

public class PromoCode
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    [Required, MaxLength(50)]
    public string Code { get; set; } = string.Empty;

    [ForeignKey(nameof(ParentPlan))]
    public long ParentPlanId { get; set; }

    public SubscriptionPlan? ParentPlan { get; set; }

    public decimal DiscountPercent { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int MaxUses { get; set; } = 1;
    public int UsedCount { get; set; }

    [NotMapped]
    public bool IsActive => ExpiresAt > DateTime.UtcNow && UsedCount < MaxUses;
}

public class TradeRecord
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    public long UserId { get; set; }

    [Required, MaxLength(20)]
    public string Symbol { get; set; } = string.Empty;

    [Required, MaxLength(4)]
    public string Side { get; set; } = string.Empty;

    [Required]
    public decimal Qty { get; set; }

    [Required]
    public decimal Entry { get; set; }

    public decimal? Exit { get; set; }
    public decimal? Pnl { get; set; }

    [Required]
    public DateTime OpenedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ClosedAt { get; set; }

    [MaxLength(256)]
    public string Reason { get; set; } = string.Empty;

    [Required]
    public bool IsPaper { get; set; }

    public TradingMode TradingMode { get; set; } = TradingMode.Paper;

    // Параметры открытой позиции: нужны, чтобы paper-позиции переживали перезапуск сервера.
    public decimal? StopLoss { get; set; }
    public decimal? TakeProfit { get; set; }
    public decimal? InitialRisk { get; set; }

    [MaxLength(8)]
    public string? Rank { get; set; }

    public int? Confidence { get; set; }
}


/// <summary>Durable exchange-order intent and lifecycle record used for crash recovery.</summary>
public class PendingOrder
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }
    public long UserId { get; set; }
    [Required, MaxLength(20)]
    public string Symbol { get; set; } = string.Empty;
    [Required, MaxLength(8)]
    public string Side { get; set; } = string.Empty;
    [Required, MaxLength(12)]
    public string OrderType { get; set; } = string.Empty;
    [Required, MaxLength(64)]
    public string OrderLinkId { get; set; } = string.Empty;
    [MaxLength(64)]
    public string? ExchangeOrderId { get; set; }
    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    public decimal CumExecQty { get; set; }
    public decimal AvgPrice { get; set; }
    [Required, MaxLength(24)]
    public string Status { get; set; } = "Submitting";
    public TradingMode TradingMode { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}


/// <summary>Immutable exchange execution fact, deduplicated by Bybit execId per user and trading mode.</summary>
public class ExchangeExecution
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }
    public long UserId { get; set; }
    public TradingMode TradingMode { get; set; } = TradingMode.Paper;
    [Required, MaxLength(64)]
    public string ExecId { get; set; } = string.Empty;
    [MaxLength(64)]
    public string? OrderId { get; set; }
    [MaxLength(64)]
    public string? OrderLinkId { get; set; }
    [Required, MaxLength(20)]
    public string Symbol { get; set; } = string.Empty;
    [Required, MaxLength(8)]
    public string Side { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal Quantity { get; set; }
    public decimal Fee { get; set; }
    [MaxLength(24)]
    public string? ExecType { get; set; }
    public bool IsMaker { get; set; }
    public DateTime ExecutedAt { get; set; }
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}
