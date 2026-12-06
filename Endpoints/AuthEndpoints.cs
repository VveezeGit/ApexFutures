using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Services;
using Microsoft.EntityFrameworkCore;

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
        group.MapPost("/register", RegisterUser);
        group.MapPost("/login", Login);
        group.MapPost("/telegram", LoginTelegram);
        group.MapPost("/recover", RecoverAccount).RequireRateLimiting("recover");
        return group;
    }

    private static async Task<IResult> RegisterUser(AppDbContext db, JwtTokenService jwt, RegistrationRequest request, CancellationToken ct)
    {
        var username = request.Username?.Trim() ?? string.Empty;
        if (username.Length is < 3 or > 50)
            return Results.BadRequest(new { error = "Имя пользователя: от 3 до 50 символов" });
        if (string.IsNullOrEmpty(request.Password) || request.Password.Length is < 8 or > 128)
            return Results.BadRequest(new { error = "Пароль: от 8 до 128 символов" });

        var lower = username.ToLower();
        if (await db.Users.AnyAsync(u => u.Username.ToLower() == lower, ct))
            return Results.Conflict(new { error = $"Имя '{username}' уже занято" });

        var salt = RandomNumberGenerator.GetBytes(32);
        var rawHex = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var recoveryKey = $"APEX-{rawHex[..4]}-{rawHex[4..8]}-{rawHex[8..12]}-{rawHex[12..16]}";
        var recoverySalt = RandomNumberGenerator.GetBytes(32);

        var user = new User
        {
            Username = username,
            Salt = salt,
            PasswordHash = Hash(request.Password, salt),
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim()[..Math.Min(request.Email.Trim().Length, 100)],
            CreatedAt = DateTime.UtcNow,
            RecoveryKey = Hash(recoveryKey, recoverySalt),
            RecoveryKeySalt = recoverySalt,
            Settings = new UserSettings()
        };

        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Results.Conflict(new { error = $"Имя '{username}' уже занято" });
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

        if (string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length is < 8 or > 128)
            return Results.BadRequest(new { error = "Новый пароль: от 8 до 128 символов" });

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
        {
            var baseName = !string.IsNullOrWhiteSpace(tgUsername)
                ? tgUsername.Trim().TrimStart('@')
                : $"tg_{tgId}";
            if (baseName.Length < 3) baseName = $"tg_{tgId}";
            if (baseName.Length > 42) baseName = baseName[..42];

            var candidateName = baseName;
            var suffix = 1;
            while (await db.Users.AnyAsync(u => u.Username.ToLower() == candidateName.ToLower(), ct))
            {
                candidateName = $"{baseName}_{suffix++}";
            }

            var salt = RandomNumberGenerator.GetBytes(32);
            var randomPass = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

            user = new User
            {
                Username = candidateName,
                Salt = salt,
                PasswordHash = Hash(randomPass, salt),
                TelegramId = tgId,
                TelegramUsername = tgUsername,
                CreatedAt = DateTime.UtcNow,
                Settings = new UserSettings { TelegramChatId = tgId.ToString() }
            };

            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }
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

public record RegistrationRequest(string Username, string Password, string? Email);
public record LoginRequest(string Username, string Password);
public record TelegramAuthRequest(string InitData);
public record RecoverRequest(string Username, string RecoveryKey, string NewPassword);
public record LoginResponse(string Token, long UserId, string Username, string Message);
