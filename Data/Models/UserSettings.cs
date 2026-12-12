using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ApexFutures.Trading;

namespace ApexFutures.Data.Models;

public sealed class UserSettings
{
    [Key]
    public long Id { get; set; }

    public long UserId { get; set; }

    public bool IsPaperTrading { get; set; } = true;

    public TradingMode TradingMode { get; set; } = TradingMode.Paper;

    public bool IsScannerRunning { get; set; }

    public string? TelegramChatId { get; set; }

    public byte[]? ApiKeyEncrypted { get; set; }

    public byte[]? ApiSecretEncrypted { get; set; }

    public byte[]? ApiEncryptionSalt { get; set; }

    public string? PrefsJson { get; set; }

    public string? StrategyJson { get; set; }

    [ForeignKey(nameof(UserId))]
    public User? User { get; set; }
}
