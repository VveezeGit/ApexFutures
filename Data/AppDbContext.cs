using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();
    public DbSet<SubscriptionPlan> SubscriptionPlans => Set<SubscriptionPlan>();
    public DbSet<PromoCode> PromoCodes => Set<PromoCode>();
    public DbSet<TradeRecord> Trades => Set<TradeRecord>();
    public DbSet<PendingOrder> PendingOrders => Set<PendingOrder>();
    public DbSet<ExchangeExecution> ExchangeExecutions => Set<ExchangeExecution>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<PaymentRequest> PaymentRequests => Set<PaymentRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(u => u.Username).IsUnique();
            e.HasIndex(u => u.TelegramId).IsUnique();
            e.HasOne(u => u.Settings)
             .WithOne(s => s.User)
             .HasForeignKey<UserSettings>(s => s.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TradeRecord>(e =>
        {
            e.HasIndex(t => t.UserId);
        });

        modelBuilder.Entity<ExchangeExecution>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.TradingMode, x.ExecId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.TradingMode, x.OrderLinkId, x.ExecutedAt });
        });

        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasIndex(a => a.CreatedAt);
            e.HasIndex(a => a.TargetUserId);
        });

        modelBuilder.Entity<SubscriptionPlan>(e =>
        {
            e.HasIndex(p => p.PlanName).IsUnique();
        });

        modelBuilder.Entity<PromoCode>(e =>
        {
            e.HasIndex(p => p.Code).IsUnique();
        });
    }
}
