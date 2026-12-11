using System.Security.Cryptography;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Services;

public sealed class SubscriptionService
{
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

    /// <summary>
    /// Bootstrap-суперпользователь из конфига (ADMIN_TG_ID). Username-вариант оставлен
    /// только как запасной, пока ADMIN_TG_ID не задан: юзернейм в Telegram может смениться
    /// и достаться другому человеку, поэтому в продакшене нужно задать ADMIN_TG_ID.
    /// </summary>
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
        return users.Where(u => u.Role == UserRole.SuperAdmin || IsAdmin(u.TelegramId, u.TelegramUsername))
            .Select(u => u.Id).ToList();
    }

    public async Task<bool> IsAdminUserAsync(long userId, CancellationToken ct = default)
        => await GetRoleAsync(userId, ct) >= UserRole.Admin;

    public async Task<bool> IsSuperAdminUserAsync(long userId, CancellationToken ct = default)
        => await GetRoleAsync(userId, ct) == UserRole.SuperAdmin;

    // ---------- Уровни доступа ----------
    // 0 = нет подписки, 1 = START (PAPER+DEMO, только «Ядро 1h»), 2 = BEGINNER (LIVE, настройки, 2 пресета),
    // 3 = STARTUP (все пресеты + полная тема), 4 = STARTUP+ (+ дневной лимит, фильтры разворота, без тем),
    // 5 = EXPERT/INSANE/CRAZY (полный функционал), 6 = UNSTOPPABLE (бессрочно, админы и суперпользователь).
    public const int TierNone = 0;
    public const int TierStart = 1;
    public const int TierPro = 2;       // с этого уровня разрешён LIVE (BEGINNER)
    public const int TierStartup = 3;
    public const int TierStartupPlus = 4;
    public const int TierExpert = 5;
    public const int TierUnstoppable = 6;

    private static int PlanTier(string? planName) => planName?.Trim().ToUpperInvariant() switch
    {
        "START" => TierStart,
        "BEGINNER" => TierPro,
        "STARTUP" => TierStartup,
        "STARTUP+" => TierStartupPlus,
        "EXPERT" or "INSANE" or "CRAZY" or "PRO" or "QUARTER" or "HALF-YEAR" or "YEAR" or "TWO-YEAR" => TierExpert,
        "UNSTOPPABLE" or "PRIVATE LIFETIME" => TierUnstoppable,
        _ => TierNone
    };

    public static string TierName(int tier) => tier switch
    {
        1 => "START", 2 => "BEGINNER", 3 => "STARTUP", 4 => "STARTUP+", 5 => "EXPERT", 6 => "UNSTOPPABLE", _ => "—"
    };

    /// <summary>Что открыто на уровне: live, settings, deep (Z-параметры), presets (список), fullTheme, dailyLimit, reversal.</summary>
    public static object Caps(int tier) => new
    {
        live = tier >= TierPro,
        demo = tier >= TierStart,
        settings = tier >= TierPro,
        deep = tier >= TierExpert,
        presets = tier >= TierStartup ? new[] { "core", "core2", "m15", "m5", "safe", "bal", "more" }
            : tier == TierPro ? new[] { "core", "core2" }
            : tier == TierStart ? new[] { "core" } : Array.Empty<string>(),
        fullTheme = tier == TierStartup || tier >= TierExpert,
        dailyLimit = tier >= TierStartupPlus,
        reversal = tier >= TierStartupPlus
    };

    private int ResolveTier(User? user)
    {
        if (user is null) return TierNone;
        if (EffectiveRole(user) >= UserRole.Admin) return TierUnstoppable;
        if (user.IsLifetime) return TierUnstoppable;
        if (user.PlanId is null || user.PlanExpiresAt is null || user.PlanExpiresAt <= DateTime.UtcNow) return TierNone;
        return PlanTier(user.Plan?.PlanName);
    }

    public static void InvalidateTier(long userId) => _tierCache.TryRemove(userId, out _);

    /// <summary>Уровень доступа пользователя (0/1/2). Кэш 20 секунд — сканер и /api/state спрашивают очень часто.</summary>
    public async Task<int> GetTierAsync(long userId, CancellationToken ct = default)
    {
        if (_devFreeAccess) return TierUnstoppable;
        if (_tierCache.TryGetValue(userId, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(20))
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

    /// <summary>Доступ к сканеру / paper-торговле / бэктесту: тариф START и выше.</summary>
    public async Task<bool> HasAccessAsync(long userId, CancellationToken ct = default)
        => await GetTierAsync(userId, ct) >= TierStart;

    /// <summary>Доступ к DEMO/LIVE-торговле: тариф PRO и выше.</summary>
    public async Task<bool> HasExchangeAccessAsync(long userId, CancellationToken ct = default)
        => await GetTierAsync(userId, ct) >= TierStart;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (int Tier, DateTime At)> _tierCache = new();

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
            return (false, "Неверный код. Получите новый в веб-терминале: Профиль → Привязать Telegram.");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var user = await db.Users.Include(u => u.Settings)
            .FirstOrDefaultAsync(u => u.TgLinkCode == clean && u.TgLinkCodeExpiresAt > DateTime.UtcNow, ct);
        if (user is null)
            return (false, "Код не найден или истёк. Получите новый в веб-терминале.");

        var other = await db.Users.Include(u => u.Settings)
            .FirstOrDefaultAsync(u => u.TelegramId == tgId && u.Id != user.Id, ct);
        if (other is not null)
        {
            // Слияние: Telegram-аккаунт, созданный автоматически при входе через мини-приложение, вливается в веб-аккаунт.
            var hasKeys = other.Settings?.ApiKeyEncrypted is { Length: > 0 };
            var hasOpen = await db.Trades.AnyAsync(t => t.UserId == other.Id && t.ClosedAt == null, ct);
            if (hasKeys || hasOpen)
                return (false, "Этот Telegram уже привязан к другому аккаунту с API-ключами или открытыми сделками. Удалите ключи и закройте позиции там, затем повторите.");
            if (user.TelegramId is not null && user.TelegramId != tgId)
                return (false, "К этому аккаунту уже привязан другой Telegram.");

            await db.Trades.Where(t => t.UserId == other.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UserId, user.Id), ct);

            // подписку переносим, если у веб-аккаунта её нет или у Telegram-аккаунта она длиннее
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
        }


        user.TelegramId = tgId;
        user.TelegramUsername = tgUsername?.Trim().TrimStart('@');
        user.TgLinkCode = null;
        user.TgLinkCodeExpiresAt = null;
        user.Settings ??= new UserSettings { UserId = user.Id };
        user.Settings.TelegramChatId = tgId.ToString();
        user.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        var role = EffectiveRole(user) >= UserRole.Admin ? " [ADMIN]" : "";
        return (true, $"✅ Telegram привязан к аккаунту {user.Username}{role}");
    }

    public async Task<long?> FindUserIdByTelegramAsync(long tgId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking().Where(u => u.TelegramId == tgId).Select(u => (long?)u.Id).FirstOrDefaultAsync(ct);
    }

    // ---------- Выдача / отзыв подписок ----------

    /// <summary>Совместимость со старыми вызовами (например, из Telegram-бота): actor = 0 (система).</summary>
    public Task<(bool Ok, string Message)> GrantPlanAsync(string target, string planName, CancellationToken ct = default)
        => GrantPlanAsync(0, target, planName, ct);

    /// <summary>Выдача по строке (логин, Telegram ID или @username). Если совпало несколько — отказ.</summary>
    public async Task<(bool Ok, string Message)> GrantPlanAsync(long actorId, string target, string planName, CancellationToken ct = default)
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
            return (false, $"'{target}' подходит нескольким пользователям, выдайте тариф по ID из списка");

        return await GrantCoreAsync(db, actorId, matches[0], planName, ct);
    }

    public async Task<(bool Ok, string Message)> GrantPlanByIdAsync(long actorId, long userId, string planName, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");
        return await GrantCoreAsync(db, actorId, user, planName, ct);
    }

    private async Task<(bool Ok, string Message)> GrantCoreAsync(AppDbContext db, long actorId, User user, string planName, CancellationToken ct)
    {
        var plan = await db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.PlanName.ToLower() == planName.Trim().ToLower(), ct);

        if (plan is null)
            return (false, $"Тариф '{planName}' не найден");

        // Бессрочный тариф может выдавать только суперпользователь
        if (plan.DurationDays is null)
        {
            var actor = actorId == 0 ? null : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct);
            if (actorId != 0 && (actor is null || EffectiveRole(actor) != UserRole.SuperAdmin))
                return (false, "Бессрочный тариф может выдать только суперпользователь");
        }

        // Бессрочную подписку таймерным тарифом не «перебивают»
        if (user.IsLifetime && plan.DurationDays is not null)
            return (false, $"У {user.Username} уже бессрочный тариф UNSTOPPABLE");

        var oldPlan = user.PlanId is { } oid ? await db.SubscriptionPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == oid, ct) : null;
        var now = DateTime.UtcNow;
        var oldLeft = user.PlanExpiresAt is { } oe && oe > now ? oe - now : TimeSpan.Zero;
        user.PlanId = plan.Id;
        if (plan.DurationDays is null)
        {
            user.IsLifetime = true;
            user.PlanExpiresAt = null;
        }
        else if (oldPlan is not null && oldPlan.Id != plan.Id && oldLeft > TimeSpan.Zero && oldPlan.DurationDays is { } od and > 0 && oldPlan.PriceRUB > 0 && plan.PriceRUB > 0)
        {
            // Смена тарифа: новый действует сразу, остаток старого пересчитывается по цене за день (ничего не сгорает и не дарится)
            var credit = oldLeft.TotalDays * (double)(oldPlan.PriceRUB / od) / (double)(plan.PriceRUB / plan.DurationDays.Value);
            user.PlanExpiresAt = now.AddDays(plan.DurationDays.Value + credit);
        }
        else
        {
            var start = oldLeft > TimeSpan.Zero ? user.PlanExpiresAt!.Value : now;
            user.PlanExpiresAt = start.AddDays(plan.DurationDays.Value);
        }

        user.UpdatedAt = DateTime.UtcNow;
        var till = user.IsLifetime ? "БЕЗЛИМИТ" : $"до {user.PlanExpiresAt:dd.MM.yyyy HH:mm} UTC";
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            Action = "grant",
            TargetUserId = user.Id,
            Details = $"{plan.PlanName} ({till})"
        });
        await db.SaveChangesAsync(ct);
        InvalidateTier(user.Id);

        return (true, $"✅ Пользователю {user.Username} выдан тариф {plan.PlanName} ({till})");
    }

    public async Task<(bool Ok, string Message)> RevokePlanAsync(long actorId, long userId, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return (false, "Пользователь не найден");

        // Бессрочную подписку снимает только суперпользователь
        if (user.IsLifetime)
        {
            var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorId, ct);
            if (actor is null || EffectiveRole(actor) != UserRole.SuperAdmin)
                return (false, "Бессрочную подписку может снять только суперпользователь");
        }

        var was = user.IsLifetime ? "LIFETIME" : (user.PlanExpiresAt?.ToString("yyyy-MM-dd HH:mm") ?? "нет");
        user.PlanId = null;
        user.PlanExpiresAt = null;
        user.IsLifetime = false;
        user.UpdatedAt = DateTime.UtcNow;

        db.AuditLogs.Add(new AuditLog { ActorUserId = actorId, Action = "revoke", TargetUserId = user.Id, Details = $"было: {was}" });
        await db.SaveChangesAsync(ct);
        return (true, $"Подписка пользователя {user.Username} отозвана");
    }

    // ---------- Роли ----------

    public async Task<(bool Ok, string Message)> SetRoleAsync(long actorId, long userId, UserRole role, CancellationToken ct = default)
    {
        if (actorId == userId)
            return (false, "Нельзя менять собственную роль");
        if (role == UserRole.SuperAdmin)
            return (false, "Роль суперпользователя задаётся только через ADMIN_TG_ID");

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
        db.AuditLogs.Add(new AuditLog { ActorUserId = actorId, Action = "role", TargetUserId = user.Id, Details = $"{old} → {role}" });
        await db.SaveChangesAsync(ct);
        return (true, $"Роль {user.Username}: {role}");
    }

    // ---------- Промокоды ----------

    public async Task<(bool Ok, string Message)> CreatePromoAsync(string planName, decimal discountPct, int maxUses, int validDays, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var plan = await db.SubscriptionPlans.FirstOrDefaultAsync(p => p.PlanName.ToLower() == planName.Trim().ToLower(), ct);
        if (plan is null)
            return (false, $"Тариф '{planName}' не найден");

        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var code = $"{plan.PromoCodePrefix ?? "APEX"}-{suffix}";

        db.PromoCodes.Add(new PromoCode
        {
            Code = code,
            ParentPlanId = plan.Id,
            DiscountPercent = Math.Clamp(discountPct, 1m, 100m),
            MaxUses = Math.Max(1, maxUses),
            ExpiresAt = DateTime.UtcNow.AddDays(Math.Max(1, validDays))
        });

        await db.SaveChangesAsync(ct);
        return (true, $"🎟 Промокод создан: `{code}` (тариф {plan.PlanName}, скидка {discountPct}%, активаций: {maxUses})");
    }

    // ---------- Промокоды v1.1: #APEX-PROMO + 14 символов (буквы и цифры) ----------

    private const string PromoAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const string PromoPrefix = "#APEX-PROMO";

    public static string NormalizePromo(string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        if (c.Length > 0 && c[0] != '#') c = "#" + c;
        return c;
    }

    public async Task<(bool Ok, string Message, string? Code)> CreateGeneratedPromoAsync(
        string planName, decimal discountPct, int maxUses, int validDays, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var plan = await db.SubscriptionPlans.FirstOrDefaultAsync(p => p.PlanName.ToLower() == planName.Trim().ToLower(), ct);
        if (plan is null) return (false, $"Тариф '{planName}' не найден", null);
        if (discountPct is < 1m or > 100m) return (false, "Скидка: от 1 до 100%", null);

        string code;
        do
        {
            var chars = new char[14];
            for (var i = 0; i < chars.Length; i++)
                chars[i] = PromoAlphabet[RandomNumberGenerator.GetInt32(PromoAlphabet.Length)];
            code = PromoPrefix + new string(chars);
        } while (await db.PromoCodes.AnyAsync(x => x.Code == code, ct));

        db.PromoCodes.Add(new PromoCode
        {
            Code = code,
            ParentPlanId = plan.Id,
            DiscountPercent = Math.Round(discountPct, 2),
            MaxUses = Math.Clamp(maxUses, 1, 100000),
            ExpiresAt = DateTime.UtcNow.AddDays(Math.Clamp(validDays, 1, 3650))
        });
        await db.SaveChangesAsync(ct);
        return (true, $"Промокод создан: {code}", code);
    }

    public async Task<object[]> ListPromosAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.PromoCodes.AsNoTracking().Include(x => x.ParentPlan)
            .OrderByDescending(x => x.Id).Take(200).ToListAsync(ct);
        return rows.Select(x => (object)new
        {
            x.Id, x.Code, plan = x.ParentPlan?.PlanName, discount = x.DiscountPercent,
            x.MaxUses, x.UsedCount, x.ExpiresAt, active = x.IsActive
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
        var promo = await db.PromoCodes.Include(x => x.ParentPlan).FirstOrDefaultAsync(x => x.Code == code, ct);
        if (promo?.ParentPlan is null) return (false, "Промокод не найден");
        if (promo.ExpiresAt <= DateTime.UtcNow) return (false, "Срок действия промокода истёк");
        if (promo.UsedCount >= promo.MaxUses) return (false, "Промокод уже использован");

        var already = await db.AuditLogs.AnyAsync(a => a.Action == "promo" && a.ActorUserId == userId && a.Details.StartsWith(code), ct);
        if (already) return (false, "Вы уже активировали этот промокод");

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return (false, "Пользователь не найден");

        // атомарно занимаем активацию (защита от гонки)
        var taken = await db.PromoCodes.Where(x => x.Id == promo.Id && x.UsedCount < x.MaxUses)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.UsedCount, x => x.UsedCount + 1), ct);
        if (taken == 0) return (false, "Промокод уже использован");

        var plan = promo.ParentPlan;
        var pct = promo.DiscountPercent;
        var finalPrice = Math.Round(plan.PriceRUB * (100m - pct) / 100m, 2);

        if (pct >= 100m)
        {
            var (ok, msg) = await GrantCoreAsync(db, 0, user, plan.PlanName, ct);
            db.AuditLogs.Add(new AuditLog { ActorUserId = userId, Action = "promo", TargetUserId = userId, Details = $"{code} 100% {plan.PlanName}" });
            await db.SaveChangesAsync(ct);
            return ok ? (true, $"🎉 Промокод активирован: тариф {plan.PlanName} выдан бесплатно") : (false, msg);
        }

        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = userId, Action = "promo", TargetUserId = userId,
            Details = $"{code} -{pct}% {plan.PlanName} к оплате {finalPrice} RUB"
        });
        await db.SaveChangesAsync(ct);
        return (true, $"✅ Скидка {pct}% на тариф {plan.PlanName}: к оплате {finalPrice} ₽ вместо {plan.PriceRUB} ₽. Сообщите администратору код {code}, чтобы он выдал тариф по этой цене.");
    }
}
