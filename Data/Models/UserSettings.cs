using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ApexFutures.Trading;

namespace ApexFutures.Data.Models;

public sealed class UserSettings
{
    [Key]
    public long Id { get; set; }

    public long UserId { get; set; }

    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }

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
