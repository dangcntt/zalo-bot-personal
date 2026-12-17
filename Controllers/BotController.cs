using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using ZaloBotHSCB.Models;
using ZaloBotHSCB.Services;

namespace ZaloBotHSCB.Controllers;

[ApiController]
public class BotController : ControllerBase
{
    private readonly BotMongoContext _db;
    private readonly ZaloBotClient _zaloClient;
    private readonly AiReplyService _aiReply;
    private readonly ZaloMessageProcessorService _processor;
    private readonly ZaloPollingWorker _pollingWorker;
    private readonly KnowledgeBaseService _kb;
    private readonly GitHubDevAgentService _githubDev;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<BotController> _logger;

    public BotController(
        BotMongoContext db,
        ZaloBotClient zaloClient,
        AiReplyService aiReply,
        ZaloMessageProcessorService processor,
        ZaloPollingWorker pollingWorker,
        KnowledgeBaseService kb,
        GitHubDevAgentService githubDev,
        IWebHostEnvironment env,
        ILogger<BotController> logger)
    {
        _db = db;
        _zaloClient = zaloClient;
        _aiReply = aiReply;
        _processor = processor;
        _pollingWorker = pollingWorker;
        _kb = kb;
        _githubDev = githubDev;
        _env = env;
        _logger = logger;
    }

    [HttpGet("/api/bot/status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var botInfo = await _zaloClient.GetMeAsync(config.BotToken, ct);
        var docCount = await _db.KbDocuments.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var chunkCount = await _db.KbChunks.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var logCount = await _db.ChatLogs.CountDocumentsAsync(_ => true, cancellationToken: ct);
        var pendingTickets = await _db.SupportTickets.CountDocumentsAsync(x => x.Status == "Pending", cancellationToken: ct);
        var guideImageCount = CountGuideImages();
        var quota = await _db.GetOrInitMonthlyQuotaAsync(ct);
        var quotaPercent = Math.Round(quota.MessagesSent * 100.0 / MonthlyQuotaModel.BasicMessageLimit, 1);
        var quotaLevel = quotaPercent >= 95 ? "danger" : (quotaPercent >= 80 ? "warning" : "ok");

        var hasGemini = !string.IsNullOrWhiteSpace(config.GeminiApiKey);
        var hasOpenRouter = !string.IsNullOrWhiteSpace(config.OpenRouterApiKey);
        var aiModeLabel = (hasGemini, hasOpenRouter) switch
        {
            (true, true) => string.Equals(config.AiPrimaryProvider, BotConfigModel.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                ? $"OpenRouter ({config.OpenRouterModel}) + Gemini"
                : $"Gemini ({config.GeminiModel}) + OpenRouter Web",
            (true, false) => $"Gemini AI ({config.GeminiModel})",
            (false, true) => $"OpenRouter ({config.OpenRouterModel})",
            _ => config.IsPersonalMode
                ? "Chưa gắn Gemini / OpenRouter API Key"
                : "Tra cứu HDSD trực tiếp (0 đồng — chưa gắn Gemini API Key)"
        };

        return Ok(new
        {
            online = botInfo.Ok,
            botInfo,
            botMode = config.BotMode,
            isPersonalMode = config.IsPersonalMode,
            allowedChatIds = config.AllowedChatIds,
            autoQuotaSaver = config.AutoQuotaSaver,
            aiMode = aiModeLabel,
            hasGeminiKey = hasGemini,
            hasOpenRouterKey = hasOpenRouter,
            openRouterModel = config.OpenRouterModel,
            aiPrimaryProvider = config.AiPrimaryProvider,
            enableWebSearch = config.EnableWebSearch,
            hasBotToken = !string.IsNullOrWhiteSpace(config.BotToken),
            pollingEnabled = config.EnablePolling,
            pollingActive = _pollingWorker.IsPollingActive,
            lastPollAtUtc = _pollingWorker.LastPollAtUtc,
            lastPollingError = _pollingWorker.LastPollingError,
            publicBaseUrl = config.PublicBaseUrl,
            hasWebhookSecret = !string.IsNullOrWhiteSpace(config.WebhookSecretToken),
            enableSendPhotos = config.EnableSendPhotos,
            adminZaloChatId = config.AdminZaloChatId,
            ownerName = config.OwnerName,
            enableAdminEscalation = config.EnableAdminEscalation,
            guideImageCount,
            docsFolder = _kb.GetDocsFolderPath(),
            quota = new
            {
                monthKey = quota.MonthKey,
                accountTier = string.IsNullOrWhiteSpace(botInfo.AccountType) ? "BASIC" : botInfo.AccountType,
                messagesSent = quota.MessagesSent,
                photosSent = quota.PhotosSent,
                messageLimit = MonthlyQuotaModel.BasicMessageLimit,
                percentUsed = quotaPercent,
                level = quotaLevel,
                uniqueUsers = quota.UniqueUserIds.Count,
                userLimit = MonthlyQuotaModel.BasicUserLimit,
                uniqueGroups = quota.UniqueGroupIds.Count,
                groupLimit = MonthlyQuotaModel.BasicGroupLimit,
                warned80 = quota.Warned80,
                warned95 = quota.Warned95
            },
            stats = new
            {
                documents = docCount,
                chunks = chunkCount,
                totalMessages = logCount,
                pendingTickets
            }
        });
    }

    [HttpGet("/api/bot/guides")]
    public IActionResult GetGuideImages()
    {
        var dir = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), "guides");
        if (!Directory.Exists(dir))
            return Ok(Array.Empty<object>());

        var files = Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .Select(f =>
            {
                var fi = new FileInfo(f);
                return new
                {
                    fileName = fi.Name,
                    url = $"/guides/{fi.Name}",
                    sizeKb = Math.Round(fi.Length / 1024.0, 1)
                };
            })
            .ToList();

        return Ok(files);
    }

    [HttpGet("/api/bot/config")]
    public async Task<IActionResult> GetConfig(CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        return Ok(new
        {
            botMode = config.BotMode,
            allowedChatIds = config.AllowedChatIds,
            autoQuotaSaver = config.AutoQuotaSaver,
            hasBotToken = !string.IsNullOrWhiteSpace(config.BotToken),
            botTokenMasked = MaskSecret(config.BotToken),
            hasGeminiApiKey = !string.IsNullOrWhiteSpace(config.GeminiApiKey),
            geminiApiKeyMasked = MaskSecret(config.GeminiApiKey),
            geminiModel = config.GeminiModel,
            hasOpenRouterKey = !string.IsNullOrWhiteSpace(config.OpenRouterApiKey),
            openRouterApiKeyMasked = MaskSecret(config.OpenRouterApiKey),
            openRouterModel = config.OpenRouterModel,
            aiPrimaryProvider = config.AiPrimaryProvider,
            enableWebSearch = config.EnableWebSearch,
            systemPrompt = config.SystemPrompt,
            welcomeMessage = config.WelcomeMessage,
            fallbackMessage = config.FallbackMessage,
            enablePolling = config.EnablePolling,
            publicBaseUrl = config.PublicBaseUrl,
            enableSendPhotos = config.EnableSendPhotos,
            adminZaloChatId = config.AdminZaloChatId,
            ownerName = config.OwnerName,
            enableAdminEscalation = config.EnableAdminEscalation,
            guideImageCount = CountGuideImages(),
            hasWebhookSecret = !string.IsNullOrWhiteSpace(config.WebhookSecretToken),
            webhookSecretMasked = MaskSecret(config.WebhookSecretToken),
            hasGitHubToken = !string.IsNullOrWhiteSpace(config.GitHubToken),
            gitHubTokenMasked = MaskSecret(config.GitHubToken),
            gitHubRepo = config.GitHubRepo,
            hasThatimApiKey = !string.IsNullOrWhiteSpace(config.ThatimApiKey),
            thatimApiKeyMasked = MaskSecret(config.ThatimApiKey),
            updatedAt = config.UpdatedAt
        });
    }

    [HttpPost("/api/bot/config")]
    public async Task<IActionResult> UpdateConfig([FromBody] BotConfigUpdateDto dto, CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var previousMode = config.BotMode;

        if (!string.IsNullOrWhiteSpace(dto.BotMode))
        {
            config.BotMode = string.Equals(dto.BotMode.Trim(), BotConfigModel.ModePersonal, StringComparison.OrdinalIgnoreCase)
                ? BotConfigModel.ModePersonal
                : BotConfigModel.ModeHscbcc;
        }

        var modeChanged = !string.Equals(previousMode, config.BotMode, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(dto.BotToken))
            config.BotToken = dto.BotToken.Trim();

        if (dto.ClearGeminiApiKey)
            config.GeminiApiKey = string.Empty;
        else if (!string.IsNullOrWhiteSpace(dto.GeminiApiKey))
            config.GeminiApiKey = dto.GeminiApiKey.Trim();

        if (!string.IsNullOrWhiteSpace(dto.GeminiModel))
            config.GeminiModel = dto.GeminiModel.Trim();

        if (dto.ClearOpenRouterApiKey)
            config.OpenRouterApiKey = string.Empty;
        else if (!string.IsNullOrWhiteSpace(dto.OpenRouterApiKey))
            config.OpenRouterApiKey = dto.OpenRouterApiKey.Trim();

        if (dto.OpenRouterModel is not null)
            config.OpenRouterModel = string.IsNullOrWhiteSpace(dto.OpenRouterModel) ? "openrouter/free" : dto.OpenRouterModel.Trim();

        if (!string.IsNullOrWhiteSpace(dto.AiPrimaryProvider))
        {
            config.AiPrimaryProvider = string.Equals(dto.AiPrimaryProvider.Trim(), BotConfigModel.ProviderOpenRouter, StringComparison.OrdinalIgnoreCase)
                ? BotConfigModel.ProviderOpenRouter
                : BotConfigModel.ProviderGemini;
        }

        if (dto.EnableWebSearch.HasValue)
            config.EnableWebSearch = dto.EnableWebSearch.Value;

        var defaultSysForNewMode = config.IsPersonalMode
            ? BotConfigModel.PersonalDefaultSystemPrompt
            : BotConfigModel.DefaultSystemPrompt;
        var defaultWelcomeForNewMode = config.IsPersonalMode
            ? BotConfigModel.PersonalDefaultWelcomeMessage
            : BotConfigModel.DefaultWelcomeMessage;

        if (dto.SystemPrompt is not null)
        {
            var trimmedSys = dto.SystemPrompt.Trim();
            var isOldModeDefault = trimmedSys == BotConfigModel.DefaultSystemPrompt.Trim() ||
                                   trimmedSys == BotConfigModel.PersonalDefaultSystemPrompt.Trim();
            config.SystemPrompt = string.IsNullOrWhiteSpace(trimmedSys) || (modeChanged && isOldModeDefault)
                ? defaultSysForNewMode
                : trimmedSys;
        }
        else if (modeChanged)
        {
            config.SystemPrompt = defaultSysForNewMode;
        }

        if (dto.WelcomeMessage is not null)
        {
            var trimmedWelcome = dto.WelcomeMessage.Trim();
            var isOldWelcomeDefault = trimmedWelcome == BotConfigModel.DefaultWelcomeMessage.Trim() ||
                                       trimmedWelcome == BotConfigModel.PersonalDefaultWelcomeMessage.Trim();
            config.WelcomeMessage = string.IsNullOrWhiteSpace(trimmedWelcome) || (modeChanged && isOldWelcomeDefault)
                ? defaultWelcomeForNewMode
                : trimmedWelcome;
        }
        else if (modeChanged)
        {
            config.WelcomeMessage = defaultWelcomeForNewMode;
        }

        if (dto.FallbackMessage is not null)
            config.FallbackMessage = string.IsNullOrWhiteSpace(dto.FallbackMessage)
                ? BotConfigModel.DefaultFallbackMessage
                : dto.FallbackMessage.Trim();

        if (dto.EnablePolling.HasValue)
            config.EnablePolling = dto.EnablePolling.Value;

        if (!string.IsNullOrWhiteSpace(dto.WebhookSecretToken))
            config.WebhookSecretToken = dto.WebhookSecretToken.Trim();

        if (dto.PublicBaseUrl is not null)
            config.PublicBaseUrl = dto.PublicBaseUrl.Trim().TrimEnd('/');

        if (dto.EnableSendPhotos.HasValue)
            config.EnableSendPhotos = dto.EnableSendPhotos.Value;

        if (dto.AdminZaloChatId is not null)
            config.AdminZaloChatId = dto.AdminZaloChatId.Trim();

        if (dto.OwnerName is not null)
            config.OwnerName = string.IsNullOrWhiteSpace(dto.OwnerName) ? "Minh Đăng" : dto.OwnerName.Trim();

        if (dto.EnableAdminEscalation.HasValue)
            config.EnableAdminEscalation = dto.EnableAdminEscalation.Value;

        if (dto.AllowedChatIds is not null)
            config.AllowedChatIds = dto.AllowedChatIds.Trim();

        if (dto.AutoQuotaSaver.HasValue)
            config.AutoQuotaSaver = dto.AutoQuotaSaver.Value;

        if (dto.ClearGitHubToken)
            config.GitHubToken = string.Empty;
        else if (!string.IsNullOrWhiteSpace(dto.GitHubToken))
            config.GitHubToken = dto.GitHubToken.Trim();

        if (dto.GitHubRepo is not null)
        {
            var normalizedRepo = GitHubDevAgentService.NormalizeRepoSlug(dto.GitHubRepo);
            config.GitHubRepo = string.IsNullOrWhiteSpace(normalizedRepo)
                ? "dangcntt/zalo-bot-personal"
                : normalizedRepo;
        }

        if (dto.ClearThatimApiKey)
            config.ThatimApiKey = string.Empty;
        else if (!string.IsNullOrWhiteSpace(dto.ThatimApiKey))
            config.ThatimApiKey = dto.ThatimApiKey.Trim();

        await _db.SaveConfigAsync(config, ct);

        // Immediately verify connection with Zalo getMe if token present
        var botInfo = await _zaloClient.GetMeAsync(config.BotToken, ct);

        return Ok(new
        {
            message = "Đã lưu cấu hình Bot thành công.",
            botMode = config.BotMode,
            online = botInfo.Ok,
            botInfo,
            hasGeminiApiKey = !string.IsNullOrWhiteSpace(config.GeminiApiKey)
        });
    }

    [HttpPost("/api/bot/gemini-models")]
    public async Task<IActionResult> ListGeminiModels([FromBody] GeminiModelsRequestDto? dto, CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var apiKey = !string.IsNullOrWhiteSpace(dto?.ApiKey)
            ? dto.ApiKey.Trim()
            : config.GeminiApiKey;

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return BadRequest(new { message = "Chưa có Gemini API Key. Hãy dán Key miễn phí từ Google AI Studio trước." });
        }

        var (ok, models, error) = await _aiReply.ListAvailableGeminiModelsAsync(apiKey, ct);
        if (!ok)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Không tải được danh sách model từ Google: {error}" });
        }

        return Ok(new { models });
    }

    [HttpPost("/api/bot/webhook/register")]
    public async Task<IActionResult> RegisterWebhook(CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BotToken))
            return BadRequest(new { message = "Chưa cấu hình Zalo Bot Token." });

        var baseClean = (config.PublicBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!baseClean.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "PublicBaseUrl phải bắt đầu bằng https:// (ví dụ URL của Render hoặc ClawCloud Run) rồi bấm Lưu cấu hình trước." });

        if (string.IsNullOrWhiteSpace(config.WebhookSecretToken))
        {
            config.WebhookSecretToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        }

        var webhookUrl = $"{baseClean}/api/zalo/webhook";
        var (ok, err) = await _zaloClient.SetWebhookAsync(config.BotToken, webhookUrl, config.WebhookSecretToken, ct);
        if (!ok)
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Đăng ký Webhook với Zalo thất bại: {err}" });

        config.EnablePolling = false;
        await _db.SaveConfigAsync(config, ct);

        return Ok(new
        {
            message = $"Đã đăng ký Webhook thành công tại {webhookUrl} và tự động tắt Long-Polling.",
            webhookUrl,
            pollingEnabled = false
        });
    }

    [HttpPost("/api/bot/webhook/delete")]
    public async Task<IActionResult> DeleteWebhook(CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BotToken))
            return BadRequest(new { message = "Chưa cấu hình Zalo Bot Token." });

        var (ok, err) = await _zaloClient.DeleteWebhookAsync(config.BotToken, ct);
        if (!ok)
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Xóa Webhook trên Zalo thất bại: {err}" });

        config.EnablePolling = true;
        await _db.SaveConfigAsync(config, ct);

        return Ok(new
        {
            message = "Đã xóa Webhook trên Zalo và bật lại chế độ Long-Polling.",
            pollingEnabled = true
        });
    }

    [HttpPost("/api/bot/test-chat")]
    public async Task<IActionResult> TestChat([FromBody] TestChatRequestDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Question))
            return BadRequest(new { message = "Vui lòng nhập câu hỏi cần test." });

        var chatId = string.IsNullOrWhiteSpace(dto.ChatId) ? "WEB_ADMIN_TEST" : dto.ChatId.Trim();
        var sender = string.IsNullOrWhiteSpace(dto.SenderName) ? "Cán bộ Test" : dto.SenderName.Trim();
        var senderId = string.IsNullOrWhiteSpace(dto.SenderId) ? "WEB_ADMIN" : dto.SenderId.Trim();
        var cleaned = ZaloMessageProcessorService.CleanIncomingText(dto.Question, _zaloClient.CachedBotName, dto.IsGroupChat);

        var result = await _aiReply.GenerateReplyAsync(cleaned, chatId, sender, dto.IsGroupChat, ct, isWebTest: true, senderId: senderId);

        await _db.ChatLogs.InsertOneAsync(new ChatLogModel
        {
            MessageId = $"TEST_{Guid.NewGuid():N}",
            ChatId = chatId,
            ChatType = dto.IsGroupChat ? "GROUP_TEST" : "WEB_TEST",
            SenderId = senderId,
            SenderName = sender,
            Question = cleaned,
            Reply = result.Reply,
            MatchedSources = result.MatchedSources,
            SentImages = result.Images.Select(i => i.Url).ToList(),
            UsedAi = result.UsedAi,
            AiProvider = result.AiProvider,
            EscalatedToAdmin = result.NeedsAdminEscalation,
            EscalationReason = result.EscalationReason,
            CreatedAt = DateTime.UtcNow
        }, cancellationToken: ct);

        return Ok(result);
    }

    [HttpGet("/api/bot/logs")]
    public async Task<IActionResult> GetLogs([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        var logs = await _db.ChatLogs
            .Find(_ => true)
            .SortByDescending(x => x.CreatedAt)
            .Limit(safeLimit)
            .ToListAsync(ct);

        return Ok(logs);
    }

    [HttpGet("/api/bot/db-stats")]
    public async Task<IActionResult> GetDbStats(CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var dbStats = await _db.GetDatabaseStatsAsync(ct);
        var openRouterUsage = await _aiReply.GetOpenRouterKeyUsageAsync(config.OpenRouterApiKey, ct);
        return Ok(new
        {
            db = dbStats,
            openRouter = openRouterUsage
        });
    }

    [HttpPost("/api/bot/logs/clear")]
    public async Task<IActionResult> ClearLogs(CancellationToken ct)
    {
        var deleted = await _db.ClearChatLogsAndReclaimAsync(ct);
        await _db.ClearAllChatSessionsAsync(ct);
        _aiReply.ClearAllHistories();
        return Ok(new
        {
            deleted,
            message = $"Đã xóa sạch {deleted} bản ghi nhật ký khỏi MongoDB và giải phóng dung lượng!"
        });
    }

    [HttpPost("/api/bot/sessions/clear")]
    public async Task<IActionResult> ClearChatSession([FromBody] ClearSessionRequestDto? dto, CancellationToken ct)
    {
        if (dto?.ClearAll == true)
        {
            var deleted = await _db.ClearAllChatSessionsAsync(ct);
            _aiReply.ClearAllHistories();
            return Ok(new
            {
                ok = true,
                deleted,
                message = $"Đã xóa {deleted} phiên nhớ ngữ cảnh hội thoại."
            });
        }

        var chatId = string.IsNullOrWhiteSpace(dto?.ChatId) ? "WEB_ADMIN_TEST" : dto.ChatId.Trim();
        var senderId = string.IsNullOrWhiteSpace(dto?.SenderId) ? "WEB_ADMIN" : dto.SenderId.Trim();
        await _aiReply.ClearSessionHistoryAsync(chatId, senderId, ct);
        return Ok(new
        {
            ok = true,
            message = "Đã mở mạch hội thoại mới."
        });
    }

    [HttpGet("/api/bot/reminders")]
    public async Task<IActionResult> GetReminders([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        var list = await _db.Reminders
            .Find(_ => true)
            .SortByDescending(x => x.CreatedAt)
            .Limit(safeLimit)
            .ToListAsync(ct);

        return Ok(list);
    }

    [HttpPost("/api/bot/reminders")]
    public async Task<IActionResult> CreateReminder([FromBody] CreateReminderRequestDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Content))
            return BadRequest(new { message = "Vui lòng nhập nội dung nhắc việc." });

        var config = await _db.GetOrSeedConfigAsync(ct);
        var chatId = !string.IsNullOrWhiteSpace(dto.ChatId)
            ? dto.ChatId.Trim()
            : config.AdminZaloChatId?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(chatId))
            return BadRequest(new { message = "Chưa có Zalo Chat ID nhận nhắc việc (hãy nhập Chat ID hoặc gắn Zalo ID chủ sở hữu)." });

        var rawTime = (dto.RemindAtIso ?? string.Empty).Trim();
        DateTime remindAtUtc;
        if (rawTime.EndsWith('Z') || rawTime.Contains('+') || (rawTime.Length > 10 && rawTime[10..].Contains('-')))
        {
            if (!DateTimeOffset.TryParse(rawTime, out var dtoTime))
                return BadRequest(new { message = "Định dạng thời gian không hợp lệ." });
            remindAtUtc = dtoTime.UtcDateTime;
        }
        else if (DateTime.TryParse(rawTime, out var localVn))
        {
            // Browser <input type="datetime-local"> has no offset -> interpret as Vietnam time (UTC+7)
            remindAtUtc = DateTime.SpecifyKind(localVn.AddHours(-7), DateTimeKind.Utc);
        }
        else
        {
            return BadRequest(new { message = "Vui lòng chọn ngày giờ nhắc việc hợp lệ." });
        }

        if (remindAtUtc <= DateTime.UtcNow.AddSeconds(-10))
            return BadRequest(new { message = "Thời gian nhắc việc phải ở trong tương lai." });

        var repeatRule = string.Equals(dto.RepeatRule?.Trim(), "Weekly", StringComparison.OrdinalIgnoreCase)
            ? "Weekly"
            : "None";

        var code = await _db.GenerateNextReminderCodeAsync(ct);
        var reminder = new ReminderModel
        {
            ReminderCode = code,
            ChatId = chatId,
            ChatType = string.IsNullOrWhiteSpace(dto.ChatType) ? "PRIVATE" : dto.ChatType.Trim().ToUpperInvariant(),
            SenderId = string.IsNullOrWhiteSpace(dto.SenderId) ? (config.AdminZaloChatId ?? "ADMIN") : dto.SenderId.Trim(),
            SenderName = string.IsNullOrWhiteSpace(dto.SenderName) ? (config.OwnerName ?? "Minh Đăng") : dto.SenderName.Trim(),
            Content = dto.Content.Trim(),
            RemindAtUtc = remindAtUtc,
            Status = "Pending",
            RepeatRule = repeatRule,
            CreatedAt = DateTime.UtcNow
        };
        await _db.Reminders.InsertOneAsync(reminder, cancellationToken: ct);

        return Ok(new
        {
            message = $"Đã tạo lịch nhắc việc #{code} thành công.",
            reminder
        });
    }

    [HttpDelete("/api/bot/reminders/{code}")]
    public async Task<IActionResult> DeleteReminder(string code, CancellationToken ct)
    {
        var cleanCode = (code ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cleanCode))
            return BadRequest(new { message = "Thiếu mã nhắc việc." });

        var res = await _db.Reminders.DeleteOneAsync(x => x.ReminderCode == cleanCode, ct);
        if (res.DeletedCount == 0)
            return NotFound(new { message = $"Không tìm thấy lịch nhắc việc #{cleanCode}." });

        return Ok(new { message = $"Đã xóa lịch nhắc việc #{cleanCode}." });
    }

    [HttpGet("/api/bot/notes")]
    public async Task<IActionResult> GetNotes([FromQuery] string? q = null, [FromQuery] int limit = 60, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var matched = await _db.SearchNotesAsync(null, null, q, safeLimit, ct);
            return Ok(matched);
        }

        var list = await _db.Notes
            .Find(_ => true)
            .SortByDescending(x => x.CreatedAt)
            .Limit(safeLimit)
            .ToListAsync(ct);
        return Ok(list);
    }

    [HttpPost("/api/bot/notes")]
    public async Task<IActionResult> CreateNote([FromBody] CreateNoteRequestDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Content))
            return BadRequest(new { message = "Vui lòng nhập nội dung ghi chú." });

        var config = await _db.GetOrSeedConfigAsync(ct);
        var content = dto.Content.Trim();
        var title = !string.IsNullOrWhiteSpace(dto.Title)
            ? dto.Title.Trim()
            : (content.Length > 60 ? content[..57].TrimEnd() + "..." : content);

        var code = await _db.GenerateNextNoteCodeAsync(ct);
        var note = new PersonalNoteModel
        {
            NoteCode = code,
            ChatId = string.IsNullOrWhiteSpace(dto.ChatId) ? (config.AdminZaloChatId ?? "ADMIN") : dto.ChatId.Trim(),
            SenderId = string.IsNullOrWhiteSpace(dto.SenderId) ? (config.AdminZaloChatId ?? "ADMIN") : dto.SenderId.Trim(),
            SenderName = string.IsNullOrWhiteSpace(dto.SenderName) ? (config.OwnerName ?? "Minh Đăng") : dto.SenderName.Trim(),
            Title = title,
            Content = content,
            NormalizedSearch = DocumentParserService.NormalizeForSearch($"{title} {content}"),
            CreatedAt = DateTime.UtcNow
        };
        await _db.Notes.InsertOneAsync(note, cancellationToken: ct);

        return Ok(new
        {
            message = $"Đã lưu ghi chú #{code} thành công.",
            note
        });
    }

    [HttpDelete("/api/bot/notes/{code}")]
    public async Task<IActionResult> DeleteNote(string code, CancellationToken ct)
    {
        var cleanCode = (code ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cleanCode))
            return BadRequest(new { message = "Thiếu mã ghi chú." });

        var res = await _db.Notes.DeleteOneAsync(x => x.NoteCode == cleanCode, ct);
        if (res.DeletedCount == 0)
            return NotFound(new { message = $"Không tìm thấy ghi chú #{cleanCode}." });

        return Ok(new { message = $"Đã xóa ghi chú #{cleanCode}." });
    }

    [HttpGet("/api/bot/private-chats")]
    public async Task<IActionResult> GetPrivateChats(CancellationToken ct)
    {
        var logs = await _db.ChatLogs
            .Find(x => x.ChatType == "PRIVATE" && x.ChatId != "" && !x.ChatId.StartsWith("TEST_"))
            .SortByDescending(x => x.CreatedAt)
            .Limit(100)
            .ToListAsync(ct);

        var recent = logs
            .GroupBy(x => x.ChatId)
            .Select(g => g.First())
            .Take(20)
            .Select(x => new
            {
                chatId = x.ChatId,
                senderName = x.SenderName,
                lastMessageAt = x.CreatedAt
            })
            .ToList();

        return Ok(recent);
    }

    [HttpPost("/api/bot/test-admin-notify")]
    public async Task<IActionResult> TestAdminNotify([FromBody] BotConfigUpdateDto? dto, CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var targetChatId = !string.IsNullOrWhiteSpace(dto?.AdminZaloChatId)
            ? dto.AdminZaloChatId.Trim()
            : config.AdminZaloChatId;

        if (string.IsNullOrWhiteSpace(targetChatId))
            return BadRequest(new { message = "Chưa nhập mã Zalo Chat ID nhận chuyển tiếp. Anh hãy chat riêng với Bot HSCBCC chữ /myid rồi dán mã vào ô." });

        if (string.IsNullOrWhiteSpace(config.BotToken))
            return BadRequest(new { message = "Chưa cấu hình Zalo Bot Token." });

        var testMsg = "✅ Kiểm tra kết nối nhận chuyển tiếp từ Bot HSCBCC thành công!\nCác câu hỏi nghiệp vụ chưa có trong tài liệu HDSD sẽ được tự động chuyển về Zalo này.";
        var (ok, err) = await _zaloClient.SendMessageAsync(config.BotToken, targetChatId, testMsg, ct);

        if (!ok)
            return StatusCode(502, new { message = $"Gửi tin tới Zalo ({targetChatId}) thất bại: {err}" });

        return Ok(new { message = $"Đã gửi tin nhắn kiểm tra tới Zalo Chat ID {targetChatId} thành công!" });
    }

    [HttpGet("/api/bot/groups")]
    public async Task<IActionResult> GetGroups(CancellationToken ct)
    {
        var groupIdsFromLogs = await _db.ChatLogs
            .Find(x => x.ChatType == "GROUP" && x.ChatId != "")
            .Project(x => x.ChatId)
            .ToListAsync(ct);

        foreach (var gid in groupIdsFromLogs.Distinct())
        {
            await _db.EnsureGroupTrackedAsync(gid, detectedTitle: null, ct);
        }

        var groups = await _db.GroupAliases
            .Find(_ => true)
            .SortByDescending(x => x.UpdatedAt)
            .ToListAsync(ct);

        return Ok(groups);
    }

    [HttpPost("/api/bot/groups")]
    public async Task<IActionResult> SaveGroupAlias([FromBody] GroupAliasUpdateDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.GroupId))
            return BadRequest(new { message = "Thiếu mã GroupId." });

        await _db.UpsertGroupAliasAsync(dto.GroupId, dto.GroupName, ct);
        return Ok(new { message = $"Đã lưu tên nhóm cho mã {dto.GroupId}." });
    }

    [HttpGet("/api/bot/tickets")]
    public async Task<IActionResult> GetTickets([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 200);
        var tickets = await _db.SupportTickets
            .Find(_ => true)
            .SortByDescending(x => x.CreatedAt)
            .Limit(safeLimit)
            .ToListAsync(ct);

        var pendingCount = await _db.SupportTickets.CountDocumentsAsync(x => x.Status == "Pending", cancellationToken: ct);
        return Ok(new { pendingCount, items = tickets });
    }

    [HttpPost("/api/bot/tickets/reply")]
    public async Task<IActionResult> ReplyTicket([FromBody] ReplyTicketRequestDto dto, CancellationToken ct)
    {
        var (ok, message, ticket) = await _processor.ReplyToTicketAsync(dto.TicketCode, dto.ReplyText, dto.LearnToKb, ct);
        if (!ok)
            return BadRequest(new { message });

        return Ok(new { message, ticket });
    }

    [HttpGet("/api/bot/dev-jobs")]
    public async Task<IActionResult> GetDevJobs([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 100);
        var config = await _db.GetOrSeedConfigAsync(ct);
        var items = await _db.DevJobs
            .Find(_ => true)
            .SortByDescending(x => x.UpdatedAtUtc)
            .Limit(safeLimit)
            .ToListAsync(ct);

        if (!string.IsNullOrWhiteSpace(config.GitHubToken))
        {
            var synced = 0;
            foreach (var job in items.Where(x => x.Status == DevJobModel.StatusRunning && x.PullRequestNumber is null))
            {
                if (synced >= 3)
                    break;
                synced++;
                var (found, prNum, prUrl) = await _githubDev.SyncOpenPullRequestAsync(config, job, ct);
                if (found && prNum.HasValue)
                {
                    job.Status = DevJobModel.StatusReadyForReview;
                    job.PullRequestNumber = prNum;
                    job.PullRequestUrl = prUrl ?? string.Empty;
                    job.UpdatedAtUtc = DateTime.UtcNow;
                    await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
                }
            }
        }

        var pendingCount = items.Count(x =>
            x.Status == DevJobModel.StatusProposed || x.Status == DevJobModel.StatusReadyForReview);

        return Ok(new
        {
            pendingCount,
            hasGitHubToken = !string.IsNullOrWhiteSpace(config.GitHubToken),
            gitHubRepo = config.GitHubRepo,
            items
        });
    }

    [HttpPost("/api/bot/dev-jobs/action")]
    public async Task<IActionResult> RunDevJobAction([FromBody] DevJobActionRequestDto dto, CancellationToken ct)
    {
        var action = (dto.Action ?? string.Empty).Trim().ToLowerInvariant();
        var config = await _db.GetOrSeedConfigAsync(ct);
        var repoSlug = GitHubDevAgentService.NormalizeRepoSlug(config.GitHubRepo);
        if (string.IsNullOrWhiteSpace(repoSlug))
            repoSlug = "dangcntt/zalo-bot-personal";

        if (action == "create")
        {
            var prompt = (dto.Note ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(prompt))
                return BadRequest(new { message = "Vui lòng nhập mô tả chức năng cần AI code." });

            var code = await _db.GenerateNextDevJobCodeAsync(ct);
            var job = new DevJobModel
            {
                JobCode = code,
                Status = DevJobModel.StatusRunning,
                Source = DevJobModel.SourceOwnerDirect,
                ProposerId = config.AdminZaloChatId ?? "WEB_ADMIN",
                ProposerName = string.IsNullOrWhiteSpace(config.OwnerName) ? "Minh Đăng" : config.OwnerName.Trim(),
                ProposerChatId = config.AdminZaloChatId ?? string.Empty,
                ProposerIsGroup = false,
                Prompt = prompt,
                RepoSlug = repoSlug,
                BranchName = $"bot/{code.ToLowerInvariant()}",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };

            var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, job, "code", ct);
            if (!ok)
            {
                job.Status = DevJobModel.StatusProposed;
                job.LastError = msg;
            }
            await _db.DevJobs.InsertOneAsync(job, cancellationToken: ct);

            return ok
                ? Ok(new { ok = true, message = $"Đã giao Job #{code} cho máy ảo GitHub Actions!", job })
                : BadRequest(new { ok = false, message = $"Đã lưu Job #{code} nhưng chưa chạy được workflow: {msg}", job });
        }

        var existing = await _db.FindDevJobByCodeAsync(dto.JobCode, ct);
        if (existing is null)
            return NotFound(new { message = "Không tìm thấy Dev Job tương ứng." });

        switch (action)
        {
            case "chay":
            {
                if (existing.Status == DevJobModel.StatusMerged)
                    return BadRequest(new { message = $"Job #{existing.JobCode} đã merge rồi." });

                var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, existing, "code", ct);
                if (!ok)
                {
                    existing.LastError = msg;
                    existing.UpdatedAtUtc = DateTime.UtcNow;
                    await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                    return BadRequest(new { message = msg });
                }

                existing.Status = DevJobModel.StatusRunning;
                existing.PullRequestNumber = null;
                existing.PullRequestUrl = string.Empty;
                existing.LastError = string.Empty;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                return Ok(new { ok = true, message = $"Đã kích hoạt máy ảo chạy Job #{existing.JobCode}!", job = existing });
            }

            case "sua":
            {
                var note = (dto.Note ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(note))
                    return BadRequest(new { message = "Vui lòng nhập yêu cầu chỉnh sửa thêm." });

                existing.RevisionNotes.Add(note);
                var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, existing, "revise", ct);
                if (!ok)
                {
                    existing.LastError = msg;
                    existing.UpdatedAtUtc = DateTime.UtcNow;
                    await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                    return BadRequest(new { message = msg });
                }

                existing.Status = DevJobModel.StatusRunning;
                existing.PullRequestNumber = null;
                existing.PullRequestUrl = string.Empty;
                existing.LastError = string.Empty;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                return Ok(new { ok = true, message = $"Đã gửi yêu cầu sửa cho Job #{existing.JobCode}!", job = existing });
            }

            case "duyet":
            {
                var (ok, msg, prNum, prUrl) = await _githubDev.MergePullRequestAsync(config, existing, ct);
                if (!ok)
                {
                    var isConflict = msg.Contains("conflict", StringComparison.OrdinalIgnoreCase) ||
                                     msg.Contains("405", StringComparison.OrdinalIgnoreCase) ||
                                     msg.Contains("not mergeable", StringComparison.OrdinalIgnoreCase);
                    if (isConflict)
                    {
                        await _githubDev.CancelPullRequestAndBranchAsync(config, existing, ct);
                        existing.PullRequestNumber = null;
                        existing.PullRequestUrl = string.Empty;
                        var (reOk, reMsg) = await _githubDev.DispatchWorkflowAsync(config, existing, "code", ct);
                        if (reOk)
                        {
                            existing.Status = DevJobModel.StatusRunning;
                            existing.LastError = "Đang tự đồng bộ & code lại trên main mới để xử lý merge conflict.";
                            existing.UpdatedAtUtc = DateTime.UtcNow;
                            await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                            return Ok(new
                            {
                                ok = true,
                                message = $"PR cũ bị conflict với main mới! Đã tự đóng PR cũ và cho máy ảo code lại #{existing.JobCode} sạch sẽ (~1 phút).",
                                job = existing
                            });
                        }
                        return BadRequest(new { message = $"{msg} | Tự chạy lại lỗi: {reMsg}" });
                    }
                    return BadRequest(new { message = msg });
                }

                existing.Status = DevJobModel.StatusMerged;
                if (prNum.HasValue) existing.PullRequestNumber = prNum;
                if (!string.IsNullOrWhiteSpace(prUrl)) existing.PullRequestUrl = prUrl;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                return Ok(new { ok = true, message = msg, job = existing });
            }

            case "huy":
            {
                var (_, msg) = await _githubDev.CancelPullRequestAndBranchAsync(config, existing, ct);
                existing.Status = DevJobModel.StatusCancelled;
                existing.PullRequestNumber = null;
                existing.PullRequestUrl = string.Empty;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                return Ok(new { ok = true, message = msg, job = existing });
            }

            case "tuchoi":
            {
                existing.Status = DevJobModel.StatusRejected;
                if (!string.IsNullOrWhiteSpace(dto.Note))
                    existing.LastError = $"Từ chối: {dto.Note.Trim()}";
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == existing.Id, existing, cancellationToken: ct);
                return Ok(new { ok = true, message = $"Đã từ chối đề xuất #{existing.JobCode}.", job = existing });
            }

            default:
                return BadRequest(new { message = "Hành động không hợp lệ (hỗ trợ: create, chay, sua, duyet, huy, tuchoi)." });
        }
    }

    [HttpPost("/api/bot/dev-jobs/callback")]
    public async Task<IActionResult> ReceiveDevJobCallback([FromBody] DevJobCallbackDto dto, CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);
        var expectedSecret = config.WebhookSecretToken?.Trim() ?? string.Empty;
        var providedSecret = Request.Headers["X-Dev-Callback-Secret"].FirstOrDefault()?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(expectedSecret) ||
            string.IsNullOrWhiteSpace(providedSecret) ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedSecret),
                Encoding.UTF8.GetBytes(providedSecret)))
        {
            return Unauthorized(new { message = "Invalid X-Dev-Callback-Secret" });
        }

        var job = await _db.FindDevJobByCodeAsync(dto.JobCode, ct);
        if (job is null)
            return NotFound(new { message = $"Không tìm thấy job {dto.JobCode}" });

        job.Status = dto.Ok ? DevJobModel.StatusReadyForReview : DevJobModel.StatusFailed;
        if (!string.IsNullOrWhiteSpace(dto.BranchName)) job.BranchName = dto.BranchName.Trim();
        if (dto.PullRequestNumber.HasValue)
        {
            job.PullRequestNumber = dto.PullRequestNumber;
            if (!string.IsNullOrWhiteSpace(dto.PullRequestUrl)) job.PullRequestUrl = dto.PullRequestUrl.Trim();
        }
        else
        {
            job.PullRequestNumber = null;
            job.PullRequestUrl = string.Empty;
        }
        if (!string.IsNullOrWhiteSpace(dto.CompareUrl)) job.CompareUrl = dto.CompareUrl.Trim();
        if (!string.IsNullOrWhiteSpace(dto.Summary)) job.Summary = dto.Summary.Trim();
        if (dto.ChangedFiles is { Count: > 0 }) job.ChangedFiles = dto.ChangedFiles;
        if (!string.IsNullOrWhiteSpace(dto.BuildOutput)) job.BuildOutput = dto.BuildOutput.Trim();
        job.LastError = dto.Ok ? string.Empty : (dto.Error?.Trim() ?? "AI Coder hoặc dotnet build thất bại.");
        job.UpdatedAtUtc = DateTime.UtcNow;

        if (dto.Ok && job.PullRequestNumber is null && !string.IsNullOrWhiteSpace(config.GitHubToken))
        {
            var (prOk, prNum, prUrl, _) = await _githubDev.EnsurePullRequestAsync(config, job, ct);
            if (prOk && prNum.HasValue)
            {
                job.PullRequestNumber = prNum;
                if (!string.IsNullOrWhiteSpace(prUrl))
                    job.PullRequestUrl = prUrl;
            }
        }

        await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);

        if (!string.IsNullOrWhiteSpace(config.AdminZaloChatId) && !string.IsNullOrWhiteSpace(config.BotToken))
        {
            string notifyText;
            if (dto.Ok)
            {
                var filesText = job.ChangedFiles.Count > 0
                    ? string.Join(", ", job.ChangedFiles.Take(6))
                    : "(xem trong PR)";
                var linkLine = !string.IsNullOrWhiteSpace(job.PullRequestUrl)
                    ? job.PullRequestUrl
                    : job.CompareUrl;
                notifyText =
                    $"""
                    🧪 NHÁNH CODE #{job.JobCode} ĐÃ BUILD XANH!
                    🌿 Branch: {job.BranchName}
                    📄 File sửa: {filesText}
                    📌 Tóm tắt: {job.Summary}
                    🔗 Xem Diff / PR: {linkLine}

                    👉 Nhắn /duyet {job.JobCode} để merge main & tự deploy Render
                    👉 Nhắn /sua {job.JobCode} <yêu cầu> để sửa tiếp
                    👉 Nhắn /huy {job.JobCode} để xóa nhánh nháp
                    """.Replace("\r\n", "\n");
            }
            else
            {
                notifyText =
                    $"""
                    ❌ JOB #{job.JobCode} CHẠY THẤT BẠI
                    🌿 Branch: {job.BranchName}
                    ⚠️ Lỗi: {job.LastError}

                    👉 Gõ /chay {job.JobCode} để thử lại hoặc /huy {job.JobCode} để hủy.
                    """.Replace("\r\n", "\n");
            }

            _ = _zaloClient.SendMessageAsync(config.BotToken, config.AdminZaloChatId.Trim(), notifyText, CancellationToken.None);
        }

        return Ok(new { ok = true, jobCode = job.JobCode, status = job.Status });
    }

    [HttpGet("/quick-reply/{code}")]
    public IActionResult QuickReplyPage(string code)
    {
        var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
        var filePath = Path.Combine(webRoot, "quick-reply.html");
        if (!System.IO.File.Exists(filePath))
            return NotFound("quick-reply.html not found");

        return PhysicalFile(filePath, "text/html; charset=utf-8");
    }

    [HttpGet("/api/quick-reply/{code}")]
    public async Task<IActionResult> GetQuickReplyTicket(string code, [FromQuery] string? k, CancellationToken ct)
    {
        var cleanCode = (code ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        var ticket = await _db.SupportTickets.Find(x => x.TicketCode == cleanCode).FirstOrDefaultAsync(ct);

        if (ticket is null ||
            string.IsNullOrWhiteSpace(ticket.ReplyToken) ||
            string.IsNullOrWhiteSpace(k) ||
            !string.Equals(ticket.ReplyToken, k.Trim(), StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Liên kết không hợp lệ hoặc không có quyền truy cập phiếu này." });
        }

        var isGroup = ticket.TargetChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase);
        var groupName = isGroup ? await _db.GetGroupNameAsync(ticket.TargetChatId, ct) : string.Empty;

        return Ok(new
        {
            ticketCode = ticket.TicketCode,
            senderName = ticket.SenderName,
            senderId = ticket.SenderId,
            targetChatType = ticket.TargetChatType,
            targetChatId = ticket.TargetChatId,
            groupName = !string.IsNullOrWhiteSpace(groupName) ? groupName : ticket.GroupName,
            question = ticket.Question,
            escalationReason = ticket.EscalationReason,
            status = ticket.Status,
            adminReply = ticket.AdminReply,
            learnedToKb = ticket.LearnedToKb,
            createdAt = ticket.CreatedAt,
            repliedAt = ticket.RepliedAt
        });
    }

    [HttpPost("/api/quick-reply/{code}")]
    public async Task<IActionResult> SubmitQuickReply(string code, [FromBody] ReplyTicketRequestDto dto, CancellationToken ct)
    {
        var cleanCode = (code ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        var ticket = await _db.SupportTickets.Find(x => x.TicketCode == cleanCode).FirstOrDefaultAsync(ct);

        if (ticket is null ||
            string.IsNullOrWhiteSpace(ticket.ReplyToken) ||
            string.IsNullOrWhiteSpace(dto.Token) ||
            !string.Equals(ticket.ReplyToken, dto.Token.Trim(), StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "Liên kết không hợp lệ hoặc đã hết hạn." });
        }

        if (string.Equals(ticket.Status, "Replied", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { message = $"Phiếu #{ticket.TicketCode} đã được trả lời trước đó.", ticket });
        }

        var (ok, message, updated) = await _processor.ReplyToTicketAsync(cleanCode, dto.ReplyText, dto.LearnToKb, ct);
        if (!ok)
            return BadRequest(new { message });

        var config = await _db.GetOrSeedConfigAsync(ct);
        if (!string.IsNullOrWhiteSpace(config.AdminZaloChatId) && !string.IsNullOrWhiteSpace(config.BotToken))
        {
            await _zaloClient.SendMessageAsync(config.BotToken, config.AdminZaloChatId.Trim(), message, ct);
        }

        return Ok(new { message, ticket = updated });
    }

    /// <summary>
    /// Webhook endpoint sẵn sàng khi triển khai lên server HTTPS cố định (dùng setWebhook của Zalo Bot).
    /// </summary>
    [HttpPost("/api/zalo/webhook")]
    public async Task<IActionResult> ReceiveWebhook([FromBody] JsonElement body, CancellationToken ct)
    {
        var config = await _db.GetOrSeedConfigAsync(ct);

        if (!string.IsNullOrWhiteSpace(config.WebhookSecretToken))
        {
            var headerSecret = Request.Headers["X-Bot-Api-Secret-Token"].FirstOrDefault();
            if (!string.Equals(headerSecret, config.WebhookSecretToken, StringComparison.Ordinal))
            {
                return Unauthorized(new { message = "Invalid X-Bot-Api-Secret-Token" });
            }
        }

        var incoming = ZaloBotClient.ParseUpdateElement(body);
        if (incoming is not null)
        {
            // Return 200 OK immediately to Zalo so slow tasks (YouTube/TikTok, /web, image vision)
            // never get aborted by Zalo's 5-10s webhook timeout.
            _ = Task.Run(async () =>
            {
                using var bgCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                try
                {
                    await _processor.ProcessIncomingAsync(incoming, bgCts.Token);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Lỗi xử lý nền Zalo Webhook (ChatId={ChatId}, MsgId={MsgId}).",
                        incoming.ChatId,
                        incoming.MessageId);
                }
            });
        }

        return Ok(new { ok = true });
    }

    [HttpGet("/api/sticker/download")]
    public IActionResult DownloadSticker([FromQuery] string? q)
    {
        var keyword = string.IsNullOrWhiteSpace(q) ? "sticker" : q.Trim();
        var svgContent = $"<svg xmlns='http://www.w3.org/2000/svg' width='512' height='512'><rect width='100%' height='100%' fill='%236366f1'/><text x='50%' y='50%' font-size='48' fill='white' font-family='sans-serif' text-anchor='middle' dominant-baseline='middle'>{System.Net.WebUtility.HtmlEncode(keyword)}</text></svg>";
        var bytes = Encoding.UTF8.GetBytes(svgContent);
        return File(bytes, "image/svg+xml", $"sticker-{Guid.NewGuid().ToString()[..8]}.svg");
    }

    private int CountGuideImages()
    {
        var dir = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), "guides");
        if (!Directory.Exists(dir))
            return 0;

        return Directory.EnumerateFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
            .Count(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    }

    private static string MaskSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
            return string.Empty;

        var s = secret.Trim();
        if (s.Length <= 10)
            return new string('*', s.Length);

        return $"{s[..6]}••••••••{s[^4..]}";
    }
}
