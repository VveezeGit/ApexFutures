using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ApexFutures.Data.Models;

/// <summary>Заявка на оплату подписки переводом: pending → approved/rejected.</summary>
public class PaymentRequest
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }
    public long UserId { get; set; }
    [MaxLength(50)] public string PlanName { get; set; } = string.Empty;
    public decimal AmountRUB { get; set; }
    [MaxLength(64)] public string? PromoCode { get; set; }
    [MaxLength(16)] public string Status { get; set; } = "pending";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessedAt { get; set; }
    public long? ProcessedBy { get; set; }
    /// <summary>Пользователь уже увидел результат (зелёный «!» в профиле гаснет).</summary>
    public bool SeenByUser { get; set; }
}
