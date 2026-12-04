using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Data;

public static class DbSeeder
{
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (await db.SubscriptionPlans.AnyAsync(ct))
            return;

        db.SubscriptionPlans.AddRange(
            new SubscriptionPlan { PlanName = "START", DurationDays = 7, PriceRUB = 149m, Description = "Быстрый вход на неделю", IncludesPrioritySignals = false, PromoCodePrefix = "START" },
            new SubscriptionPlan { PlanName = "PRO", DurationDays = 30, PriceRUB = 449m, Description = "Основной тариф на месяц", PromoCodePrefix = "PRO" },
            new SubscriptionPlan { PlanName = "QUARTER", DurationDays = 90, PriceRUB = 1090m, Description = "Квартальный выбор", PromoCodePrefix = "QTR" },
            new SubscriptionPlan { PlanName = "HALF-YEAR", DurationDays = 180, PriceRUB = 1990m, Description = "Полгода без лишних продлений", PromoCodePrefix = "HALF" },
            new SubscriptionPlan { PlanName = "YEAR", DurationDays = 365, PriceRUB = 3490m, Description = "Годовой тариф для торговли вдолгую", PromoCodePrefix = "YEAR" },
            new SubscriptionPlan { PlanName = "TWO-YEAR", DurationDays = 730, PriceRUB = 5990m, Description = "Максимальный открытый срок", PromoCodePrefix = "2YR" },
            new SubscriptionPlan { PlanName = "PRIVATE LIFETIME", DurationDays = null, PriceRUB = 7990m, Description = "Безлимит (выдаётся вручную админом)", IsHidden = true, MaxAccounts = 3, PromoCodePrefix = "VIP" });

        await db.SaveChangesAsync(ct);
    }
}
