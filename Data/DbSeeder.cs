using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Data;

public static class DbSeeder
{
    private const string PlusName = "ApexFutures+";

    /// <summary>Идемпотентно: гарантирует единственный тариф ApexFutures+, любые другие прячет.</summary>
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        var existing = await db.SubscriptionPlans.ToListAsync(ct);

        var plus = existing.FirstOrDefault(p => string.Equals(p.PlanName, PlusName, StringComparison.OrdinalIgnoreCase));
        if (plus is null)
        {
            plus = new SubscriptionPlan { PlanName = PlusName, DurationDays = 30, PriceRUB = 990m, PromoCodePrefix = "APEXPLUS" };
            db.SubscriptionPlans.Add(plus);
        }
        plus.IsActive = true;
        plus.IsHidden = false;

        foreach (var old in existing.Where(p => !ReferenceEquals(p, plus)))
        {
            old.IsHidden = true;
            old.IsActive = false;
        }

        await db.SaveChangesAsync(ct);
    }
}
