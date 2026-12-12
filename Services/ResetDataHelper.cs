using ApexFutures.Data;
using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Services;

public static class ResetDataHelper
{
    public const int MaxResetUses = 1;
    private const string ResetCounterAction = "system_wipe_counter";

    public static async Task<(bool Executed, int UsedCount, string Message)> TryResetOnceAsync(
        AppDbContext db,
        CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);

        var wipeCount = await db.AuditLogs
            .AsNoTracking()
            .CountAsync(a => a.Action == ResetCounterAction, ct);

        if (wipeCount >= MaxResetUses)
        {
            return (
                false,
                wipeCount,
                $"Функция полного стирания уже была применена {wipeCount}/{MaxResetUses} раз и заблокирована. Все текущие данные сохранены."
            );
        }

        // Порядок важен для Postgres: сначала зависимые таблицы, затем пользователи, в конце тарифы.
        await db.PaymentRequests.ExecuteDeleteAsync(ct);
        await db.AuditLogs.ExecuteDeleteAsync(ct);
        await db.Trades.ExecuteDeleteAsync(ct);
        await db.UserSettings.ExecuteDeleteAsync(ct);
        await db.PromoCodes.ExecuteDeleteAsync(ct);
        await db.Users.ExecuteDeleteAsync(ct);
        await db.SubscriptionPlans.ExecuteDeleteAsync(ct);

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = 0,
            Action = ResetCounterAction,
            TargetUserId = 0,
            Details = $"Wipe executed once at {DateTime.UtcNow:O} (limit={MaxResetUses})",
            CreatedAt = DateTime.UtcNow
        });

        db.SubscriptionPlans.Add(new SubscriptionPlan
        {
            PlanName = "ApexFutures+",
            DurationDays = 30,
            PriceRUB = 990m,
            PromoCodePrefix = "APEXPLUS"
        });

        await db.SaveChangesAsync(ct);
        SubscriptionService.ClearTierCache();

        return (
            true,
            1,
            "Полное стирание выполнено (1/1). Повторный запуск заблокирован — все последующие данные будут сохраняться."
        );
    }

    public static async Task<(int UsedCount, int Remaining, bool Locked)> GetStatusAsync(
        AppDbContext db,
        CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        var used = await db.AuditLogs
            .AsNoTracking()
            .CountAsync(a => a.Action == ResetCounterAction, ct);
        var clamped = Math.Clamp(used, 0, MaxResetUses);
        return (clamped, Math.Max(0, MaxResetUses - clamped), clamped >= MaxResetUses);
    }
}
