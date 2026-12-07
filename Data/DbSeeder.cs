using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Data;

public static class DbSeeder
{
    // (имя, дней, цена ₽, описание, префикс промо, скрыт)
    private static readonly (string Name, int? Days, decimal Price, string Desc, string Prefix, bool Hidden)[] Plans =
    [
        ("START", 1, 39m, "Тест на сутки: PAPER и DEMO, стратегия «Ядро 1h»", "START", false),
        ("BEGINNER", 3, 89m, "Настройки и реальный счёт, 2 стратегии", "BEG", false),
        ("STARTUP", 7, 159m, "Все стратегии и полная тема (без глубоких настроек)", "STUP", false),
        ("STARTUP+", 10, 209m, "STARTUP + защита от слива за день и фильтры разворота", "STUPP", false),
        ("EXPERT", 30, 359m, "Полный функционал", "EXP", false),
        ("INSANE", 90, 800m, "Полный функционал на 90 дней", "INS", false),
        ("CRAZY", 360, 2500m, "Полный функционал на год", "CRZ", false),
        ("UNSTOPPABLE", null, 0m, "Безлимит (админы получают автоматически)", "UNST", true),
    ];

    /// <summary>Идемпотентно: создаёт/обновляет новые тарифы, старые прячет (у текущих владельцев подписка сохраняется).</summary>
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        var existing = await db.SubscriptionPlans.ToListAsync(ct);

        // Старый безлимит → UNSTOPPABLE (та же строка, пользователи не теряют связь)
        var life = existing.FirstOrDefault(p => p.PlanName == "PRIVATE LIFETIME");
        if (life is not null && !existing.Any(p => p.PlanName == "UNSTOPPABLE")) life.PlanName = "UNSTOPPABLE";

        foreach (var (name, days, price, desc, prefix, hidden) in Plans)
        {
            var pl = existing.FirstOrDefault(p => p.PlanName == name);
            if (pl is null)
            {
                pl = new SubscriptionPlan { PlanName = name };
                db.SubscriptionPlans.Add(pl);
            }
            pl.DurationDays = days;
            pl.PriceRUB = price;
            pl.Description = desc;
            pl.PromoCodePrefix = prefix;
            pl.IsHidden = hidden;
            pl.IsActive = true;
        }

        foreach (var old in existing.Where(p => p.PlanName is "PRO" or "QUARTER" or "HALF-YEAR" or "YEAR" or "TWO-YEAR"))
            old.IsHidden = true;

        await db.SaveChangesAsync(ct);
    }
}
