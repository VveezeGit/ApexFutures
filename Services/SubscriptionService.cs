using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Services;

public sealed class SubscriptionService
{
    public const string PlusPlanName = "APEXFUTURES+";
    public const int FreeDailyTradeLimit = 5;

    public const int TierNone = 0;
    public const int TierPlus = 1;
    public const int TierSuper = 2;
    public const int TierStart = TierPlus;
    public const int TierPro = TierPlus;
    public const int TierStartupPlus = TierSuper;
    public const int TierExpert = TierSuper;

    private static readonly ConcurrentDictionary<long, (int Tier, DateTime At)> _tierCache = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly long _adminTgId;
    private readonly string _adminTgUsername;
    private readonly bool _devFreeAccess;

    public SubscriptionService(IServiceScopeFactory scopeFactory, IConfiguration config)
    {
        _scopeFactory = scopeFactory;
        _devFreeAccess = string.Equals(config["DEV_FREE_ACCESS"], "true", StringComparison.OrdinalIgnoreCase);
        long.TryParse(config["ADMIN_TG_ID"], out _adminTgId);
        _adminTgUsername = (config["ADMIN_TG_USERNAME"] ?? string.Empty).Trim().TrimStart('@');
    }

    public bool IsAdmin(long? telegramId, string? telegramUsername)
    {
        if (_adminTgId > 0 && telegramId == _adminTgId)
            return true;

        if (_adminTgId <= 0 && !string.IsNullOrWhiteSpace(_adminTgUsername) && !string.IsNullOrWhiteSpace(telegramUsername))
        {
            var clean = telegramUsername.Trim().TrimStart('@');
            return string.Equals(clean, _adminTgUsername, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public UserRole EffectiveRole(User user)
    {
        if (IsAdmin(user.TelegramId, user.TelegramUsername))
            return UserRole.SuperAdmin;
        return user.Role;
    }

    public bool IsSuperUser(User? user)
    {
        if (user is null) return false;
        return EffectiveRole(user) == UserRole.SuperAdmin;
    }

    public async Task<UserRole> GetRoleAsync(long userId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        return user is null ? UserRole.User : EffectiveRole(user);
    }

    public async Task<List<long>> GetSuperAdminIdsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = await db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.SuperAdmin || u.TelegramId != null)
            .Select(u => new { u.Id, u.Role, u.TelegramId, u.TelegramUsername })
            .ToListAsync(ct);
        return users
            .Where(u => u.Role == UserRole.SuperAdmin || IsAdmin(u.TelegramId, u.TelegramUsername))
            .Select(u => u.Id)
            .ToList();
    }

    public async Task<bool> IsAdminUserAsync(long userId, CancellationToken ct = default)
        => await GetRoleAsync(userId, ct) >= UserRole.Admin;

    public async Task<bool> IsSuperAdminUserAsync(long userId, CancellationToken ct = default)
        => await GetRoleAsync(userId, ct) == UserRole.SuperAdmin;

    public static string TierName(int tier) => tier switch
    {
        TierSuper => "SUPER",
        TierPlus => "ApexFutures+",
        _ => "FREE"
    };

    public static object Caps(int tier)
    {
        var hasPlus = tier >= TierPlus;
        return new
        {
            planName = "ApexFutures+",
            hasPlus,
            unlimited = hasPlus,
            dailyTradeLimit = hasPlus ? (int?)null : FreeDailyTradeLimit,
            manualStrategyFullAccess = hasPlus,
            live = hasPlus,
            demo = hasPlus,
            settings = hasPlus,
            deep = hasPlus,
            presets = hasPlus
                ? new[] { "core", "core2", "m15", "m5", "safe", "bal", "more" }
                : new[] { "core" },
            fullTheme = hasPlus,
            dailyLimit = hasPlus,
            reversal = hasPlus
        };
    }

    private int ResolveTier(User? user)
    {
        if (user is null) return TierNone;
        if (EffectiveRole(user) == UserRole.SuperAdmin) return TierSuper;
        if (EffectiveRole(user) == UserRole.Admin) return TierPlus;
        if (user.IsLifetime) return TierPlus;
        if (user.PlanId is null || user.PlanExpiresAt is null || user.PlanExpiresAt <= DateTime.UtcNow)
            return TierNone;
        return TierPlus;
    }

    public static void InvalidateTier(long userId) => _tierCache.TryRemove(userId, out _);
    public static void ClearTierCache() => _tierCache.Clear();

    public async Task<int> GetTierAsync(long userId, CancellationToken ct = default)
    {
        if (_devFreeAccess) return TierSuper;
        if (_tierCache.TryGetValue(userId, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(10))
            return hit.Tier;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking()
            .Include(u => u.Plan)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
        var tier = ResolveTier(user);
        _tierCache[userId] = (tier, DateTime.UtcNow);
        return tier;
    }

    public async Task<bool> HasPlusAsync(long userId, CancellationToken ct = default)
        => await GetTierAsync(userId, ct) >= TierPlus;

    public async Task<bool> HasAccessAsync(long userId, CancellationToken ct = default)
        => true;

    public async Task<bool> HasExchangeAccessAsync(long userId, CancellationToken ct = default)
        => await HasPlusAsync(userId, ct);

    public async Task<(bool Allowed, int UsedToday, int? Limit)> CheckDailyTradeLimitAsync(long userId, CancellationToken ct = default)
    {
        if (await HasPlusAsync(userId, ct))
            return (true, 0, null);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dayStart = DateTime.UtcNow.Date;
        var dayEnd = dayStart.AddDays(1);

        var usedToday = await db.Trades.AsNoTracking()
            .CountAsync(t => t.UserId == userId && t.OpenedAt >= dayStart && t.OpenedAt < dayEnd, ct);

        return (usedToday < FreeDailyTradeLimit, usedToday, FreeDailyTradeLimit);
    }

    public async Task<string?> CreateTelegramLinkCodeAsync(long userId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return null;

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
        user.TgLinkCode = code;
        user.TgLinkCodeExpiresAt = DateTime.UtcNow.AddMinutes(10);
        await db.SaveChangesAsync(ct);
        return code;
    }

    public async Task<(bool Ok, string Message)> LinkTelegramByCodeAsync(string code, long tgId, string? tgUsername, CancellationToken ct = default)
    {
        var clean = (code ?? string.Empty).Trim().ToUpperInvariant();
        if (clean.Length < 8)
            return (false, "Неверный код. Получите новый в веб-терминале: Профиль -> Привязать Telegram.");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var user = await db.Users.Include(u => u.Settings)
            .FirstOrDefaultAsync(u => u.TgLinkCode == clean && u.TgLinkCodeExpiresAt > DateTime.UtcNow, ct);
        if (user is null)
            return (false, "Код не найден или истек. Получите новый в веб-терминале.");

        var other = await db.Users.Include(u => u.Settings)
            .FirstOrDefaultAsync(u => u.TelegramId == tgId && u.Id != user.Id, ct);
        if (other is not null)
        {
            var hasKeys = other.Settings?.ApiKeyEncrypted is { Length: > 0 };
            var hasOpen = await db.Trades.AnyAsync(t => t.UserId == other.Id && t.ClosedAt == null, ct);
            if (hasKeys || hasOpen)
                return (false, "Этот Telegram уже привязан к другому аккаунту с API-ключами или открытыми сделками.");
            if (user.TelegramId is not null && user.TelegramId != tgId)
                return (false, "К этому аккаунту уже привязан другой Telegram.");

            await db.Trades.Where(t => t.UserId == other.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UserId, user.Id), ct);

            if (other.IsLifetime) user.IsLifetime = true;
            if (other.PlanId is not null && other.PlanExpiresAt is { } oe
                && (user.PlanExpiresAt is null || oe > user.PlanExpiresAt))
            {
                user.PlanId = other.PlanId;
                user.PlanExpiresAt = oe;
            }

            if (other.Settings is not null) db.UserSettings.Remove(other.Settings);
            db.Users.Remove(other);
            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = user.Id,
                Action = "merge",
                TargetUserId = other.Id,
                Details = $"Telegram-аккаунт {other.Username} влит в {user.Username}",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
            InvalidateTier(other.Id);
        }

        user.TelegramId = tgId;
        user.TelegramUsername = tgUsername?.Trim().TrimStart('@');
        user.TgLinkCode = null;
        user.TgLinkCodeExpiresAt = null;
        user.Settings ??= new UserSettings { UserId = user.Id };
        user.Settings.TelegramChatId = tgId.ToString();
        user.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);
        var role = EffectiveRole(user) == UserRole.SuperAdmin ? " [SUPERUSER]" : "";
        return (true, $"Telegram привязан к аккаунту {user.Username}{role}");
    }

    public async Task<long?> FindUserIdByTelegramAsync(long tgId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking()
            .Where(u => u.TelegramId == tgId)
            .Select(u => (long?)u.Id)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<SubscriptionPlan> EnsurePlusPlanAsync(AppDbContext db, CancellationToken ct = default)
    {
        var plan = await db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.PlanName.ToUpper() == PlusPlanName, ct);
        if (plan is not null) return plan;

        plan = new SubscriptionPlan
        {
            PlanName = "ApexFutures+",
            DurationDays = 30,
            PriceRUB = 990m,
            PromoCodePrefix = "APEXPLUS"
        };
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        return plan;
    }

    public Task<(bool Ok, string Message)> GrantPlanAsync(string target, int days, CancellationToken ct = default)
        => GrantPlanAsync(0, target, days, ct);

    public async Task<(bool Ok, string Message)> GrantPlanAsync(long actorId, string target, int days, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var clean = target.Trim().TrimStart('@');
        var cleanLower = clean.ToLower();
        long.TryParse(clean, out var tgId);

        var matches = await db.Users
            .Where(u => u.Username.ToLower() == cleanLower ||
                        (tgId > 0 && u.TelegramId == tgId) ||
                        (u.TelegramUsername != null && u.TelegramUsername.ToLower() == cleanLower))
            .Take(3)
            .ToListAsync(ct);

        if (matches.Count == 0)
            return (false, $"Пользователь '{target}' не найден");
        if (matches.Count > 1)
            return (false, $"'{target}' подходит нескольким пользователям, выдайте по ID");

        return await GrantPlusByDaysCoreAsync(db, actorId, matches[0], days, ct);
    }

    public async Task<(bool Ok, string Message)> GrantPlanByIdAsync(long actorId, long userId, int days, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");
        return await GrantPlusByDaysCoreAsync(db, actorId, user, days, ct);
    }

    private async Task<(bool Ok, string Message)> GrantPlusByDaysCoreAsync(
        AppDbContext db, long actorId, User user, int days, CancellationToken ct)
    {
        if (EffectiveRole(user) >= UserRole.Admin)
            return (false, $"У {user.Username} уже есть ApexFutures+ по роли — выдавать не нужно");
        var validDays = days is 1 or 7 or 30 ? days : Math.Clamp(days, 1, 3650);
        var plan = await EnsurePlusPlanAsync(db, ct);

        var now = DateTime.UtcNow;
        var baseStart = user.PlanExpiresAt is { } exp && exp > now ? exp : now;
        user.PlanId = plan.Id;
        user.IsLifetime = false;
        user.PlanExpiresAt = baseStart.AddDays(validDays);
        user.UpdatedAt = now;

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            Action = "grant_plus",
            TargetUserId = user.Id,
            Details = $"ApexFutures+ +{validDays}д (до {user.PlanExpiresAt:dd.MM.yyyy HH:mm} UTC)",
            CreatedAt = now
        });

        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);
        return (true, $"Пользователю {user.Username} выдан ApexFutures+ на {validDays}д (до {user.PlanExpiresAt:dd.MM.yyyy HH:mm} UTC)");
    }

    // ---------- Совместимость: выдача и промокоды по НАЗВАНИЮ тарифа (админка и биллинг передают planName) ----------

    private async Task<(bool Ok, string Message)> GrantByPlanNameCoreAsync(
        AppDbContext db, long actorId, User user, string planName, CancellationToken ct)
    {
        var name = (planName ?? string.Empty).Trim().ToLower();
        var plan = await db.SubscriptionPlans.FirstOrDefaultAsync(p => p.PlanName.ToLower() == name, ct);
        if (plan is null)
            return (false, $"Тариф '{planName}' не найден");

        if (plan.DurationDays is { } d && d > 0)
            return await GrantPlusByDaysCoreAsync(db, actorId, user, d, ct);

        // Бессрочный тариф может выдать только суперпользователь
        if (actorId != 0)
        {
            var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct);
            if (actor is null || EffectiveRole(actor) != UserRole.SuperAdmin)
                return (false, "Бессрочный тариф может выдать только суперпользователь");
        }

        if (EffectiveRole(user) >= UserRole.Admin)
            return (false, $"У {user.Username} уже есть ApexFutures+ по роли — выдавать не нужно");
        user.PlanId = plan.Id;
        user.IsLifetime = true;
        user.PlanExpiresAt = null;
        user.UpdatedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            Action = "grant",
            TargetUserId = user.Id,
            Details = $"{plan.PlanName} (БЕЗЛИМИТ)",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);
        return (true, $"Пользователю {user.Username} выдан тариф {plan.PlanName} (БЕЗЛИМИТ)");
    }

    public async Task<(bool Ok, string Message)> GrantPlanByIdAsync(long actorId, long userId, string planName, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");
        return await GrantByPlanNameCoreAsync(db, actorId, user, planName, ct);
    }

    public async Task<(bool Ok, string Message)> GrantPlanAsync(long actorId, string target, string planName, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var t = (target ?? string.Empty).Trim().TrimStart('@');
        var tl = t.ToLower();
        long.TryParse(t, out var asNumber);

        var matches = await db.Users
            .Where(u => u.Username.ToLower() == tl
                        || (asNumber > 0 && u.TelegramId == asNumber)
                        || (u.TelegramUsername != null && u.TelegramUsername.ToLower() == tl))
            .Take(2)
            .ToListAsync(ct);

        if (matches.Count == 0)
            return (false, $"Пользователь '{target}' не найден");
        if (matches.Count > 1)
            return (false, $"'{target}' подходит нескольким пользователям, выдайте по ID");

        return await GrantByPlanNameCoreAsync(db, actorId, matches[0], planName, ct);
    }

    public async Task<(bool Ok, string Message, string? Code)> CreateGeneratedPromoAsync(
        string planName, decimal discountPct, int maxUses, int validDays, CancellationToken ct = default)
    {
        PlanInfo? info;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var name = (planName ?? string.Empty).Trim().ToLower();
            info = await db.SubscriptionPlans.AsNoTracking()
                .Where(p => p.PlanName.ToLower() == name)
                .Select(p => new PlanInfo(p.Id, p.DurationDays))
                .FirstOrDefaultAsync(ct);
        }
        if (info is null)
            return (false, $"Тариф '{planName}' не найден", null);

        return await CreateGeneratedPromoAsync(discountPct, maxUses, validDays, info.DurationDays, ct, info.Id);
    }

    private sealed record PlanInfo(long Id, int? DurationDays);

    public async Task<(bool Ok, string Message)> RevokePlanAsync(long actorId, long userId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");

        var was = user.IsLifetime ? "LIFETIME" : (user.PlanExpiresAt?.ToString("yyyy-MM-dd HH:mm") ?? "нет");
        user.PlanId = null;
        user.PlanExpiresAt = null;
        user.IsLifetime = false;
        user.UpdatedAt = DateTime.UtcNow;

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            Action = "revoke_plus",
            TargetUserId = user.Id,
            Details = $"было: {was}",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);
        return (true, $"Подписка ApexFutures+ у {user.Username} снята");
    }

    public async Task<(bool Ok, string Message)> SetRoleAsync(long actorId, long userId, UserRole role, CancellationToken ct = default)
    {
        if (actorId == userId)
            return (false, "Нельзя менять собственную роль");
        if (role == UserRole.SuperAdmin)
            return (false, "Роль суперпользователя задается только через ADMIN_TG_ID");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct);
        if (actor is null || EffectiveRole(actor) != UserRole.SuperAdmin)
            return (false, "Недостаточно прав");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");
        if (EffectiveRole(user) == UserRole.SuperAdmin)
            return (false, "Роль суперпользователя изменить нельзя");

        var old = user.Role;
        user.Role = role;
        user.UpdatedAt = DateTime.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            Action = "role",
            TargetUserId = user.Id,
            Details = $"{old} -> {role}",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);
        return (true, $"Роль {user.Username}: {role}");
    }

    private const string PromoAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string PromoPrefix = "#APEXPLUS-";

    public static string NormalizePromo(string? code)
    {
        var c = (code ?? string.Empty).Trim().ToUpperInvariant().Replace(" ", string.Empty);
        while (c.StartsWith("##", StringComparison.Ordinal))
            c = c[1..];
        if (c.Length > 0 && c[0] != '#')
            c = "#" + c;
        return c;
    }

    public async Task<(bool Ok, string Message, string? Code)> CreateGeneratedPromoAsync(
        decimal discountPct, int maxUses = 1, int validDays = 30, int? durationDays = null, CancellationToken ct = default, long? parentPlanId = null)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var plan = await EnsurePlusPlanAsync(db, ct);
        if (discountPct is < 1m or > 100m)
            return (false, "Скидка: от 1 до 100%", null);

        string code;
        do
        {
            var chars = new char[12];
            for (var i = 0; i < chars.Length; i++)
                chars[i] = PromoAlphabet[RandomNumberGenerator.GetInt32(PromoAlphabet.Length)];
            code = PromoPrefix + new string(chars);
        } while (await db.PromoCodes.AnyAsync(x => x.Code == code, ct));

        var daysTag = durationDays is > 0 ? $"D{durationDays.Value}:" : string.Empty;
        db.PromoCodes.Add(new PromoCode
        {
            Code = code,
            ParentPlanId = parentPlanId ?? plan.Id,
            DiscountPercent = Math.Round(discountPct, 2),
            MaxUses = Math.Clamp(maxUses, 1, 100000),
            ExpiresAt = DateTime.UtcNow.AddDays(Math.Clamp(validDays, 1, 3650))
        });

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = 0,
            Action = "promo_create",
            Details = $"{daysTag}{code} -{discountPct.ToString(CultureInfo.InvariantCulture)}% max={maxUses}",
            CreatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        return (true, $"Промокод создан: {code} (скидка {discountPct}%, активаций: {maxUses})", code);
    }

    public Task<(bool Ok, string Message)> CreatePromoAsync(string _, decimal discountPct, int maxUses, int validDays, CancellationToken ct = default)
        => CreateGeneratedPromoAsync(discountPct, maxUses, validDays).ContinueWith(t => (t.Result.Ok, t.Result.Message), ct);

    public async Task<object[]> ListPromosAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.PromoCodes.AsNoTracking()
            .OrderByDescending(x => x.Id)
            .Take(200)
            .ToListAsync(ct);
        return rows.Select(x => (object)new
        {
            x.Id,
            x.Code,
            plan = "ApexFutures+",
            discount = x.DiscountPercent,
            x.MaxUses,
            x.UsedCount,
            x.ExpiresAt,
            active = x.IsActive && x.ExpiresAt > DateTime.UtcNow && x.UsedCount < x.MaxUses
        }).ToArray();
    }

    public async Task<bool> DeletePromoAsync(long id, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var promo = await db.PromoCodes.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (promo is null) return false;
        db.PromoCodes.Remove(promo);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<(bool Ok, string Message)> RedeemPromoAsync(long userId, string? rawCode, CancellationToken ct = default)
    {
        var code = NormalizePromo(rawCode);
        if (code.Length < 6) return (false, "Введите промокод");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var promo = await db.PromoCodes.FirstOrDefaultAsync(x => x.Code == code, ct);
        if (promo is null || !promo.IsActive) return (false, "Промокод не найден");
        if (promo.ExpiresAt <= DateTime.UtcNow) return (false, "Срок действия промокода истек");
        if (promo.UsedCount >= promo.MaxUses) return (false, "Промокод уже использован");

        var already = await db.AuditLogs.AnyAsync(a => a.Action == "promo" && a.ActorUserId == userId && a.Details.StartsWith(code), ct);
        if (already) return (false, "Вы уже активировали этот промокод");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return (false, "Пользователь не найден");

        var taken = await db.PromoCodes.Where(x => x.Id == promo.Id && x.UsedCount < x.MaxUses)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.UsedCount, x => x.UsedCount + 1), ct);
        if (taken == 0) return (false, "Промокод уже использован");

        var plan = await EnsurePlusPlanAsync(db, ct);
        var pct = promo.DiscountPercent;
        var finalPrice = Math.Round(plan.PriceRUB * (100m - pct) / 100m, 2);

        if (pct >= 100m)
        {
            var createLog = await db.AuditLogs.AsNoTracking()
                .Where(a => a.Action == "promo_create" && a.Details.Contains(code))
                .Select(a => a.Details)
                .FirstOrDefaultAsync(ct);
            var days = 30;
            if (!string.IsNullOrEmpty(createLog) && createLog.StartsWith("D", StringComparison.OrdinalIgnoreCase))
            {
                var colonIdx = createLog.IndexOf(':');
                if (colonIdx > 1 && int.TryParse(createLog[1..colonIdx], out var parsedDays) && parsedDays > 0)
                    days = parsedDays;
            }

            var (ok, msg) = await GrantPlusByDaysCoreAsync(db, 0, user, days, ct);
            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = userId,
                Action = "promo",
                TargetUserId = userId,
                Details = $"{code} 100% ApexFutures+ +{days}д",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
            return ok ? (true, $"Промокод активирован: ApexFutures+ выдан на {days}д") : (false, msg);
        }

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = userId,
            Action = "promo",
            TargetUserId = userId,
            Details = $"{code} -{pct}% ApexFutures+ к оплате {finalPrice} RUB",
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return (true, $"Скидка {pct}% на ApexFutures+: к оплате {finalPrice} ₽ вместо {plan.PriceRUB} ₽. Код: {code}");
    }
}
