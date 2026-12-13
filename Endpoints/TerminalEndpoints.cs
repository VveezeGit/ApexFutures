using System.Security.Claims;
using System.Security.Cryptography;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Exchange;
using ApexFutures.Quant;
using ApexFutures.Services;
using ApexFutures.Trading;
using ApexFutures.Strategies;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;

namespace ApexFutures.Endpoints;

public static class TerminalEndpoints
{
    private static readonly string[] AllowedRanks = ["ZN", "SS", "S+", "S", "A"];
    private static readonly string[] AllowedModes = ["ZScore"];

    public static RouteGroupBuilder MapTerminalEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/state", GetStateAsync);
        api.MapPost("/control", UpdateControlAsync);
        api.MapPost("/settings", UpdateSettingsAsync);
        api.MapGet("/logs", GetLogsAsync);
        api.MapPost("/logs/clear", ClearLogsAsync);
        api.MapPost("/budget/reset", ResetBudgetAsync);
        api.MapPost("/paper/test-signal", TestPaperSignalAsync);
        api.MapPost("/signals/{id}/accept", AcceptSignalAsync);
        api.MapPost("/signals/{id}/skip", SkipSignalAsync);
        api.MapPost("/positions/{symbol}/close", ClosePositionAsync);
        api.MapGet("/trades", GetTradesAsync);
        api.MapGet("/plans", GetPlansAsync);

        api.MapGet("/profile", GetProfileAsync);
        api.MapPost("/profile/keys", SaveKeysAsync).RequireRateLimiting("keys");
        api.MapPost("/profile/keys/clear", ClearKeysAsync).RequireRateLimiting("keys");
        api.MapPost("/profile/reveal", RevealKeysAsync).RequireRateLimiting("keys");
        api.MapPost("/telegram/link-code", CreateTelegramLinkCodeAsync);

        api.MapPost("/backtest", RunBacktestAsync).RequireRateLimiting("backtest");
        api.MapGet("/backtest/result", GetBacktestResultAsync);
        api.MapDelete("/backtest", CancelBacktest);
        api.MapPost("/backtest/sweep", RunBacktestSweepAsync).RequireRateLimiting("backtest");
        api.MapPost("/backtest/export", ExportBacktestAsync);
        api.MapGet("/backtest/sweep/result", GetSweepResultAsync);

        return api;
    }

    private static async Task<IResult> GetStateAsync(
        ClaimsPrincipal principal,
        AppDbContext db,
        BybitWebSocketFeed feed,
        TraderRegistry registry,
        SubscriptionService subs,
        ImpulseReversalOptions impulseOptions,
        PostFundingReactionOptions fundingOptions,
        RangeExpansionOptions rangeOptions,
        ImpulseReversalStrategy impulseStrategy,
        PostFundingReactionStrategy fundingStrategy,
        RangeExpansionStrategy rangeStrategy,
        StrategyCoordinator strategyCoordinator,
        StrategySettingsService strategySettings,
        CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        var tier = await subs.GetTierAsync(userId, ct);
        var hasAccess = true;
        var isAdmin = await subs.IsAdminUserAsync(userId, ct);
        var tgBound = await db.UserSettings.AsNoTracking()
            .AnyAsync(s => s.UserId == userId && s.TelegramChatId != null && s.TelegramChatId != "", ct);

        // Страховка тиров: подписка понижена/истекла — возвращаем DEMO/LIVE в PAPER и сохраняем.
        if ((session.Mode == TradingMode.Live && tier < SubscriptionService.TierPro) || (session.Mode == TradingMode.Demo && tier < SubscriptionService.TierStart))
        {
            session.SetTradingMode(TradingMode.Paper);
            var stHeal = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId, ct);
            if (stHeal is not null && stHeal.TradingMode != TradingMode.Paper)
            {
                stHeal.TradingMode = TradingMode.Paper;
                stHeal.IsPaperTrading = true;
                await db.SaveChangesAsync(ct);
            }
        }

        session.ApplyPlan(tier >= SubscriptionService.TierPlus);

        var lastTickSec = feed.LastTickAt == default ? -1 : (int)(DateTime.UtcNow - feed.LastTickAt).TotalSeconds;

        var positions = session.GetOpenPositions().Values.Select(p =>
        {
            var cur = session.GetLastPrice(p.Symbol);
            var buy = string.Equals(p.Side, "Buy", StringComparison.OrdinalIgnoreCase);
            decimal? unrealizedPnl = null;
            decimal? unrealizedPnlR = null;

            if (cur > 0)
            {
                unrealizedPnl = Math.Round((buy ? cur - p.EntryPrice : p.EntryPrice - cur) * p.Quantity, 4);
                var riskDist = p.InitialRiskDistance > 0 ? p.InitialRiskDistance : Math.Abs(p.EntryPrice - p.StopLoss);
                if (riskDist > 0)
                {
                    unrealizedPnlR = Math.Round(buy ? (cur - p.EntryPrice) / riskDist : (p.EntryPrice - cur) / riskDist, 2);
                }
            }

            return new
            {
                p.OrderId,
                p.Symbol,
                p.Side,
                p.Quantity,
                p.EntryPrice,
                p.StopLoss,
                p.TakeProfit,
                p.Rank,
                p.Reason,
                p.Confidence,
                p.OpenedAt,
                p.IsPaper,
                tradingMode = p.IsPaper ? "PAPER" : session.Mode.ToString().ToUpperInvariant(),
                p.PartialTaken,
                currentPrice = cur > 0 ? cur : (decimal?)null,
                unrealizedPnl,
                unrealizedPnlR
            };
        }).ToList();

        return Results.Ok(new
        {
            node = "SINGAPORE",
            wsConnected = feed.IsConnected,
            lastTickSec,
            lastTradeSec = feed.LastTradeAt == default ? (double?)null : Math.Max(0, (DateTime.UtcNow - feed.LastTradeAt).TotalSeconds),
            lastTickerSec = feed.LastTickerAt == default ? (double?)null : Math.Max(0, (DateTime.UtcNow - feed.LastTickerAt).TotalSeconds),
            wsSuccessfulConnections = feed.SuccessfulConnections,
            wsLastConnectedAt = feed.LastConnectedAt,
            wsLastError = feed.LastConnectionError,
            strategyModules = new[]
            {
                new { key = "btcDeviation", name = "Отклонение относительно BTC", enabled = session.IsScannerActive, signals = (long?)null, executionEnabled = true },
                new { key = "impulseReversal", name = "Импульсный разворот", enabled = strategySettings.Get(userId).Strategies["impulseReversal"].Enabled, signals = (long?)impulseStrategy.Stats.Signals, executionEnabled = false },
                new { key = "postFundingReaction", name = "Постфандинговая реакция", enabled = strategySettings.Get(userId).Strategies["postFundingReaction"].Enabled, signals = (long?)fundingStrategy.Stats.Signals, executionEnabled = false },
                new { key = "rangeExpansion", name = "Пробой сжатого диапазона", enabled = strategySettings.Get(userId).Strategies["rangeExpansion"].Enabled, signals = (long?)rangeStrategy.Stats.Signals, executionEnabled = false }
            },
            coordinatorHistory = strategyCoordinator.GetHistory(userId, 100),
            tgBound,
            isAdmin,
            hasAccess,
            tier,
            tierName = SubscriptionService.TierName(tier),
            caps = SubscriptionService.Caps(tier),
            mode = session.Mode.ToString().ToUpperInvariant(),
            tradingMode = session.Mode.ToString().ToUpperInvariant(),
            liveMode = session.IsLive,
            hasLiveKeys = session.HasLiveClient,
            hasDemoKeys = session.HasDemoClient,
            useMakerEntry = session.UseMakerEntry,
            hasKeys = session.HasTradeClient,
            isRunning = session.IsScannerActive,
            isAutoMode = session.IsAutoMode,
            timeframePair = session.TimeframePair,
            minRank = session.MinRank,
                        targetRr = session.TargetRr, strategyMode = session.Filters.Mode,
            zEntry = session.Filters.ZEntry,
            zMax = session.Filters.ZMax,
            zWindow = session.Filters.ZWindow,
            btcMoveMax = session.Filters.BtcMoveMax,
            regimeMaxPhi = session.Filters.RegimeMaxPhi,
            btcTrendMax = session.Filters.BtcTrendMax,
            betaAdjust = session.Filters.BetaAdjust,
            shortOnly = session.Filters.ShortOnly,
            scanLog = session.ScanLogSnapshot().Select(x => new { t = x.T, text = x.Text }).ToArray(),
            scan = new { lastUtc = session.LastScanUtc, symbols = session.LastScanSymbols, bestAbsZ = Math.Round(session.BestAbsZ, 2), bestSymbol = session.BestZSymbol, topCandidates = session.TopCandidates, pause = session.PauseNote, blocked = session.BlockedSymbols.Where(x => x.Value > DateTime.UtcNow).Select(x => x.Key).ToArray() },
            riskUsdt = session.RiskUsdt,
            autoRiskMode = session.AutoRiskMode,
            dailyLossLimitOn = session.DailyLossLimitOn,
            riskBudgetUsdt = session.RiskBudgetUsdt,
            baseRiskPct = session.BaseRiskPct,
            budgetPnl = Math.Round(await session.GetBudgetPnlAsync(ct), 2),
            partialCloseFraction = session.Filters.PartialCloseFraction,
            partialTakeProfitR = session.Filters.PartialTakeProfitR,
            moveStopToBeAfterPartial = session.Filters.MoveStopToBeAfterPartial,
            filters = new
            {
                orderBook = session.Filters.UseOrderBook,
                rsi = session.Filters.UseRsi
            },
            pendingSignal = session.GetLatestPendingSignal(),
            positions
        });
    }

    private static async Task<IResult> UpdateControlAsync(
        ClaimsPrincipal principal,
        AppDbContext db,
        BybitOptions options,
        TraderRegistry registry,
        SubscriptionService subs,
        ControlRequest req,
        CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        var tier = await subs.GetTierAsync(userId, ct);

        var settings = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId, ct);
        var needSave = false;

        TradingMode? requested = null;
        if (!string.IsNullOrWhiteSpace(req.TradingMode))
        {
            if (!Enum.TryParse<TradingMode>(req.TradingMode.Trim(), ignoreCase: true, out var parsed))
                return Results.BadRequest(new { error = "Неизвестный режим торговли" });
            requested = parsed;
        }
        else if (req.LiveMode.HasValue)
        {
            requested = req.LiveMode.Value ? TradingMode.Live : TradingMode.Paper;
        }

        if (requested is { } mode)
        {
            if (mode == TradingMode.Demo && tier < SubscriptionService.TierStart)
                return Results.Json(new { error = "Нужна подписка (вкладка «Профиль»)" }, statusCode: StatusCodes.Status403Forbidden);
            if (mode == TradingMode.Live && tier < SubscriptionService.TierPro)
                return Results.Json(new { error = "Реальный счёт доступен с тарифа BEGINNER" }, statusCode: StatusCodes.Status403Forbidden);
            if (mode != TradingMode.Paper && !options.TradingEnabled)
                return Results.BadRequest(new { error = "Торговля на бирже отключена на сервере (TRADING_ENABLED=false)" });
            if (mode == TradingMode.Live && !session.HasLiveClient)
                return Results.BadRequest(new { error = "Сначала сохраните live API-ключи Bybit в профиле" });
            if (mode == TradingMode.Demo && !session.HasDemoClient)
                return Results.BadRequest(new { error = "Сначала сохраните demo API-ключи Bybit в профиле" });

            session.SetTradingMode(mode);
            if (settings is not null)
            {
                settings.TradingMode = mode;
                settings.IsPaperTrading = mode == TradingMode.Paper;
                needSave = true;
            }
        }

        if (req.IsRunning.HasValue)
            {
            if (req.IsRunning.Value && !session.IsScannerActive) session.OnScannerStartedByUser();
            session.IsScannerActive = req.IsRunning.Value;
            if (settings is not null)
            {
                settings.IsScannerRunning = req.IsRunning.Value;
                needSave = true;
            }
        }

        if (req.IsAutoMode.HasValue)
        {
            session.IsAutoMode = req.IsAutoMode.Value;
            if (settings is not null)
            {
                settings.PrefsJson = session.ToPrefsJson();
                needSave = true;
            }
        }

        if (needSave)
            await db.SaveChangesAsync(ct);

        return Results.Ok(new
        {
            isRunning = session.IsScannerActive,
            isAutoMode = session.IsAutoMode,
            liveMode = session.IsLive,
            tradingMode = session.Mode.ToString().ToUpperInvariant()
        });
    }

    private static async Task<IResult> UpdateSettingsAsync(
        ClaimsPrincipal principal,
        AppDbContext db,
        TraderRegistry registry,
        SubscriptionService subs,
        SettingsRequest req,
        CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        var tier = await subs.GetTierAsync(userId, ct);
        if (tier < SubscriptionService.TierPlus)
            req = req with { PartialCloseFraction = null, PartialTakeProfitR = null, MoveStopToBeAfterPartial = null, DailyLossLimitOn = false,
                TimeframePair = null, MinRank = null, OrderBook = null, Rsi = null, ZEntry = null, ZMax = null, ZWindow = null,
                BtcMoveMax = null, RegimeMaxPhi = null, BtcTrendMax = null, BetaAdjust = null, ShortOnly = null };

        if (!string.IsNullOrWhiteSpace(req.TimeframePair) && Timeframes.AllowedPairs.Contains(req.TimeframePair))
            session.TimeframePair = req.TimeframePair;

        if (!string.IsNullOrWhiteSpace(req.MinRank))
        {
            var rank = req.MinRank.Trim().ToUpperInvariant();
            if (AllowedRanks.Contains(rank)) session.MinRank = rank;
        }

        if (req.TargetRr is > 0 and <= 10)
            session.TargetRr = req.TargetRr.Value;

        if (req.UseMakerEntry.HasValue)
            session.UseMakerEntry = req.UseMakerEntry.Value;

        session.Filters = session.Filters with
        {
            UseOrderBook = req.OrderBook ?? session.Filters.UseOrderBook,
            UseRsi = req.Rsi ?? session.Filters.UseRsi,
            PartialCloseFraction = req.PartialCloseFraction is >= 0m and <= 0.9m ? req.PartialCloseFraction.Value : session.Filters.PartialCloseFraction,
            PartialTakeProfitR = req.PartialTakeProfitR is >= 0.5m and <= 5m ? req.PartialTakeProfitR.Value : session.Filters.PartialTakeProfitR,
            MoveStopToBeAfterPartial = req.MoveStopToBeAfterPartial ?? session.Filters.MoveStopToBeAfterPartial,
            Mode = AllowedModes.Contains(req.Mode ?? "") ? req.Mode! : session.Filters.Mode,
            ZEntry = req.ZEntry is >= 1.5m and <= 4m ? req.ZEntry.Value : session.Filters.ZEntry,
            ZWindow = req.ZWindow is >= QuantScalpStrategy.ZWindowMin and <= QuantScalpStrategy.ZWindowMax ? req.ZWindow.Value : session.Filters.ZWindow,
            BtcMoveMax = req.BtcMoveMax is >= 0.003m and <= 0.05m ? req.BtcMoveMax.Value : session.Filters.BtcMoveMax,
            RegimeMaxPhi = req.RegimeMaxPhi is >= 0m and <= 0.99m ? req.RegimeMaxPhi.Value : session.Filters.RegimeMaxPhi,
            BtcTrendMax = req.BtcTrendMax is >= 0m and <= 0.2m ? req.BtcTrendMax.Value : session.Filters.BtcTrendMax,
            BetaAdjust = req.BetaAdjust ?? session.Filters.BetaAdjust,
            ShortOnly = req.ShortOnly ?? session.Filters.ShortOnly,
            RiskRewardRatio = session.TargetRr,
                        MinRank = session.MinRank
        };
        // ZMax проверяем после ZEntry: верхняя граница обязана быть выше порога входа хотя бы на 0.5
        var zMaxWanted = req.ZMax is >= 3m and <= 7m ? req.ZMax.Value : session.Filters.ZMax;
        session.Filters = session.Filters with { ZMax = zMaxWanted >= session.Filters.ZEntry + 0.5m ? zMaxWanted : session.Filters.ZEntry + 0.5m };

        if (req.AutoRiskMode.HasValue) session.AutoRiskMode = req.AutoRiskMode.Value;
        if (req.DailyLossLimitOn.HasValue) session.DailyLossLimitOn = req.DailyLossLimitOn.Value;
        if (req.RiskBudgetUsdt is >= 1m and <= 1_000_000m) session.RiskBudgetUsdt = Math.Round(req.RiskBudgetUsdt.Value, 2);
        if (req.BaseRiskPct is >= 0.5m and <= 25m) session.BaseRiskPct = req.BaseRiskPct.Value;

        var riskChanged = req.RiskUsdt is >= 0.5m and <= 10_000m;
        if (riskChanged)
            session.SetRiskUsdt(Math.Round(req.RiskUsdt!.Value, 2));

        var settings = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId, ct);
        if (settings is not null)
        {
            if (riskChanged) settings.RiskPerTrade = session.RiskUsdt;
            settings.PrefsJson = session.ToPrefsJson();
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new { ok = true });
    }

    private static async Task<IResult> TestPaperSignalAsync(ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        var (ok, message) = await session.TriggerTestPaperSignalAsync(ct);
        return ok ? Results.Ok(new { message }) : Results.BadRequest(new { error = message });
    }

    private static async Task<IResult> ResetBudgetAsync(ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        session.ResetBudget();
        var settings = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (settings is not null)
        {
            settings.PrefsJson = session.ToPrefsJson();
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(new { ok = true });
    }

    private static async Task<IResult> AcceptSignalAsync(string id, ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, SubscriptionService subs, CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        session.ApplyPlan(await subs.HasPlusAsync(userId, ct));
        var (ok, message) = await session.AcceptPendingSignalAsync(id, ct);
        return ok ? Results.Ok(new { message }) : Results.NotFound(new { error = message });
    }

    private static async Task<IResult> SkipSignalAsync(string id, ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        session.SkipPendingSignal(id);
        return Results.Ok(new { message = "Сигнал пропущен" });
    }

    // ---------- Журнал сканера (общий кольцевой буфер на сервере) ----------

    private static async Task<IResult> GetLogsAsync(
        ClaimsPrincipal principal,
        AppDbContext db,
        ScannerLogService logs,
        string? category,
        string? symbol,
        int limit = 200,
        CancellationToken ct = default)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        ScannerLogCategory? cat = (category ?? "ALL").Trim().ToUpperInvariant() switch
        {
            "ERROR" => ScannerLogCategory.Error,
            "ACTION" => ScannerLogCategory.Action,
            "SCANNER" => ScannerLogCategory.Scanner,
            _ => null // ALL
        };

        var entries = logs.Query(cat, symbol, limit);
        return Results.Ok(new
        {
            total = logs.Count,
            entries = entries.Select(e => new
            {
                e.Id,
                timestamp = e.Timestamp,
                category = e.Category.ToString(),
                e.Symbol,
                e.Message
            }).ToArray()
        });
    }

    private static async Task<IResult> ClearLogsAsync(
        ClaimsPrincipal principal,
        AppDbContext db,
        ScannerLogService logs,
        CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();
        logs.Clear();
        return Results.Ok(new { ok = true, message = "Журнал очищен" });
    }

    private static async Task<IResult> ClosePositionAsync(string symbol, ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, CancellationToken ct)
    {
        var userId = await ValidateUserIdAsync(principal, db, ct);
        if (userId <= 0) return Results.Unauthorized();

        var session = await registry.GetAsync(userId, ct);
        var clean = symbol.ToUpperInvariant();
        await session.ClosePositionAsync(clean, "Manual", ct: ct);
return Results.Ok(new { message = $"Позиция {clean} закрыта" });
}
private static async Task<IResult> GetTradesAsync(ClaimsPrincipal principal, AppDbContext db, int limit = 50, CancellationToken ct = default)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
var list = await db.Trades.AsNoTracking()
.Where(t => t.UserId == userId)
.OrderByDescending(t => t.ClosedAt ?? t.OpenedAt)
.Take(Math.Clamp(limit, 1, 500))
.Select(t => new
{
t.Id,
t.Symbol,
t.Side,
t.Qty,
t.Entry,
t.Exit,
t.Pnl,
t.OpenedAt,
t.ClosedAt,
t.Reason,
t.Rank,
t.IsPaper,
t.TradingMode
})
.ToListAsync(ct);
return Results.Ok(list.Select(t => new
{
t.Id, t.Symbol, t.Side, t.Qty, t.Entry, t.Exit, t.Pnl, t.OpenedAt, t.ClosedAt, t.Reason, t.Rank, t.IsPaper,
tradingMode = t.TradingMode.ToString().ToUpperInvariant()
}));
}
private static async Task<IResult> GetPlansAsync(AppDbContext db, CancellationToken ct)
{
var plans = await db.SubscriptionPlans.AsNoTracking()
.Where(p => p.IsActive && !p.IsHidden)
.OrderBy(p => p.PriceRUB)
.ToListAsync(ct);
return Results.Ok(plans);
}
private static async Task<IResult> GetProfileAsync(
ClaimsPrincipal principal,
AppDbContext db,
IConfiguration config,
TraderRegistry registry,
SubscriptionService subs,
CancellationToken ct)
{
var userId = GetUserId(principal);
if (userId <= 0) return Results.Unauthorized();
var user = await db.Users.AsNoTracking()
.Include(u => u.Settings)
.Include(u => u.Plan)
.FirstOrDefaultAsync(u => u.Id == userId, ct);
if (user is null) return Results.Unauthorized();
var session = await registry.GetAsync(userId, ct);
var role = subs.EffectiveRole(user);
var isAdmin = role >= UserRole.Admin;
var tier = await subs.GetTierAsync(userId, ct);
var hasAccess = true;
var planTitle = isAdmin
? (role == UserRole.SuperAdmin ? "ApexFutures+ · SUPERADMIN" : "ApexFutures+ · ADMIN")
: user.IsLifetime
? "ApexFutures+ (бессрочно)"
: user.HasActiveSubscription
? $"{user.Plan?.PlanName} (до {user.PlanExpiresAt:dd.MM})"
: tier > SubscriptionService.TierNone ? "ApexFutures+"
: user.PlanExpiresAt is not null ? "БЕСПЛАТНЫЙ (подписка истекла)" : "БЕСПЛАТНЫЙ";
// Только закрытые сделки текущего режима с известным результатом; частичные закрытия и остаток
// одной позиции (одинаковые Symbol/Side/OpenedAt) складываются в одну сделку.
var curMode = session.Mode;
var rows = await db.Trades.AsNoTracking()
.Where(t => t.UserId == userId && t.ClosedAt != null && t.Pnl != null && t.TradingMode == curMode)
.Select(t => new { t.Symbol, t.Side, t.OpenedAt, Pnl = t.Pnl!.Value })
.ToListAsync(ct);
var pnls = rows
.GroupBy(t => new { t.Symbol, t.Side, t.OpenedAt })
.Select(g => g.Sum(x => x.Pnl))
.ToList();
var total = pnls.Count;
var wins = pnls.Count(p => p > 0);
var winRate = total > 0 ? Math.Round(100.0 * wins / total, 1) : 0.0;
var risk = session.BaseRiskForR;
var netRr = total > 0 ? Math.Round((double)(pnls.Sum() / risk), 1) : 0.0;
return Results.Ok(new
{
username = user.Username,
isAdmin,
plan = planTitle,
hasAccess,
tier,
tierName = SubscriptionService.TierName(tier),
caps = SubscriptionService.Caps(tier),
winRate,
tradesCount = total,
netRr,
targetRr = session.TargetRr, strategyMode = session.Filters.Mode,
hasApiKey = user.Settings?.ApiKeyEncrypted is { Length: > 0 },
hasDemoApiKey = user.Settings?.DemoApiKeyEncrypted is { Length: > 0 },
tradingMode = session.Mode.ToString().ToUpperInvariant(),
hasApiSecret = user.Settings?.ApiSecretEncrypted is { Length: > 0 },
hasTgChat = !string.IsNullOrWhiteSpace(user.Settings?.TelegramChatId),
tgBotUsername = config["TG_BOT_USERNAME"],
role = role.ToString()
});
}
private static async Task<IResult> SaveKeysAsync(
ClaimsPrincipal principal,
AppDbContext db,
EncryptionService crypto,
BybitOptions options,
TraderRegistry registry,
SaveKeysRequest req,
CancellationToken ct)
{
var userId = GetUserId(principal);
if (userId <= 0) return Results.Unauthorized();
var user = await db.Users.Include(u => u.Settings).FirstOrDefaultAsync(u => u.Id == userId, ct);
if (user is null) return Results.Unauthorized();
var isDemoKey = string.Equals(req.Kind, "demo", StringComparison.OrdinalIgnoreCase);
var key = req.BybitApiKey?.Trim();
var secret = req.BybitApiSecret?.Trim();
if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
return Results.BadRequest(new { error = "Укажите и API Key, и API Secret" });
// Ключ с правом вывода средств не принимаем: боту оно не нужно, а утечка стоила бы денег.
try
{
    using var check = new BybitRestClient(options with { ApiKey = key, ApiSecret = secret, Demo = isDemoKey, Testnet = isDemoKey ? false : options.Testnet });
    var info = await check.GetApiKeyInfoAsync(ct);
    var withdraw = info?["permissions"]?["Wallet"]?.AsArray()
        .Any(x => string.Equals(x?.GetValue<string>(), "Withdraw", StringComparison.OrdinalIgnoreCase)) ?? false;
    if (withdraw)
        return Results.BadRequest(new { error = "У ключа включено право Withdraw. Создайте новый ключ только с правами на торговлю (без вывода средств)." });
}
catch (Exception ex) when (ex is not OperationCanceledException) { /* проверку сделает probe ниже */ }

user.Settings ??= new UserSettings { UserId = user.Id };
var (cipher, salt) = crypto.Encrypt(key);
if (isDemoKey)
{
    user.Settings.DemoApiEncryptionSalt = salt;
    user.Settings.DemoApiKeyEncrypted = cipher;
    user.Settings.DemoApiSecretEncrypted = crypto.EncryptWithSalt(secret, salt);
}
else
{
    user.Settings.ApiEncryptionSalt = salt;
    user.Settings.ApiKeyEncrypted = cipher;
    user.Settings.ApiSecretEncrypted = crypto.EncryptWithSalt(secret, salt);
}
user.UpdatedAt = DateTime.UtcNow;
await db.SaveChangesAsync(ct);
await registry.RefreshCredentialsAsync(userId, ct);
var verified = false;
string? warning = null;
try
{
using var probe = new BybitRestClient(options with { ApiKey = key, ApiSecret = secret, Demo = isDemoKey, Testnet = isDemoKey ? false : options.Testnet });
await probe.GetWalletBalanceAsync(ct);
verified = true;
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
warning = ex.Message;
}
return Results.Ok(new
{
message = verified ? "Ключи сохранены и проверены на бирже" : "Ключи сохранены, но проверка на бирже не прошла",
verified,
warning
});
}
private static async Task<IResult> ClearKeysAsync(ClaimsPrincipal principal, AppDbContext db, TraderRegistry registry, ClearKeysRequest req, CancellationToken ct)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
var settings = await db.UserSettings.FirstOrDefaultAsync(s => s.UserId == userId, ct);
if (settings is null) return Results.Ok(new { message = "Ключей нет" });
if (string.Equals(req?.Kind, "demo", StringComparison.OrdinalIgnoreCase))
{
    settings.DemoApiKeyEncrypted = null;
    settings.DemoApiSecretEncrypted = null;
    settings.DemoApiEncryptionSalt = null;
    if (settings.TradingMode == TradingMode.Demo) { settings.TradingMode = TradingMode.Paper; settings.IsPaperTrading = true; }
}
else
{
    settings.ApiKeyEncrypted = null;
    settings.ApiSecretEncrypted = null;
    settings.ApiEncryptionSalt = null;
    if (settings.TradingMode == TradingMode.Live) { settings.TradingMode = TradingMode.Paper; settings.IsPaperTrading = true; }
}
await db.SaveChangesAsync(ct);
await registry.RefreshCredentialsAsync(userId, ct);
return Results.Ok(new { message = "Ключи удалены" });
}
private static async Task<IResult> RevealKeysAsync(
ClaimsPrincipal principal,
AppDbContext db,
EncryptionService crypto,
RevealRequest req,
CancellationToken ct)
{
var userId = GetUserId(principal);
if (userId <= 0) return Results.Unauthorized();
var user = await db.Users.AsNoTracking().Include(u => u.Settings).FirstOrDefaultAsync(u => u.Id == userId, ct);
if (user is null) return Results.Unauthorized();
var hash = Rfc2898DeriveBytes.Pbkdf2(req.Password ?? "", user.Salt, 100_000, HashAlgorithmName.SHA256, 32);
if (!CryptographicOperations.FixedTimeEquals(hash, user.PasswordHash))
return Results.Json(new { error = "Неверный пароль" }, statusCode: StatusCodes.Status403Forbidden);
var apiKey = "Не задан";
if (user.Settings?.ApiKeyEncrypted is { Length: > 0 } enc && user.Settings.ApiEncryptionSalt is { Length: > 0 } salt)
apiKey = crypto.Decrypt(enc, salt);
var tgChat = string.IsNullOrWhiteSpace(user.Settings?.TelegramChatId) ? "Не привязан" : user.Settings!.TelegramChatId!;
return Results.Ok(new { bybitApiKey = apiKey, telegramChat = tgChat });
}
private static async Task<IResult> CreateTelegramLinkCodeAsync(ClaimsPrincipal principal, IConfiguration config, SubscriptionService subs, CancellationToken ct)
{
var userId = GetUserId(principal);
if (userId <= 0) return Results.Unauthorized();
var code = await subs.CreateTelegramLinkCodeAsync(userId, ct);
if (code is null) return Results.Unauthorized();
return Results.Ok(new
{
code,
minutes = 10,
bot = config["TG_BOT_USERNAME"],
botEnabled = !string.IsNullOrWhiteSpace(config["TG_BOT_TOKEN"])
});
}
private sealed class BtJob { public volatile string Status = "running"; public object? Report; public object? Used; public string? Error; public DateTime At = DateTime.UtcNow; public readonly CancellationTokenSource Cts = new(TimeSpan.FromMinutes(10)); }
private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, CancellationTokenSource> SweepJobs = new();

private static IResult CancelBacktest(ClaimsPrincipal principal)
{
var userId = GetUserId(principal);
if (userId <= 0) return Results.Unauthorized();
if (BtJobs.TryRemove(userId, out var job)) job.Cts.Cancel();
return Results.Ok(new { ok = true });
}
private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, BtJob> BtJobs = new();

// Бэктест идёт в фоне на сервере: если экран выключили или Mini App свернули, результат не теряется (клиент забирает его через /backtest/result).
private static async Task<IResult> RunBacktestAsync(
    ClaimsPrincipal principal,
    AppDbContext db,
    BacktestEngine engine,
    TraderRegistry registry,
    SubscriptionService subs,
    StrategySettingsService strategySettings,
    ILoggerFactory loggerFactory,
    CancellationToken ct)
{
    var logger = loggerFactory.CreateLogger(nameof(TerminalEndpoints));
    var userId = await ValidateUserIdAsync(principal, db, ct);
    if (userId <= 0) return Results.Unauthorized();
    try
    {
        if (!await subs.HasAccessAsync(userId, ct))
            return Results.Json(new { error = "Бэктест доступен по активной подписке" }, statusCode: StatusCodes.Status403Forbidden);
        if (BtJobs.TryGetValue(userId, out var cur) && cur.Status == "running" && DateTime.UtcNow - cur.At < TimeSpan.FromMinutes(10))
            return Results.Ok(new { started = true, already = true });

        var session = await registry.GetAsync(userId, ct);
        var pair = Timeframes.IsAllowed(session.TimeframePair) ? session.TimeframePair : Timeframes.DefaultPair;
        var filters = session.Filters;
        var maker = session.UseMakerEntry;
        var strategies = strategySettings.Get(userId);
        var job = new BtJob();
        job.Used = new { pair, zEntry = filters.ZEntry, zMax = filters.ZMax, zWindow = filters.ZWindow, btcMoveMax = filters.BtcMoveMax, regimeMaxPhi = filters.RegimeMaxPhi, btcTrendMax = filters.BtcTrendMax, minRank = filters.MinRank, shortOnly = filters.ShortOnly };
        BtJobs[userId] = job;
        _ = Task.Run(async () =>
        {
            try
            {
                job.Report = await engine.RunAsync(pair, filters, job.Cts.Token, useMakerEntry: maker, strategies: strategies);
                job.Status = "done";
            }
            catch (OperationCanceledException)
            {
                job.Error = "Бэктест отменён или превышено время ожидания.";
                job.Status = "error";
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Backtest failed for user {UserId} / {Pair}", userId, pair);
                job.Error = "Не удалось выполнить бэктест. Проверьте доступность Bybit и повторите запуск.";
                job.Status = "error";
            }
            finally { job.At = DateTime.UtcNow; }
        });
        return Results.Ok(new { started = true });
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogError(ex, "Could not start backtest for user {UserId}", userId);
        return Results.Json(new { error = "Не удалось запустить бэктест. Проверьте настройки торговой сессии и повторите попытку." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
private static async Task<IResult> GetBacktestResultAsync(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
if (!BtJobs.TryGetValue(userId, out var job) || DateTime.UtcNow - job.At > TimeSpan.FromMinutes(30))
return Results.Ok(new { status = "none" });
return job.Status switch
{
"done" => Results.Ok(new { status = "done", report = job.Report, used = job.Used }),
"error" => Results.Ok(new { status = "error", error = job.Error }),
_ => Results.Ok(new { status = "running" })
};
}
private static async Task<IResult> RunBacktestSweepAsync(
ClaimsPrincipal principal,
AppDbContext db,
BacktestEngine engine,
TraderRegistry registry,
SubscriptionService subs,
StrategySettingsService strategySettings,
ILoggerFactory loggerFactory,
bool maker = false,
CancellationToken ct = default)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
if (!await subs.HasAccessAsync(userId, ct))
return Results.Json(new { error = "Бэктест доступен по активной подписке" }, statusCode: StatusCodes.Status403Forbidden);
var session = await registry.GetAsync(userId, ct);
// Расчёт идёт в фоне и не зависит от соединения с приложением; повторное нажатие подключается к нему.
var run = new CancellationTokenSource(TimeSpan.FromMinutes(20));
if (!SweepJobs.TryAdd(userId, run)) return Results.Ok(new { started = true, already = true });
SweepErrors.TryRemove(userId, out _);
SweepStarted[userId] = DateTime.UtcNow;
LastSweeps.TryRemove(userId, out _);
var rows = new List<SweepRow>();
var split = DateTime.UtcNow.AddDays(-30); // train = всё до split, test = последние 30 дней
var pair = "1h + 15m";
var rr = Math.Min(session.TargetRr, 1.2m);
var baseF = session.Filters with { BetaAdjust = false, RegimeMaxPhi = 0m, BtcTrendMax = 0m };
var variants = new (string Label, ScalpFilterSettings F)[]
{
    ("Обычный расчёт", baseF),
    ("С учётом силы монеты (β)", baseF with { BetaAdjust = true }),
    ("β + фильтр возврата", baseF with { BetaAdjust = true, RegimeMaxPhi = 0.92m }),
    ("β + фильтр тренда BTC", baseF with { BetaAdjust = true, BtcTrendMax = 0.03m }),
    ("β + оба фильтра", baseF with { BetaAdjust = true, RegimeMaxPhi = 0.92m, BtcTrendMax = 0.03m }),
    ("β + только выгодные входы", baseF with { BetaAdjust = true, MinReversionToRisk = 0.8m }),
    ("β + только сильные отклонения", baseF with { BetaAdjust = true, ZEntry = 3.5m, ZMax = Math.Max(baseF.ZMax, 4.5m) }),
};
_ = Task.Run(async () =>
{
var problems = new List<string>();
void Fail(string part, Exception ex)
{
loggerFactory.CreateLogger(nameof(TerminalEndpoints)).LogError(ex, "Train/Test failed for user {UserId}: {Part}", userId, part);
var cause = ex is AggregateException agg ? agg.GetBaseException() : ex;
problems.Add($"{part}: {cause.GetType().Name}: {cause.Message}");
}
try
{
foreach (var (label, vf) in variants)
{
for (var attempt = 1; ; attempt++)
{
try
{
// Частичные фиксации и безубыток моделируются как в live; без сессионного фильтра, все ранги. Тайм-стоп и Z-выходы как в live.
var cfg = vf with
{
Mode = "ZScore", RiskRewardRatio = rr, MinRank = "-", UseOrderBook = false, UseSessionFilter = false
};
var train = await engine.RunAsync(pair, cfg, run.Token, useMakerEntry: maker, periodToUtc: split);
var test = await engine.RunAsync(pair, cfg, run.Token, useMakerEntry: maker, periodFromUtc: split);
rows.Add(new SweepRow(pair, label, rr, train.TotalTrades, train.ExpectancyR, train.ProfitFactor,
test.TotalTrades, test.ExpectancyR, test.ProfitFactor, test.TotalR, test.MaxDrawdownR));
break;
}
catch (Exception ex) when (!run.IsCancellationRequested)
{
if (attempt < 2)
{
await Task.Delay(TimeSpan.FromSeconds(3), run.Token);
continue;
}
Fail(label, ex);
break;
}
}
}
try
{
// Три дополнительные стратегии: свои параметры пользователя, расчёт по свечам.
var set = strategySettings.Get(userId);
var (candleTrades, loaded, _) = await engine.CandleTradesAsync(set, run.Token);
var candleData = await engine.LoadCandleDataAsync(run.Token);
foreach (var (kind, name, _) in CandleHistory.Kinds)
{
if (loaded == 0 || !candleTrades.TryGetValue(kind, out var list)) continue;
var p = set.Strategies[kind].Params;
AddCandleRow(rows, pair, name + " (ваши настройки)", Math.Round(p["takeProfitPct"] / p["stopLossPct"], 1), list, split);
var from = DateTime.UtcNow.AddDays(-90);
var tuned = CandleHistory.Tune(kind, p, candleData, from, split, run.Token);
if (tuned is not null)
{
AddCandleRow(rows, pair, name + " · подбор: " + tuned.Label, tuned.Rr, tuned.Trades.Where(x => x.Time >= from).ToList(), split);
// Тот же вариант без нового подбора на более старых 90 днях (все сделки в колонке Test).
AddCandleRow(rows, pair, name + " · СТАРЫЕ 90 дней, не участвовали в подборе: " + tuned.Label, tuned.Rr,
tuned.Trades.Where(x => x.Time < from).ToList(), DateTime.MinValue);
}
}
}
catch (Exception ex) when (!run.IsCancellationRequested)
{
Fail("Три стратегии", ex);
}
}
catch (OperationCanceledException ex)
{
Fail("Расчёт остановлен или превышено 20 минут", ex);
}
finally
{
if (rows.Count > 0)
LastSweeps[userId] = (DateTime.UtcNow, rows.OrderByDescending(x => Math.Min(x.TrainExpectancyR, x.TestExpectancyR)).ToList());
if (problems.Count > 0) SweepErrors[userId] = string.Join("; ", problems.Distinct().Take(3));
SweepJobs.TryRemove(new KeyValuePair<long, CancellationTokenSource>(userId, run));
}
});
return Results.Ok(new { started = true });
}

private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> SweepErrors = new();
private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> SweepStarted = new();

private static async Task<IResult> GetSweepResultAsync(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
if (SweepJobs.ContainsKey(userId))
return Results.Ok(new { status = "running", seconds = SweepStarted.TryGetValue(userId, out var at) ? (int)(DateTime.UtcNow - at).TotalSeconds : 0 });
SweepErrors.TryGetValue(userId, out var error);
if (LastSweeps.TryGetValue(userId, out var sweep)) return Results.Ok(new { status = "done", rows = sweep.Rows, warning = error });
return Results.Ok(new { status = error is null ? "none" : "error", error });
}

private static void AddCandleRow(List<SweepRow> rows, string pair, string label, decimal rr, List<CandleTrade> list, DateTime split)
{
var train = list.Where(x => x.Time < split).Select(x => x.R).ToList();
var test = list.Where(x => x.Time >= split).OrderBy(x => x.Time).Select(x => x.R).ToList();
double equity = 0, peak = 0, drawdown = 0;
foreach (var r in test)
{
equity += r;
peak = Math.Max(peak, equity);
drawdown = Math.Max(drawdown, peak - equity);
}
rows.Add(new SweepRow(pair, label, rr, train.Count, Expectancy(train), ProfitFactor(train),
test.Count, Expectancy(test), ProfitFactor(test), Math.Round(test.Sum(), 1), Math.Round(drawdown, 1)));
}

private static double Expectancy(List<double> r) => r.Count == 0 ? 0 : Math.Round(r.Average(), 3);
private static double ProfitFactor(List<double> r)
{
var gain = r.Where(x => x > 0).Sum();
var loss = -r.Where(x => x < 0).Sum();
return loss > 0 ? Math.Round(gain / loss, 2) : gain > 0 ? 99.0 : 0.0;
}

private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTime At, List<SweepRow> Rows)> LastSweeps = new();

// Все результаты одним файлом в личный чат с ботом.
private static async Task<IResult> ExportBacktestAsync(
ClaimsPrincipal principal,
AppDbContext db,
IConfiguration config,
ILoggerFactory loggerFactory,
CancellationToken ct)
{
var userId = await ValidateUserIdAsync(principal, db, ct);
if (userId <= 0) return Results.Unauthorized();
var token = config["TG_BOT_TOKEN"];
if (string.IsNullOrWhiteSpace(token))
return Results.BadRequest(new { error = "Бот на сервере не настроен" });
var chatId = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.TelegramId).FirstOrDefaultAsync(ct);
if (chatId is null)
return Results.BadRequest(new { error = "Сначала привяжите Telegram к аккаунту" });

var sweepRunning = SweepJobs.ContainsKey(userId);
BtJobs.TryGetValue(userId, out var job);
var backtest = job is { Status: "done" } ? job : null;
var hasSweep = LastSweeps.TryGetValue(userId, out var sweep);
SweepErrors.TryGetValue(userId, out var sweepError);
if (backtest is null && !hasSweep && sweepError is null)
return Results.BadRequest(new { error = "Сначала запустите бэктест или Train/Test" });

var json = System.Text.Json.JsonSerializer.Serialize(new
{
createdUtc = DateTime.UtcNow,
backtestUtc = backtest?.At,
settings = backtest?.Used,
backtest = backtest?.Report,
trainTestUtc = hasSweep ? sweep.At : (DateTime?)null,
trainTest = hasSweep ? sweep.Rows : null,
trainTestError = sweepError,
trainTestRunning = sweepRunning
}, new System.Text.Json.JsonSerializerOptions
{
WriteIndented = true,
PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
});

try
{
using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
var bot = new TelegramBotClient(token);
await bot.SendDocument(chatId.Value,
Telegram.Bot.Types.InputFile.FromStream(stream, $"apex-backtest-{DateTime.UtcNow:yyyyMMdd-HHmm}.txt"),
caption: (backtest is null ? "Только Train/Test" : hasSweep ? "Бэктест и Train/Test" : sweepRunning ? "Бэктест. Train/Test ещё считается" : "Только бэктест"), cancellationToken: ct);
return Results.Ok(new { sent = true });
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
loggerFactory.CreateLogger(nameof(TerminalEndpoints)).LogWarning(ex, "Не удалось отправить бэктест пользователю {UserId}", userId);
return Results.Json(new { error = "Не удалось отправить файл. Откройте чат с ботом, нажмите /start и повторите." }, statusCode: StatusCodes.Status502BadGateway);
}
}

private static async Task<long> ValidateUserIdAsync(ClaimsPrincipal p, AppDbContext db, CancellationToken ct)
{
var userId = GetUserId(p);
if (userId <= 0) return 0;
var exists = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId, ct);
return exists ? userId : 0;
}
private static long GetUserId(ClaimsPrincipal p) =>
long.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub"), out var id) ? id : 0;
}
public sealed record ControlRequest(bool? IsRunning, bool? IsAutoMode, bool? LiveMode, string? TradingMode = null);
public sealed record SettingsRequest(string? TimeframePair, string? MinRank, decimal? TargetRr, bool? UseMakerEntry, bool? OrderBook, bool? Rsi, string? Mode = null, decimal? ZEntry = null, decimal? ZMax = null, int? ZWindow = null, decimal? BtcMoveMax = null, decimal? RegimeMaxPhi = null, decimal? BtcTrendMax = null, bool? BetaAdjust = null, decimal? RiskUsdt = null, decimal? PartialCloseFraction = null, decimal? PartialTakeProfitR = null, bool? MoveStopToBeAfterPartial = null, bool? AutoRiskMode = null, decimal? RiskBudgetUsdt = null, decimal? BaseRiskPct = null, bool? DailyLossLimitOn = null, bool? ShortOnly = null);
public sealed record SaveKeysRequest(string? BybitApiKey, string? BybitApiSecret, string? Kind = null);
public sealed record ClearKeysRequest(string? Kind = null);
public sealed record RevealRequest(string Password);
public sealed record SweepRow(string Pair, string Mode, decimal Rr, int TrainTrades, double TrainExpectancyR, double TrainProfitFactor, int TestTrades, double TestExpectancyR, double TestProfitFactor, double TestTotalR, double TestMaxDrawdownR);


