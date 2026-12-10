using System.Net;
using System.Security.Cryptography;
using System.Text;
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
    client.Timeout = TimeSpan.FromSeconds(60);
});

builder.Services.AddHttpClient("OpenRouterClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
});

builder.Services.AddSingleton<BotMongoContext>();
builder.Services.AddSingleton<DocumentParserService>();
builder.Services.AddSingleton<KnowledgeBaseService>();
builder.Services.AddSingleton<AiReplyService>();
builder.Services.AddSingleton<ZaloBotClient>();
builder.Services.AddSingleton<ZaloMessageProcessorService>();
builder.Services.AddSingleton<ZaloPollingWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ZaloPollingWorker>());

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
        var allowedGuide = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                           path.StartsWith("/guides/", StringComparison.OrdinalIgnoreCase);
        var allowedQuickReplyPage = (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                                    path.StartsWith("/quick-reply/", StringComparison.OrdinalIgnoreCase);
        var allowedQuickReplyApi = (HttpMethods.IsGet(method) || HttpMethods.IsPost(method)) &&
                                   path.StartsWith("/api/quick-reply/", StringComparison.OrdinalIgnoreCase);
        var allowedWebhook = HttpMethods.IsPost(method) &&
                             path.Equals("/api/zalo/webhook", StringComparison.OrdinalIgnoreCase);

        if (!allowedHealth && !allowedGuide && !allowedQuickReplyPage && !allowedQuickReplyApi && !allowedWebhook)
        {
            var adminPassword = app.Configuration["ZaloBot:AdminPassword"]?.Trim();
            if (string.IsNullOrWhiteSpace(adminPassword))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Forbidden: Admin interface is accessible from localhost only. Set ZaloBot__AdminPassword to enable remote Basic Auth.");
                return;
            }

            if (!IsValidBasicAuth(context.Request.Headers.Authorization.FirstOrDefault(), adminPassword))
            {
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"ZaloBot Admin\", charset=\"UTF-8\"";
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("Unauthorized");
                return;
            }
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok", utc = DateTime.UtcNow }));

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

static bool IsValidBasicAuth(string? authHeader, string expectedPassword)
{
    if (string.IsNullOrWhiteSpace(authHeader) ||
        !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    try
    {
        var encoded = authHeader["Basic ".Length..].Trim();
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        var colonIndex = decoded.IndexOf(':');
        if (colonIndex < 0)
            return false;

        var providedPass = decoded[(colonIndex + 1)..];
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedPass));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedPassword));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }
    catch
    {
        return false;
    }
}
