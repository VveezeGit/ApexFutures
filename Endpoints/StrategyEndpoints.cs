using System.Security.Claims;
using ApexFutures.Data;
using ApexFutures.Services;
using ApexFutures.Strategies;
using ApexFutures.Trading;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Endpoints;

public static class StrategyEndpoints
{
    public static void MapStrategyEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/strategies").RequireAuthorization();

        api.MapGet("", async (ClaimsPrincipal principal, AppDbContext db, StrategySettingsService settings,
            StrategyCoordinator coordinator, SubscriptionService subs, CancellationToken ct) =>
        {
            var userId = await UserIdAsync(principal, db, ct);
            if (userId <= 0) return Results.Unauthorized();
            var plus = await subs.GetTierAsync(userId, ct) >= SubscriptionService.TierPlus;
            return Results.Ok(View(settings.Get(userId), coordinator, userId, plus));
        });

        api.MapPost("/{key}", async (string key, StrategyChange change, ClaimsPrincipal principal, AppDbContext db,
            StrategySettingsService settings, StrategyCoordinator coordinator, SubscriptionService subs, CancellationToken ct) =>
        {
            var userId = await UserIdAsync(principal, db, ct);
            if (userId <= 0) return Results.Unauthorized();
            var plus = await subs.GetTierAsync(userId, ct) >= SubscriptionService.TierPlus;
            if (!plus && (change.Preset is not null || change.Params is not null || change.Priority is not null))
                return Results.Json(new { error = "Пресеты и параметры доступны с ApexFutures+" }, statusCode: 403);
            var result = await settings.UpdateAsync(userId, key, change, ct);
            return result.Status == 200
                ? Results.Ok(View(result.Set, coordinator, userId, plus))
                : Results.Json(new { error = result.Error }, statusCode: result.Status);
        });

        app.MapPost("/api/risk", async (RiskChange change, ClaimsPrincipal principal, AppDbContext db,
            StrategySettingsService settings, StrategyCoordinator coordinator, SubscriptionService subs, CancellationToken ct) =>
        {
            var userId = await UserIdAsync(principal, db, ct);
            if (userId <= 0) return Results.Unauthorized();
            var plus = await subs.GetTierAsync(userId, ct) >= SubscriptionService.TierPlus;
            var result = await settings.UpdateRiskAsync(userId, change, ct);
            return result.Status == 200
                ? Results.Ok(View(result.Set, coordinator, userId, plus))
                : Results.Json(new { error = result.Error }, statusCode: result.Status);
        }).RequireAuthorization();
    }

    private static object View(UserStrategySet set, StrategyCoordinator coordinator, long userId, bool canCustomize) => new
    {
        revision = set.Revision,
        canCustomize,
        paperTrade = set.PaperTrade,
        stopNewEntries = set.StopNewEntries,
        maxOpenPositions = set.MaxOpenPositions,
        strategies = StrategyProfiles.Specs.Select(pair =>
        {
            var item = set.Strategies[pair.Key];
            // Дополнительные singleton-детекторы пока не подключены к пользовательскому
            // ордерному контуру. Не показываем PAPER как исполнение, которого нет.
            var execEnabled = pair.Key == StrategyProfiles.Btc;
            var status = !item.Enabled
                ? "Выключена"
                : execEnabled
                    ? "Активна"
                    : "Сбор сигналов · без ордеров";
            return new
            {
                key = pair.Key,
                name = StrategyProfiles.Names[pair.Key],
                enabled = item.Enabled,
                preset = item.Preset,
                priority = item.Priority,
                status,
                executionEnabled = execEnabled,
                @params = pair.Value.Select(s => new
                {
                    key = s.Key, label = s.Label, min = s.Min, max = s.Max, value = item.Params[s.Key]
                })
            };
        }),
        decisions = coordinator.GetHistory(20)
    };

    private static async Task<long> UserIdAsync(ClaimsPrincipal p, AppDbContext db, CancellationToken ct)
    {
        if (!long.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub"), out var id) || id <= 0)
            return 0;
        return await db.Users.AsNoTracking().AnyAsync(u => u.Id == id, ct) ? id : 0;
    }
}
