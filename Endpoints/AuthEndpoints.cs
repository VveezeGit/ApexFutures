using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Services;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;

namespace ApexFutures.Endpoints;

public static class AuthEndpoints
{
    private const int Iterations = 100_000;
    private const int HashSize = 32;
    private static readonly byte[] DummySalt = new byte[32];

    // Защита от replay: использованные hash initData хранятся 24 часа (равно окну auth_date).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> UsedInitData = new();
    private static long _lastInitDataSweep;

    private static bool TryConsumeInitData(string hash)
    {
        var now = DateTime.UtcNow;
        var nowTicks = now.Ticks;
        var last = Interlocked.Read(ref _lastInitDataSweep);
        if (nowTicks - last > TimeSpan.TicksPerMinute * 10
            && Interlocked.CompareExchange(ref _lastInitDataSweep, nowTicks, last) == last)
        {
            foreach (var kv in UsedInitData)
                if (kv.Value < now) UsedInitData.TryRemove(kv.Key, out _);
        }
        return UsedInitData.TryAdd(hash, now.AddHours(24));
    }

    public static RouteGroupBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth");
        group.MapPost("/register/code", RequestCode).RequireRateLimiting("recover");
        group.MapPost("/register", RegisterUser);
        group.MapPost("/login", Login);
        group.MapPost("/telegram", LoginTelegram);
        group.MapPost("/recover", RecoverAccount).RequireRateLimiting("recover");
        return group;
    }

    // Регистрация в два шага: бот отправляет 6-значный код на указанный @username, аккаунт создаётся после ввода кода.
    private sealed class PendingReg
    {
        public required string Nickname { get; init; }
        public required string TgUsername { get; init; }
        public required long ChatId { get; init; }
        public required byte[] Salt { get; init; }
        public required byte[] PasswordHash { get; init; }
        public required string Code { get; init; }
        public DateTime ExpiresAt { get; init; }
        public int Attempts;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingReg> Pending = new();
    private static readonly System.Text.RegularExpressions.Regex PasswordRule =
        new(@"^(?=.*[A-Z])(?=.*[0-9])[!-~]{8,128}\z");

    private static async Task<IResult> RequestCode(AppDbContext db, IConfiguration config, RegistrationRequest request, CancellationToken ct)
    {
        var nick = request.Nickname?.Trim() ?? string.Empty;
        var tg = request.TgUsername?.Trim().TrimStart('@') ?? string.Empty;
        if (nick.Length is < 3 or > 50)
            return Results.BadRequest(new { error = "Никнейм: от 3 до 50 символов" });
        if (tg.Length is < 4 or > 32)
            return Results.BadRequest(new { error = "Укажите юзернейм Telegram" });
        if (!PasswordRule.IsMatch(request.Password ?? string.Empty))
            return Results.BadRequest(new { error = "Пароль: от 8 символов, латиница, минимум одна заглавная буква и одна цифра" });
        if (request.Password != request.PasswordRepeat)
            return Results.BadRequest(new { error = "Пароли не совпадают" });
        if (!request.AcceptData || !request.AcceptRules)
            return Results.BadRequest(new { error = "Нужно принять оба согласия" });

        var botToken = config["TG_BOT_TOKEN"];
        if (string.IsNullOrWhiteSpace(botToken))
            return Results.BadRequest(new { error = "Бот не настроен на сервере" });
        var bot = new TelegramBotClient(botToken);
        var botName = (await bot.GetMe(ct)).Username;

        var lowerTg = tg.ToLower();
        long chatId;
        if (!TelegramChats.TryGet(tg, out chatId))
        {
            var known = await db.Users.AsNoTracking()
                .Where(u => u.TelegramId != null && u.TelegramUsername != null && u.TelegramUsername.ToLower() == lowerTg)
                .Select(u => u.TelegramId)
                .FirstOrDefaultAsync(ct);
            if (known is null)
                return Results.BadRequest(new { error = $"Откройте бота @{botName}, нажмите «Старт» и повторите", bot = botName });
            chatId = known.Value;
        }

        var lower = nick.ToLower();
        if (await db.Users.AnyAsync(u => u.Username.ToLower() == lower && u.TelegramId != chatId, ct))
            return Results.Conflict(new { error = $"Никнейм '{nick}' уже занят" });

        foreach (var kv in Pending)
            if (kv.Value.ExpiresAt < DateTime.UtcNow || kv.Value.ChatId == chatId) Pending.TryRemove(kv.Key, out _);

        var salt = RandomNumberGenerator.GetBytes(32);
        var pending = new PendingReg
        {
            Nickname = nick,
            TgUsername = tg,
            ChatId = chatId,
            Salt = salt,
            PasswordHash = Hash(request.Password!, salt),
            Code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6"),
            ExpiresAt = DateTime.UtcNow.AddMinutes(10)
        };

        try
        {
            await bot.SendMessage(chatId, $"Код регистрации ApexFutures: {pending.Code}\nДействует 10 минут. Никому его не сообщайте.", cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Results.BadRequest(new { error = $"Не удалось отправить код. Откройте бота @{botName} и нажмите «Старт»", bot = botName });
        }

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Pending[ticket] = pending;
        return Results.Ok(new { ticket });
    }

    private static async Task<IResult> RegisterUser(AppDbContext db, JwtTokenService jwt, ConfirmRegistrationRequest request, CancellationToken ct)
    {
        if (!Pending.TryGetValue(request.Ticket ?? string.Empty, out var p) || p.ExpiresAt < DateTime.UtcNow)
            return Results.BadRequest(new { error = "Код истёк, запросите новый" });
        if (Interlocked.Increment(ref p.Attempts) > 5)
        {
            Pending.TryRemove(request.Ticket!, out _);
            return Results.BadRequest(new { error = "Слишком много попыток, запросите новый код" });
        }
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(request.Code?.Trim() ?? string.Empty), Encoding.UTF8.GetBytes(p.Code)))
            return Results.BadRequest(new { error = "Неверный код" });
        if (!Pending.TryRemove(request.Ticket!, out _))
            return Results.BadRequest(new { error = "Код уже использован" });

        var rawHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var recoveryKey = $"APEX-{rawHex[..4]}-{rawHex[4..8]}-{rawHex[8..12]}-{rawHex[12..16]}";
        var recoverySalt = RandomNumberGenerator.GetBytes(32);

        // Аккаунт с этим Telegram уже есть (например, создан авто-входом): владение доказано кодом, обновляем его.
        var user = await db.Users.Include(u => u.Settings).FirstOrDefaultAsync(u => u.TelegramId == p.ChatId, ct);
        if (user is null)
        {
            user = new User { TelegramId = p.ChatId, CreatedAt = DateTime.UtcNow, Settings = new UserSettings() };
            db.Users.Add(user);
        }
        user.Username = p.Nickname;
        user.TelegramUsername = p.TgUsername;
        user.Salt = p.Salt;
        user.PasswordHash = p.PasswordHash;
        user.RecoveryKey = Hash(recoveryKey, recoverySalt);
        user.RecoveryKeySalt = recoverySalt;
        user.UpdatedAt = DateTime.UtcNow;
        if (user.Settings is not null) user.Settings.TelegramChatId = p.ChatId.ToString();

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Results.Conflict(new { error = $"Никнейм '{p.Nickname}' уже занят" });
        }

        var token = jwt.Create(user, TimeSpan.FromDays(7));
        return Results.Ok(new { token, user.Id, user.Username, recoveryKey });
    }

    private static async Task<IResult> Login(AppDbContext db, JwtTokenService jwt, LoginRequest request, CancellationToken ct)
    {
        var clean = request.Username?.Trim() ?? string.Empty;
        var lower = clean.ToLower();
        var user = string.IsNullOrEmpty(lower)
            ? null
            : await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == lower, ct);

        var password = request.Password ?? string.Empty;
        if (password.Length > 128) password = password[..128];

        var candidate = Hash(password, user?.Salt ?? DummySalt);
        if (user is null || string.IsNullOrEmpty(request.Password)
            || !CryptographicOperations.FixedTimeEquals(candidate, user.PasswordHash))
        {
            return Results.Json(new { error = "Неверный логин или пароль" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        var token = jwt.Create(user, TimeSpan.FromDays(7));
        return Results.Ok(new LoginResponse(token, user.Id, user.Username, "Login successful"));
    }

    private static async Task<IResult> RecoverAccount(AppDbContext db, JwtTokenService jwt, RecoverRequest request, CancellationToken ct)
    {
        var lower = (request.Username?.Trim() ?? string.Empty).ToLower();
        var user = string.IsNullOrEmpty(lower)
            ? null
            : await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == lower, ct);

        var key = (request.RecoveryKey ?? string.Empty).Trim().ToUpperInvariant();
        var salt = user?.RecoveryKeySalt ?? DummySalt;
        var candidate = Hash(key, salt);
        var valid = user?.RecoveryKey is { Length: > 0 } stored
            && CryptographicOperations.FixedTimeEquals(candidate, stored);
        if (!valid)
            return Results.Json(new { error = "Неверное имя или ключ восстановления" }, statusCode: StatusCodes.Status401Unauthorized);

        if (string.IsNullOrEmpty(request.NewPassword) || !PasswordRule.IsMatch(request.NewPassword))
            return Results.BadRequest(new { error = "Новый пароль: от 8 символов, латиница, заглавная буква и цифра" });

        var newSalt = RandomNumberGenerator.GetBytes(32);
        user!.Salt = newSalt;
        user.PasswordHash = Hash(request.NewPassword, newSalt);

        // ключ одноразовый: выдаём новый
        var rawHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var newKey = $"APEX-{rawHex[..4]}-{rawHex[4..8]}-{rawHex[8..12]}-{rawHex[12..16]}";
        var recSalt = RandomNumberGenerator.GetBytes(32);
        user.RecoveryKey = Hash(newKey, recSalt);
        user.RecoveryKeySalt = recSalt;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var token = jwt.Create(user, TimeSpan.FromDays(7));
        return Results.Ok(new { token, user.Id, user.Username, recoveryKey = newKey });
    }

    private static async Task<IResult> LoginTelegram(
        AppDbContext db,
        JwtTokenService jwt,
        IConfiguration config,
        TelegramAuthRequest request,
        CancellationToken ct)
    {
        var botToken = config["TG_BOT_TOKEN"];
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(request.InitData))
            return Results.Unauthorized();

        if (!TryValidateTelegramInitData(request.InitData, botToken, out var tgId, out var tgUsername))
            return Results.Unauthorized();

        var user = await db.Users.Include(u => u.Settings)
            .FirstOrDefaultAsync(u => u.TelegramId == tgId, ct);

        if (user is null)
            return Results.Unauthorized();
        else
        {
            var changed = false;
            if (!string.IsNullOrWhiteSpace(tgUsername) && user.TelegramUsername != tgUsername)
            {
                user.TelegramUsername = tgUsername;
                changed = true;
            }
            if (user.Settings is null)
            {
                user.Settings = new UserSettings { UserId = user.Id, TelegramChatId = tgId.ToString() };
                changed = true;
            }
            else if (string.IsNullOrWhiteSpace(user.Settings.TelegramChatId))
            {
                user.Settings.TelegramChatId = tgId.ToString();
                changed = true;
            }
            if (changed)
            {
                user.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }

        var token = jwt.Create(user, TimeSpan.FromDays(7));
        return Results.Ok(new LoginResponse(token, user.Id, user.Username, "Telegram auth successful"));
    }

    private static bool TryValidateTelegramInitData(string initData, string botToken, out long tgId, out string? tgUsername)
    {
        tgId = 0;
        tgUsername = null;

        try
        {
            var parsed = HttpUtility.ParseQueryString(initData);
            var hash = parsed["hash"];
            if (string.IsNullOrWhiteSpace(hash)) return false;

            if (!long.TryParse(parsed["auth_date"], out var authDate)) return false;
            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - authDate;
            if (age is < -60 or > 86_400) return false;

            var items = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string? key in parsed.AllKeys)
            {
                if (key is null || key == "hash") continue;
                items[key] = parsed[key] ?? string.Empty;
            }

            var dataCheckString = string.Join("\n", items.Select(kv => $"{kv.Key}={kv.Value}"));
            var secretKey = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
            var computedHash = Convert.ToHexString(HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString))).ToLowerInvariant();

            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(computedHash),
                    Encoding.UTF8.GetBytes(hash.ToLowerInvariant())))
                return false;

            if (!items.TryGetValue("user", out var userJson) || string.IsNullOrWhiteSpace(userJson))
                return false;

            // hash проверен -> подпись настоящая; повторное использование того же initData запрещено
            if (!TryConsumeInitData(computedHash))
                return false;

            using var doc = JsonDocument.Parse(userJson);
            if (!doc.RootElement.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out tgId) || tgId <= 0)
                return false;

            if (doc.RootElement.TryGetProperty("username", out var unProp))
                tgUsername = unProp.GetString()?.Trim().TrimStart('@');

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] Hash(string secret, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(secret, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
}

public record RegistrationRequest(string Nickname, string TgUsername, string Password, string PasswordRepeat, bool AcceptData, bool AcceptRules);
public record ConfirmRegistrationRequest(string Ticket, string Code);
public record LoginRequest(string Username, string Password);
public record TelegramAuthRequest(string InitData);
public record RecoverRequest(string Username, string RecoveryKey, string NewPassword);
public record LoginResponse(string Token, long UserId, string Username, string Message);
