using System.Security.Claims;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Services;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Endpoints;

public static class AdminEndpoints
{
    public static RouteGroupBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin").RequireAuthorization();

        // Список пользователей: ?q=поиск&skip=0&take=50
        group.MapGet("/users", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs,
            string? q, int? skip, int? take, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.Admin, ct) is null)
                return Results.Forbid();

            var query = db.Users.AsNoTracking().AsQueryable();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var s = q.Trim().TrimStart('@').ToLower();
                long.TryParse(s, out var num);
                query = query.Where(u => u.Username.ToLower().Contains(s)
                    || (u.TelegramUsername != null && u.TelegramUsername.ToLower().Contains(s))
                    || (num > 0 && (u.Id == num || u.TelegramId == num)));
            }

            var rows = await query
                .OrderByDescending(u => u.CreatedAt)
                .Skip(Math.Max(0, skip ?? 0))
                .Take(Math.Clamp(take ?? 100, 1, 200))
                .Select(u => new
                {
                    u.Id,
                    u.Username,
                    u.TelegramId,
                    u.TelegramUsername,
                    PlanName = u.Plan != null ? u.Plan.PlanName : null,
                    u.IsLifetime,
                    u.PlanExpiresAt,
                    u.Role
                })
                .ToListAsync(ct);

            var users = rows.Select(r => new { Row = r, Role = subs.IsAdmin(r.TelegramId, r.TelegramUsername) ? UserRole.SuperAdmin : r.Role })
                .Select(x => new
            {
                x.Row.Id,
                x.Row.Username,
                x.Row.TelegramId,
                x.Row.TelegramUsername,
                plan = x.Role != UserRole.User || x.Row.IsLifetime ? "ApexFutures+" : (x.Row.PlanName ?? "NONE"),
                lifetime = x.Role != UserRole.User || x.Row.IsLifetime,
                x.Row.PlanExpiresAt,
                active = x.Role != UserRole.User || x.Row.IsLifetime || (x.Row.PlanName != null && x.Row.PlanExpiresAt != null && x.Row.PlanExpiresAt > DateTime.UtcNow),
                role = x.Role.ToString()
            });

            return Results.Ok(users);
        });

        group.MapGet("/plans", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.Admin, ct) is null)
                return Results.Forbid();

            var plans = await db.SubscriptionPlans.AsNoTracking()
                .OrderBy(x => x.PriceRUB)
                .Select(x => new { x.Id, x.PlanName, x.PriceRUB, x.DurationDays, x.IsActive, x.IsHidden })
                .ToListAsync(ct);
            return Results.Ok(plans);
        });

        // Выдача: либо по UserId (точно), либо по строке TargetUser (логин / TG ID / @username)
        group.MapPost("/grant", async (ClaimsPrincipal p, SubscriptionService subs, GrantPlanRequest req, CancellationToken ct) =>
        {
            var actor = await RequireAsync(p, subs, UserRole.Admin, ct);
            if (actor is null)
                return Results.Forbid();

            if (string.IsNullOrWhiteSpace(req.PlanName) || (req.UserId is null && string.IsNullOrWhiteSpace(req.TargetUser)))
                return Results.BadRequest(new { error = "Укажите пользователя и тариф" });

            var (ok, message) = req.UserId is { } id
                ? await subs.GrantPlanByIdAsync(actor.Value, id, req.PlanName, ct)
                : await subs.GrantPlanAsync(actor.Value, req.TargetUser!, req.PlanName, ct);
            return ok ? Results.Ok(new { message }) : Results.BadRequest(new { error = message });
        });

        group.MapPost("/revoke", async (ClaimsPrincipal p, SubscriptionService subs, RevokePlanRequest req, CancellationToken ct) =>
        {
            var actor = await RequireAsync(p, subs, UserRole.Admin, ct);
            if (actor is null)
                return Results.Forbid();

            var (ok, message) = await subs.RevokePlanAsync(actor.Value, req.UserId, ct);
            return ok ? Results.Ok(new { message }) : Results.BadRequest(new { error = message });
        });

        // Только суперпользователь: назначить/снять админа
        group.MapPost("/role", async (ClaimsPrincipal p, SubscriptionService subs, SetRoleRequest req, CancellationToken ct) =>
        {
            var actor = await RequireAsync(p, subs, UserRole.SuperAdmin, ct);
            if (actor is null)
                return Results.Forbid();

            if (!Enum.TryParse<UserRole>(req.Role, true, out var role) || !Enum.IsDefined(role) || role == UserRole.SuperAdmin)
                return Results.BadRequest(new { error = "Роль: User или Admin" });

            var (ok, message) = await subs.SetRoleAsync(actor.Value, req.UserId, role, ct);
            return ok ? Results.Ok(new { message }) : Results.BadRequest(new { error = message });
        });

        // Только суперпользователь: журнал действий
        group.MapGet("/audit", async (ClaimsPrincipal p, AppDbContext db, SubscriptionService subs, int? take, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null)
                return Results.Forbid();

            var log = await db.AuditLogs.AsNoTracking()
                .OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(take ?? 100, 1, 500))
                .ToListAsync(ct);
            var ids = log.Select(a => a.ActorUserId)
                .Concat(log.Where(a => a.TargetUserId != null).Select(a => a.TargetUserId!.Value))
                .Distinct().ToList();
            var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Username, ct);
            string Name(long id) => id == 0 ? "Система" : names.TryGetValue(id, out var n) ? n : $"удалён #{id}";
            return Results.Ok(log.Select(a => new
            {
                a.Id, a.Action, a.Details, a.CreatedAt, a.ActorUserId, a.TargetUserId,
                actor = Name(a.ActorUserId),
                target = a.TargetUserId is { } t ? Name(t) : null
            }));
        });

        // Lead-Lag: виртуальный тест, только суперпользователь
        group.MapGet("/leadlag", async (ClaimsPrincipal p, SubscriptionService subs, LeadLagService ll, CancellationToken ct) =>
            await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null ? Results.Forbid() : Results.Ok(ll.Status()));
        group.MapPost("/leadlag/{action}", async (string action, ClaimsPrincipal p, SubscriptionService subs, LeadLagService ll, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null) return Results.Forbid();
            if (action == "start") ll.Start(TimeSpan.FromHours(6));
            else ll.Stop();
            return Results.Ok(ll.Status());
        });

        // Промокоды: только суперпользователь
        group.MapGet("/promos", async (ClaimsPrincipal p, SubscriptionService subs, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null) return Results.Forbid();
            return Results.Ok(await subs.ListPromosAsync(ct));
        });
        group.MapPost("/promos", async (ClaimsPrincipal p, SubscriptionService subs, CreatePromoRequest req, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null) return Results.Forbid();
            var (ok, message, code) = await subs.CreateGeneratedPromoAsync(req.PlanName ?? "", req.DiscountPercent, req.MaxUses ?? 1, req.ValidDays ?? 30, ct);
            return ok ? Results.Ok(new { message, code }) : Results.BadRequest(new { error = message });
        });
        group.MapDelete("/promos/{id:long}", async (ClaimsPrincipal p, SubscriptionService subs, long id, CancellationToken ct) =>
        {
            if (await RequireAsync(p, subs, UserRole.SuperAdmin, ct) is null) return Results.Forbid();
            return await subs.DeletePromoAsync(id, ct) ? Results.Ok(new { message = "Удалён" }) : Results.NotFound(new { error = "Не найден" });
        });

        // Активация промокода: любой вошедший пользователь
        app.MapPost("/api/promo/redeem", async (ClaimsPrincipal p, SubscriptionService subs, RedeemPromoRequest req, CancellationToken ct) =>
        {
            var rawId = p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub");
            if (!long.TryParse(rawId, out var userId)) return Results.Unauthorized();
            var (ok, message) = await subs.RedeemPromoAsync(userId, req.Code, ct);
            return ok ? Results.Ok(new { message }) : Results.BadRequest(new { error = message });
        }).RequireAuthorization().RequireRateLimiting("keys");

        return group;
    }

    /// <summary>Возвращает id пользователя, если его роль не ниже требуемой, иначе null.</summary>
    private static async Task<long?> RequireAsync(ClaimsPrincipal p, SubscriptionService subs, UserRole min, CancellationToken ct)
    {
        var rawId = p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub");
        if (!long.TryParse(rawId, out var userId)) return null;
        return await subs.GetRoleAsync(userId, ct) >= min ? userId : null;
    }
}

public sealed record GrantPlanRequest(string? TargetUser, string PlanName, long? UserId = null);
public sealed record RevokePlanRequest(long UserId);
public sealed record SetRoleRequest(long UserId, string Role);
public sealed record CreatePromoRequest(string? PlanName, decimal DiscountPercent, int? MaxUses = null, int? ValidDays = null);
public sealed record RedeemPromoRequest(string? Code);
