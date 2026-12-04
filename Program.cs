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

using var instanceMutex = new Mutex(true, @"Global\ApexFutures_Instance_Lock", out var isNewInstance);
if (!isNewInstance)
{
    Console.WriteLine("Экземпляр ApexFutures уже запущен. Завершение дубликата.");
    return;
}

var builder = WebApplication.CreateBuilder(args);

var port = builder.Configuration["PORT"];
if (!string.IsNullOrEmpty(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var dbConnection = builder.Configuration["DB_CONNECTION_STRING"];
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
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth", httpContext => RateLimitPartition.GetFixedWindowLimiter(
        httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));

    options.AddPolicy("backtest", httpContext =>
    {
        var userKey = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                      ?? httpContext.User.FindFirstValue("sub")
                      ?? httpContext.Connection.RemoteIpAddress?.ToString()
                      ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(
            $"bt:{userKey}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 3,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
    });
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
#pragma warning disable CS0618
    o.KnownIPNetworks.Clear();
#pragma warning restore CS0618
    o.KnownProxies.Clear();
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
builder.Services.AddSingleton<TraderRegistry>();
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
    if (db.Database.IsSqlite())
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    await DbSeeder.SeedAsync(db);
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
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new
{
    status = "ok",
    mode = bybitOptions.TradingEnabled ? "LIVE" : "PAPER",
    pair = bybitOptions.TimeframePair,
    time = DateTime.UtcNow
}));

app.MapAuthEndpoints().RequireRateLimiting("auth");
app.MapTerminalEndpoints();
app.MapAdminEndpoints();

app.Run();
