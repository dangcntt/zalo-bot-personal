using System.Net;
using ZaloBotHSCB.Services;

var builder = WebApplication.CreateBuilder(args);

var envPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(envPort) && int.TryParse(envPort, out var parsedPort))
{
    builder.WebHost.UseUrls($"http://+:{parsedPort}");
}

builder.Services.AddControllers();

builder.Services.AddHttpClient("ZaloClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
});

builder.Services.AddHttpClient("ZaloPollingClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(50);
});

builder.Services.AddHttpClient("GeminiClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(90);
});

builder.Services.AddHttpClient("OpenRouterClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
});

builder.Services.AddHttpClient("WebReaderClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    AllowAutoRedirect = true
});

builder.Services.AddHttpClient("GitHubClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ZaloBotPersonal-DevAgent");
    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
    client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
});

builder.Services.AddHttpClient("ExchangeRateClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
});

builder.Services.AddHttpClient("ThatimClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(25);
});

builder.Services.AddSingleton<ExchangeRateService>();
builder.Services.AddSingleton<ThatimApiService>();
builder.Services.AddSingleton<GoldPriceService>();
builder.Services.AddSingleton<GitHubDevAgentService>();
builder.Services.AddSingleton<D103Service>();
builder.Services.AddSingleton<DeployResultNotificationService>();
builder.Services.AddSingleton<VideoDownloadService>();

builder.Services.AddSingleton<AdminAuthService>();
builder.Services.AddSingleton<WebPageReaderService>();
builder.Services.AddSingleton<BotMongoContext>();
builder.Services.AddSingleton<DocumentParserService>();
builder.Services.AddSingleton<KnowledgeBaseService>();
builder.Services.AddSingleton<AiReplyService>();
builder.Services.AddSingleton<ZaloBotClient>();
builder.Services.AddSingleton<ZaloMessageProcessorService>();
builder.Services.AddSingleton<ZaloPollingWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ZaloPollingWorker>());
builder.Services.AddHostedService<ReminderWorker>();
builder.Services.AddHostedService<GoldPriceAlertWorker>();

var app = builder.Build();

// Security guard: when exposed via Cloudflare Tunnel / reverse proxy, allow public endpoints (/health, /guides/*, /quick-reply/*, /api/zalo/webhook)
// and protect the Admin dashboard with optional HTTP Basic Auth (ZaloBot__AdminPassword) or 403 if not set.
app.Use(async (context, next) =>
{
    var hasProxyHeader = context.Request.Headers.ContainsKey("CF-Connecting-IP") ||
                         context.Request.Headers.ContainsKey("X-Forwarded-For");
    var remoteIp = context.Connection.RemoteIpAddress;
    var isExternal = hasProxyHeader || (remoteIp is not null && !IPAddress.IsLoopback(remoteIp));

    if (isExternal)
    {
        var path = context.Request.Path.Value ?? "/";
        var method = context.Request.Method;
        var allowedHealth = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                            path.Equals("/health", StringComparison.OrdinalIgnoreCase);
        var allowedLogin = path.Equals("/login", StringComparison.OrdinalIgnoreCase) ||
                           path.Equals("/login.html", StringComparison.OrdinalIgnoreCase) ||
                           path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
                           path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase) ||
                           path.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase);
        var allowedGuide = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                           path.StartsWith("/guides/", StringComparison.OrdinalIgnoreCase);
        var allowedQuickReplyPage = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                                    path.StartsWith("/quick-reply/", StringComparison.OrdinalIgnoreCase);
        var allowedQuickReplyApi = (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) &&
                                   path.StartsWith("/api/quick-reply/", StringComparison.OrdinalIgnoreCase);
        var allowedWebhook = HttpMethods.IsPost(method) &&
                             path.Equals("/api/zalo/webhook", StringComparison.OrdinalIgnoreCase);
        var allowedDevCallback = HttpMethods.IsPost(method) &&
                                 path.Equals("/api/bot/dev-jobs/callback", StringComparison.OrdinalIgnoreCase);
        var allowedVideoDownload = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                                   path.StartsWith("/api/video/download/", StringComparison.OrdinalIgnoreCase);
        var allowedStickerDownload = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                                     path.StartsWith("/api/sticker/download", StringComparison.OrdinalIgnoreCase);

        if (!allowedHealth && !allowedLogin && !allowedGuide && !allowedQuickReplyPage && !allowedQuickReplyApi && !allowedWebhook && !allowedDevCallback && !allowedVideoDownload && !allowedStickerDownload)
        {
            var authService = context.RequestServices.GetRequiredService<AdminAuthService>();
            var adminPassword = authService.GetConfiguredPassword(app.Configuration);
            if (string.IsNullOrWhiteSpace(adminPassword))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Forbidden: Admin interface is accessible from localhost only. Set ZaloBot__AdminPassword to enable remote access.");
                return;
            }

            var sessionCookie = context.Request.Cookies[AdminAuthService.SessionCookieName];
            var cookieOk = authService.ValidateSessionToken(sessionCookie, adminPassword, out _);
            var basicOk = !cookieOk && authService.IsValidBasicAuth(context.Request.Headers.Authorization.FirstOrDefault(), adminPassword);

            if (!cookieOk && !basicOk)
            {
                if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { message = "Phiên đăng nhập đã hết hạn hoặc chưa đăng nhập." });
                    return;
                }

                context.Response.Redirect("/login");
                return;
            }
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok", utc = DateTime.UtcNow }));

app.MapMethods("/api/video/download/{token}", [HttpMethods.Get, HttpMethods.Head], (string token, VideoDownloadService videoDownload) =>
{
    if (!videoDownload.TryGetCachedVideo(token, out var cached) || cached is null)
        return Results.NotFound(new { message = "Link tải video đã hết hạn (sau 30 phút) hoặc không tồn tại. Vui lòng gửi lại lệnh /taivideo." });

    return Results.File(cached.FilePath, cached.ContentType, cached.FileName, enableRangeProcessing: true);
});

app.MapControllers();

// Auto-seed config & scan TaiLieuHDSD folder at startup
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<BotMongoContext>();
        var cfg = await db.GetOrSeedConfigAsync();

        if (!cfg.IsPersonalMode)
        {
            var kb = scope.ServiceProvider.GetRequiredService<KnowledgeBaseService>();
            var (imported, skipped, errors) = await kb.ScanDocsFolderAsync();
            logger.LogInformation(
                "Khởi động ZaloBotHSCB (Mode={BotMode}) thành công. Thư mục HDSD: nạp mới {Imported} file, giữ nguyên {Skipped} file.",
                cfg.BotMode,
                imported,
                skipped);
            if (errors.Count > 0)
                logger.LogWarning("Một số file HDSD lỗi khi nạp: {Errors}", string.Join("; ", errors));
        }
        else
        {
            logger.LogInformation("Khởi động ZaloBotHSCB ở chế độ Cá nhân (BotMode=Personal) — bỏ qua quét tự động thư mục HDSD HSCBCCVC.");
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Lỗi khởi tạo dữ liệu ban đầu (kiểm tra MongoDB đang chạy).");
    }
}

app.Run();
