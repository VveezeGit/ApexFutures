using System.Security.Claims;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Services;
using ApexFutures.Trading;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Endpoints;

/// <summary>Оплата подписки переводом: выбор тарифа → промокод → «подтвердить оплату» → проверка суперпользователем.</summary>
public static class BillingEndpoints
{
    private const string DefaultPhone = "+7 *** *** ** **";

    public static RouteGroupBuilder MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/billing").RequireAuthorization();

        g.MapGet("/info", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, IConfiguration cfg, CancellationToken ct) =>
        {
            var uid = Uid(p);
            if (uid <= 0) return Results.Unauthorized();
            var plans = await db.SubscriptionPlans.AsNoTracking()
                .Where(x => x.IsActive && !x.IsHidden && x.DurationDays != null)
                .OrderBy(x => x.PriceRUB)
                .Select(x => new { x.PlanName, x.PriceRUB, x.DurationDays, x.Description })
                .ToListAsync(ct);
            var isAdmin = await subs.IsAdminUserAsync(uid, ct);
            var tier = await subs.GetTierAsync(uid, ct);
            return Results.Ok(new
            {
                plans,
                isAdmin,
                tier,
                tierName = SubscriptionService.TierName(tier),
                caps = SubscriptionService.Caps(tier),
                phone = string.IsNullOrWhiteSpace(cfg["PAY_PHONE"]) ? DefaultPhone : cfg["PAY_PHONE"]
            });
        });

        // Цена с учётом промокода (ничего не списывает)
        g.MapPost("/quote", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, QuoteRequest req, CancellationToken ct) =>
        {
            var uid = Uid(p);
            if (uid <= 0) return Results.Unauthorized();
            var (ok, err, plan, amount, _) = await QuoteAsync(db, req.PlanName, req.Promo, ct);
            return ok ? Results.Ok(new { plan = plan!.PlanName, price = plan.PriceRUB, amount }) : Results.BadRequest(new { error = err });
        });

        g.MapPost("/request", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, TraderRegistry registry,
            QuoteRequest req, CancellationToken ct) =>
        {
            var uid = Uid(p);
            if (uid <= 0) return Results.Unauthorized();
            if (await subs.IsAdminUserAsync(uid, ct))
                return Results.BadRequest(new { error = "У администраторов тариф UNSTOPPABLE выдаётся автоматически" });

            var (ok, err, plan, amount, promo) = await QuoteAsync(db, req.PlanName, req.Promo, ct);
            if (!ok) return Results.BadRequest(new { error = err });

            var dup = await db.PaymentRequests.AnyAsync(x => x.UserId == uid && x.Status == "pending", ct);
            if (dup) return Results.BadRequest(new { error = "У вас уже есть заявка на проверке — дождитесь решения" });

            var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == uid, ct);
            var pr = new PaymentRequest
            {
                UserId = uid, PlanName = plan!.PlanName, AmountRUB = amount,
                PromoCode = promo?.Code, Status = "pending", CreatedAt = DateTime.UtcNow
            };
            db.PaymentRequests.Add(pr);
            await db.SaveChangesAsync(ct);

            var text = $"💳 Возможная оплата #{pr.Id}\nПользователь: {user.Username} (id {uid})\nТариф: {pr.PlanName}\nСумма: {amount} ₽" +
                       (pr.PromoCode is null ? "" : $"\nПромокод: {pr.PromoCode}") + "\nПроверьте перевод и подтвердите во вкладке Настройки → Платежи.";
            foreach (var sid in await subs.GetSuperAdminIdsAsync(ct)) registry.Notify(sid, text);

            return Results.Ok(new { id = pr.Id, amount });
        }).RequireRateLimiting("keys");

        // Статус для пользователя: есть ли ожидающая заявка и непросмотренное решение
        g.MapGet("/status", async (ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var uid = Uid(p);
            if (uid <= 0) return Results.Unauthorized();
            var pending = await db.PaymentRequests.AsNoTracking()
                .Where(x => x.UserId == uid && x.Status == "pending")
                .Select(x => new { x.Id, x.PlanName, x.AmountRUB }).FirstOrDefaultAsync(ct);
            var unseen = await db.PaymentRequests.AsNoTracking()
                .Where(x => x.UserId == uid && x.Status != "pending" && !x.SeenByUser)
                .OrderByDescending(x => x.Id)
                .Select(x => new { x.Id, x.PlanName, x.Status }).ToListAsync(ct);
            return Results.Ok(new { pending, unseen });
        });

        g.MapPost("/seen", async (ClaimsPrincipal p, AppDbContext db, CancellationToken ct) =>
        {
            var uid = Uid(p);
            if (uid <= 0) return Results.Unauthorized();
            await db.PaymentRequests.Where(x => x.UserId == uid && x.Status != "pending" && !x.SeenByUser)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.SeenByUser, true), ct);
            return Results.Ok(new { ok = true });
        });

        // ---- суперпользователь ----
        g.MapGet("/admin/pending", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, CancellationToken ct) =>
        {
            if (!await subs.IsSuperAdminUserAsync(Uid(p), ct)) return Results.Forbid();
            var rows = await (from r in db.PaymentRequests.AsNoTracking()
                              where r.Status == "pending"
                              join u in db.Users.AsNoTracking() on r.UserId equals u.Id
                              orderby r.Id
                              select new { r.Id, r.UserId, u.Username, r.PlanName, r.AmountRUB, r.PromoCode, r.CreatedAt }).ToListAsync(ct);
            return Results.Ok(rows);
        });

        g.MapPost("/admin/{id:long}/approve", async (long id, ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, TraderRegistry registry, CancellationToken ct) =>
        {
            var actor = Uid(p);
            if (!await subs.IsSuperAdminUserAsync(actor, ct)) return Results.Forbid();
            var pr = await db.PaymentRequests.FirstOrDefaultAsync(x => x.Id == id && x.Status == "pending", ct);
            if (pr is null) return Results.NotFound(new { error = "Заявка не найдена или уже обработана" });

            var (ok, msg) = await subs.GrantPlanByIdAsync(actor, pr.UserId, pr.PlanName, ct);
            if (!ok) return Results.BadRequest(new { error = msg });

            pr.Status = "approved"; pr.ProcessedAt = DateTime.UtcNow; pr.ProcessedBy = actor; pr.SeenByUser = false;
            if (!string.IsNullOrEmpty(pr.PromoCode))
            {
                var promoRow = await db.PromoCodes.FirstOrDefaultAsync(c => c.Code == pr.PromoCode && c.UsedCount < c.MaxUses, ct);
                if (promoRow is not null) promoRow.UsedCount++;
            }
            await db.SaveChangesAsync(ct);
            registry.Notify(pr.UserId, $"✅ Оплата подтверждена: тариф {pr.PlanName} активирован.");
            return Results.Ok(new { ok = true, message = msg });
        });

        g.MapPost("/admin/{id:long}/reject", async (long id, ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, TraderRegistry registry, CancellationToken ct) =>
        {
            var actor = Uid(p);
            if (!await subs.IsSuperAdminUserAsync(actor, ct)) return Results.Forbid();
            var pr = await db.PaymentRequests.FirstOrDefaultAsync(x => x.Id == id && x.Status == "pending", ct);
            if (pr is null) return Results.NotFound(new { error = "Заявка не найдена или уже обработана" });
            pr.Status = "rejected"; pr.ProcessedAt = DateTime.UtcNow; pr.ProcessedBy = actor; pr.SeenByUser = false;
            await db.SaveChangesAsync(ct);
            registry.Notify(pr.UserId, $"❌ Заявка на оплату тарифа {pr.PlanName} отклонена: перевод не найден.");
            return Results.Ok(new { ok = true });
        });

        return g;
    }

    private static async Task<(bool Ok, string Err, SubscriptionPlan? Plan, decimal Amount, PromoCode? Promo)> QuoteAsync(
        AppDbContext db, string? planName, string? promoRaw, CancellationToken ct)
    {
        var name = (planName ?? "").Trim().ToUpperInvariant();
        var plan = await db.SubscriptionPlans.AsNoTracking()
            .FirstOrDefaultAsync(x => x.PlanName.ToUpper() == name && x.IsActive && !x.IsHidden && x.DurationDays != null, ct);
        if (plan is null) return (false, "Тариф не найден", null, 0, null);

        var amount = plan.PriceRUB;
        PromoCode? promo = null;
        var code = SubscriptionService.NormalizePromo(promoRaw);
        if (!string.IsNullOrWhiteSpace(promoRaw) && code.Length > 0)
        {
            promo = await db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(x => x.Code == code, ct);
            if (promo is null) return (false, "Промокод не найден", null, 0, null);
            if (promo.ExpiresAt <= DateTime.UtcNow) return (false, "Срок действия промокода истёк", null, 0, null);
            if (promo.UsedCount >= promo.MaxUses) return (false, "Промокод уже использован", null, 0, null);
            if (promo.ParentPlanId != plan.Id) return (false, "Промокод относится к другому тарифу", null, 0, null);
            amount = Math.Round(plan.PriceRUB * (100m - promo.DiscountPercent) / 100m, 2);
        }
        return (true, "", plan, amount, promo);
    }

    private static long Uid(ClaimsPrincipal p) =>
        long.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub"), out var id) ? id : 0;
}

public sealed record QuoteRequest(string? PlanName, string? Promo);
