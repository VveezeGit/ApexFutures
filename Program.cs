using ApexFutures.Strategies;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using ApexFutures.Data;
using ApexFutures.Endpoints;
using ApexFutures.Exchange;
using ApexFutures.Quant;
using ApexFutures.Services;
using ApexFutures.Trading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

// EF Core SQLite сравнивает decimal-колонки через кастомную коллацию, которая парсит строки
// текущей культурой. Под ru-RU (разделитель '.': ',') сортировка по цене в SubscriptionPlans
// падает с FormatException на '1390.0' (эндпоинты /api/plans, /api/admin/plans).
// Весь парсинг в проекте и так явный (InvariantCulture), поэтому фиксируем инвариантную культуру
// на старте: это чинит локальный запуск под русской культурой и не влияет на JSON-потоки.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// Падение фонового сервиса (например, гео-блок Bybit на Render) не должно останавливать веб-сервер.
builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

var port = builder.Configuration["PORT"];
if (!string.IsNullOrEmpty(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var dbConnection = NormalizePostgresConnection(builder.Configuration["DB_CONNECTION_STRING"]);
if (string.IsNullOrEmpty(dbConnection))
    builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=apexfutures.db"));
else
    builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(dbConnection));

var jwtSecret = builder.Configuration["JWT_SECRET"];
if (string.IsNullOrEmpty(jwtSecret) || Encoding.UTF8.GetByteCount(jwtSecret) < 32)
    throw new InvalidOperationException("JWT_SECRET обязателен и должен быть не короче 32 символов");

builder.Services.AddSingleton(new JwtTokenService(jwtSecret));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateIssuer = true,
            ValidIssuer = JwtTokenService.Issuer,
            ValidateAudience = true,
            ValidAudience = JwtTokenService.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    static string UserOrIp(HttpContext c) =>
        c.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? c.User.FindFirstValue("sub")
        ?? c.Connection.RemoteIpAddress?.ToString()
        ?? "unknown";

    // Глобальный лимит на /api/*: по пользователю (если токен валиден), иначе по IP.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
            return RateLimitPartition.GetNoLimiter("static");
        return RateLimitPartition.GetSlidingWindowLimiter($"api:{UserOrIp(ctx)}", _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 240,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0
        });
    });

    options.AddPolicy("auth", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));

    // Перебор пароля/ключа восстановления: строго, 5 попыток за 10 минут на IP.
    options.AddPolicy("recover", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        "rec:" + (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 5,
            Window = TimeSpan.FromMinutes(10),
            QueueLimit = 0
        }));

    // API-ключи биржи: 10 операций за 10 минут на пользователя.
    options.AddPolicy("keys", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        "keys:" + UserOrIp(httpContext),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(10),
            QueueLimit = 0
        }));

    options.AddPolicy("backtest", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        $"bt:{UserOrIp(httpContext)}",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 3,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

// Доверяем X-Forwarded-For только заданным прокси (TRUSTED_PROXIES="10.0.0.1,172.16.0.0/12").
// По умолчанию доверяется только loopback, поэтому клиент не может подделать свой IP.
var trustedProxies = (builder.Configuration["TRUSTED_PROXIES"] ?? string.Empty)
    .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    foreach (var entry in trustedProxies)
    {
        if (entry.Contains('/'))
        {
            if (System.Net.IPNetwork.TryParse(entry, out var net)) o.KnownIPNetworks.Add(net);
        }
        else if (System.Net.IPAddress.TryParse(entry, out var ip))
        {
            o.KnownProxies.Add(ip);
        }
    }
});

var masterKey = builder.Configuration["MASTER_KEY"];
if (string.IsNullOrEmpty(masterKey))
    throw new InvalidOperationException("MASTER_KEY обязателен");
builder.Services.AddSingleton(new EncryptionService(masterKey));

var bybitOptions = BybitOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(bybitOptions);
builder.Services.AddSingleton<BybitRestClient>();
builder.Services.AddSingleton<BybitWebSocketFeed>();
builder.Services.AddSingleton<MarketDataCache>();
builder.Services.AddSingleton(new QuantScalpStrategy(bybitOptions.MaxTradesPerDay));
builder.Services.AddSingleton<BacktestEngine>();
builder.Services.AddSingleton<SubscriptionService>();
builder.Services.AddSingleton<ScannerLogService>();
builder.Services.AddSingleton<StrategySettingsService>();
builder.Services.AddSingleton<TraderRegistry>();
builder.Services.AddSingleton<RiskLockManager>();
bool StrategyFlag(string key, bool fallback = false) =>
    bool.TryParse(builder.Configuration[$"Strategies:{key}"], out var value) ? value : fallback;
decimal StrategyDecimal(string key, decimal fallback) =>
    decimal.TryParse(builder.Configuration[$"Strategies:{key}"], System.Globalization.NumberStyles.Any,
        System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
int StrategyInt(string key, int fallback) =>
    int.TryParse(builder.Configuration[$"Strategies:{key}"], out var value) ? value : fallback;

builder.Services.AddSingleton(new ImpulseReversalOptions
{
    Enabled = StrategyFlag("ImpulseReversalEnabled"),
    ImpulsePct = Math.Clamp(StrategyDecimal("ImpulsePct", 1.5m), 1.0m, 3.0m),
    VolumeMultiplier = Math.Clamp(StrategyDecimal("ImpulseVolumeMultiplier", 5m), 1m, 20m),
    Max24hMovePct = Math.Clamp(StrategyDecimal("ImpulseMax24hMovePct", 15m), 1m, 30m),
    TakeProfitPct = Math.Clamp(StrategyDecimal("ImpulseTakeProfitPct", 0.6m), 0.2m, 2m),
    StopLossPct = Math.Clamp(StrategyDecimal("ImpulseStopLossPct", 0.4m), 0.1m, 1.5m)
});
builder.Services.AddSingleton(new PostFundingReactionOptions
{
    Enabled = StrategyFlag("PostFundingReactionEnabled"),
    FundingThreshold = Math.Clamp(StrategyDecimal("FundingThreshold", 0.003m), 0.0005m, 0.02m),
    MinTurnover24h = Math.Max(100_000m, StrategyDecimal("FundingMinTurnover24h", 5_000_000m)),
    MaxCandidates = Math.Clamp(StrategyInt("FundingMaxCandidates", 2), 1, 2),
    TakeProfitPct = Math.Clamp(StrategyDecimal("FundingTakeProfitPct", 0.8m), 0.2m, 3m),
    StopLossPct = Math.Clamp(StrategyDecimal("FundingStopLossPct", 0.45m), 0.1m, 1.5m)
});
builder.Services.AddSingleton(new RangeExpansionOptions
{
    Enabled = StrategyFlag("RangeExpansionEnabled"),
    CompressionWindowSeconds = Math.Clamp(StrategyInt("RangeCompressionWindowSeconds", 180), 60, 900),
    MaxRangePct = Math.Clamp(StrategyDecimal("RangeMaxRangePct", 0.65m), 0.1m, 3m),
    VolumeWindowSeconds = Math.Clamp(StrategyInt("RangeVolumeWindowSeconds", 5), 1, 30),
    VolumeMultiplier = Math.Clamp(StrategyDecimal("RangeVolumeMultiplier", 3m), 1m, 20m),
    BreakoutBufferPct = Math.Clamp(StrategyDecimal("RangeBreakoutBufferPct", 0.10m), 0.01m, 1m),
    TakeProfitPct = Math.Clamp(StrategyDecimal("RangeTakeProfitPct", 0.90m), 0.2m, 3m),
    StopLossPct = Math.Clamp(StrategyDecimal("RangeStopLossPct", 0.45m), 0.1m, 1.5m),
    Max24hMovePct = Math.Clamp(StrategyDecimal("RangeMax24hMovePct", 12m), 1m, 30m),
    CooldownMinutes = Math.Clamp(StrategyInt("RangeCooldownMinutes", 10), 1, 120)
});
builder.Services.AddSingleton<ImpulseReversalStrategy>();
builder.Services.AddSingleton<PostFundingReactionStrategy>();
builder.Services.AddSingleton<RangeExpansionStrategy>();
builder.Services.AddSingleton<StrategyCoordinator>();
builder.Services.AddSingleton<BybitServerClock>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BybitServerClock>());
builder.Services.AddHostedService<TradingEngine>();

var tgBotToken = builder.Configuration["TG_BOT_TOKEN"];
if (!string.IsNullOrEmpty(tgBotToken))
{
    builder.Services.AddHostedService(sp => new TelegramBotService(
        tgBotToken,
        sp.GetRequiredService<TraderRegistry>(),
        sp.GetRequiredService<SubscriptionService>(),
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<ILogger<TelegramBotService>>()));
}

var app = builder.Build();

app.UseForwardedHeaders();

app.UseExceptionHandler(errApp => errApp.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new { error = "Внутренняя ошибка сервера" });
}));

app.Logger.LogInformation("ApexFutures запущен | Режим: {Mode} | Сеть: {Net} | ТФ: {Pair} | Лимит: {Cap}/день",
    bybitOptions.TradingEnabled ? "LIVE" : "PAPER",
    bybitOptions.Testnet ? "testnet" : "mainnet",
    bybitOptions.TimeframePair,
    bybitOptions.MaxTradesPerDay);

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    SchemaPatcher.Apply(db);
    try
    {
        if (db.Database.IsSqlite())
            db.Database.ExecuteSqlRaw("ALTER TABLE UserSettings ADD COLUMN StrategyJson TEXT;");
        else if (db.Database.IsNpgsql())
            db.Database.ExecuteSqlRaw("ALTER TABLE \"UserSettings\" ADD COLUMN IF NOT EXISTS \"StrategyJson\" text;");
    }
    catch { /* колонка уже существует */ }
    if (db.Database.IsSqlite())
    {
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        db.Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");
    }
    // Однократное полное стирание старых аккаунтов и подписок (повторно не выполняется).
    await ResetDataHelper.TryResetOnceAsync(db);
    await DbSeeder.SeedAsync(db);
    scope.ServiceProvider.GetRequiredService<StrategySettingsService>().LoadAll(db);
}

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' https://telegram.org; img-src 'self' data:; connect-src 'self'; " +
                                   "frame-ancestors 'self' https://telegram.org https://*.telegram.org";
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
});
app.UseAuthentication();
app.UseRateLimiter(); // после аутентификации: лимиты по пользователю видят User, до авторизации: брутфорс режется раньше 401
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapAuthEndpoints().RequireRateLimiting("auth");
app.MapTerminalEndpoints();
app.MapStrategyEndpoints();
app.MapAdminEndpoints();
app.MapBillingEndpoints();

app.Run();

// Render отдаёт postgres://user:pass@host:port/db, а Npgsql понимает только формат «Host=...;Username=...».
static string? NormalizePostgresConnection(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    raw = raw.Trim();
    if (!raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
        !raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        return raw;

    var uri = new Uri(raw);
    var userInfo = uri.UserInfo.Split(':', 2);
    var csb = new Npgsql.NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.Port > 0 ? uri.Port : 5432,
        Username = Uri.UnescapeDataString(userInfo[0]),
        Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
        Database = uri.AbsolutePath.Trim('/'),
        SslMode = Npgsql.SslMode.Prefer
    };
    return csb.ConnectionString;
}
