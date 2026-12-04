using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ApexFutures.Data.Models;

public enum UserRole
{
    User = 0,
    Admin = 1,
    SuperAdmin = 2
}

public class AuditLog
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long Id { get; set; }

    public long ActorUserId { get; set; }

    [Required, MaxLength(32)]
    public string Action { get; set; } = string.Empty;

    public long? TargetUserId { get; set; }

    [MaxLength(512)]
    public string Details { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
