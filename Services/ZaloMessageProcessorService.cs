using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Driver;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public partial class ZaloMessageProcessorService
{
    private readonly BotMongoContext _db;
    private readonly AiReplyService _aiReply;
    private readonly ZaloBotClient _zaloClient;
    private readonly KnowledgeBaseService _kb;
    private readonly GitHubDevAgentService _githubDev;
    private readonly ExchangeRateService _exchangeRate;
    private readonly D103Service _d103Service;
    private readonly DeployResultNotificationService _deployNotify;
    private readonly ThatimApiService _thatimApi;
    private readonly ILogger<ZaloMessageProcessorService> _logger;

    private static readonly ConcurrentDictionary<string, DateTime> ProcessedMessageIds = new();

    public ZaloMessageProcessorService(
        BotMongoContext db,
        AiReplyService aiReply,
        ZaloBotClient zaloClient,
        KnowledgeBaseService kb,
        GitHubDevAgentService githubDev,
        ExchangeRateService exchangeRate,
        D103Service d103Service,
        DeployResultNotificationService deployNotify,
        ThatimApiService thatimApi,
        ILogger<ZaloMessageProcessorService> logger)
    {
        _db = db;
        _aiReply = aiReply;
        _zaloClient = zaloClient;
        _kb = kb;
        _githubDev = githubDev;
        _exchangeRate = exchangeRate;
        _d103Service = d103Service;
        _deployNotify = deployNotify;
        _thatimApi = thatimApi;
        _logger = logger;
    }

    public async Task ProcessIncomingAsync(ZaloIncomingMessageDto incoming, CancellationToken ct = default)
    {
        if (incoming.SenderIsBot)
            return;

        var evt = (incoming.EventName ?? string.Empty).Trim();
        var isTextEvent = string.IsNullOrWhiteSpace(evt) ||
                          evt.Equals("message.text.received", StringComparison.OrdinalIgnoreCase);
        var isImageEvent = evt.Equals("message.image.received", StringComparison.OrdinalIgnoreCase);
        var isFileOrUnsupportedEvent = evt.Equals("message.file.received", StringComparison.OrdinalIgnoreCase) ||
                                       evt.Equals("message.file", StringComparison.OrdinalIgnoreCase) ||
                                       evt.Equals("message.unsupported.received", StringComparison.OrdinalIgnoreCase) ||
                                       evt.Equals("message.unsupported", StringComparison.OrdinalIgnoreCase);

        if (!isTextEvent && !isImageEvent && !isFileOrUnsupportedEvent)
            return;

        if (string.IsNullOrWhiteSpace(incoming.ChatId))
            return;

        if (isTextEvent && string.IsNullOrWhiteSpace(incoming.Text))
            return;

        if (isImageEvent && string.IsNullOrWhiteSpace(incoming.PhotoUrl))
            return;

        // Deduplicate message_id (memory + MongoDB)
        if (!string.IsNullOrWhiteSpace(incoming.MessageId))
        {
            PruneOldIds();
            if (!ProcessedMessageIds.TryAdd(incoming.MessageId, DateTime.UtcNow))
                return;

            var existsInDb = await _db.ChatLogs
                .Find(x => x.MessageId == incoming.MessageId)
                .AnyAsync(ct);

            if (existsInDb)
                return;
        }

        var config = await _db.GetOrSeedConfigAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BotToken))
            return;

        var isGroup = incoming.ChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase);
        if (isGroup && string.IsNullOrWhiteSpace(_zaloClient.CachedBotName))
        {
            await _zaloClient.GetMeAsync(config.BotToken, ct);
        }

        var rawQuestion = isImageEvent
            ? (string.IsNullOrWhiteSpace(incoming.Caption) ? incoming.Text : incoming.Caption)
            : incoming.Text;
        var cleanQuestion = CleanIncomingText(rawQuestion, _zaloClient.CachedBotName, isGroup);

        var isMyIdCommand = !isImageEvent &&
                            !isFileOrUnsupportedEvent &&
                            !isGroup &&
                            cleanQuestion.Equals("/myid", StringComparison.OrdinalIgnoreCase);
        if (!isMyIdCommand && !IsChatAllowed(config, incoming.ChatId, incoming.SenderId))
        {
            _logger.LogInformation(
                "Bỏ qua tin nhắn từ ChatId={ChatId}, SenderId={SenderId} do không nằm trong AllowedChatIds (Mode={BotMode}).",
                incoming.ChatId,
                incoming.SenderId,
                config.BotMode);
            return;
        }

        if (isGroup)
        {
            await _db.EnsureGroupTrackedAsync(incoming.ChatId, incoming.ChatTitle, ct);
        }

        try
        {
            await _db.RecordInboundParticipantAsync(incoming.SenderId, isGroup ? incoming.ChatId : null, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không ghi nhận được thông tin người dùng/nhóm vào quota tháng.");
        }

        var isAdminSender = !string.IsNullOrWhiteSpace(config.AdminZaloChatId) &&
                            string.Equals(incoming.SenderId, config.AdminZaloChatId.Trim(), StringComparison.Ordinal);

        if (!isImageEvent && !isFileOrUnsupportedEvent &&
            (cleanQuestion.Equals("/", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.Equals("/lenh", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.Equals("/trogiup", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.Equals("/help", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.Equals("/commands", StringComparison.OrdinalIgnoreCase)))
        {
            var helpText = GetSlashCommandsHelpMessage(isAdminSender, config.IsPersonalMode);
            await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, helpText, ct);
            return;
        }

        if (!isImageEvent && !isFileOrUnsupportedEvent &&
            (cleanQuestion.Equals("/tygia", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/tygia ", StringComparison.OrdinalIgnoreCase)))
        {
            var ratesText = await _exchangeRate.GetExchangeRatesAsync(ct);
            await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, ratesText, ct);
            return;
        }

        if (!isImageEvent && !isFileOrUnsupportedEvent &&
            (cleanQuestion.Equals("/sticker", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/sticker ", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.Equals("/taosticker", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/taosticker ", StringComparison.OrdinalIgnoreCase)))
        {
            var param = string.Empty;
            if (cleanQuestion.StartsWith("/taosticker", StringComparison.OrdinalIgnoreCase))
            {
                param = cleanQuestion.Length > 11 ? cleanQuestion[11..].Trim() : string.Empty;
            }
            else if (cleanQuestion.StartsWith("/sticker", StringComparison.OrdinalIgnoreCase))
            {
                param = cleanQuestion.Length > 8 ? cleanQuestion[8..].Trim() : string.Empty;
            }

            var baseUrl = string.IsNullOrWhiteSpace(config.PublicBaseUrl) ? "https://zalobothscb.onrender.com" : config.PublicBaseUrl.TrimEnd('/');
            var stickerMsg = string.IsNullOrWhiteSpace(param)
                ? "🎨 Hướng dẫn tạo Sticker: Gửi ảnh kèm chú thích hoặc gõ /sticker <tên/chủ đề> để bot tạo link tải sticker định dạng PNG/WebP trong suốt chuẩn Zalo."
                : $"🎨 Đã tạo link tải sticker public cho từ khóa: \"{param}\". Bạn có thể tải xuống gói sticker qua đường dẫn công khai sau:\n{baseUrl}/api/sticker/download?q={Uri.EscapeDataString(param)}";
            
            await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, stickerMsg, ct);
            return;
        }

        if (!isImageEvent && !isFileOrUnsupportedEvent &&
            (cleanQuestion.Equals("/d103", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/d103 ", StringComparison.OrdinalIgnoreCase)))
        {
            var reply = await _d103Service.ProcessCommandAsync(cleanQuestion, incoming, ct);
            await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, reply, ct);
            return;
        }

        // Admin-only group command: /datnhom <Tên nhóm> (enabled in both Personal and HSCBCC modes)
        if (isGroup && isAdminSender &&
            (cleanQuestion.Equals("/datnhom", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/datnhom ", StringComparison.OrdinalIgnoreCase)))
        {
            var newGroupName = cleanQuestion.Length > 8 ? cleanQuestion[8..].Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(newGroupName))
            {
                var botTag = !string.IsNullOrWhiteSpace(_zaloClient.CachedBotName)
                    ? _zaloClient.CachedBotName.Trim()
                    : (config.IsPersonalMode ? "Bot Của Minh Đăng" : "Bot HSCBCC");
                await _zaloClient.SendMessageAsync(
                    config.BotToken,
                    incoming.ChatId,
                    $"Cú pháp đặt tên nhóm: @{botTag} /datnhom <Tên nhóm>\nVí dụ: @{botTag} /datnhom Full Stack",
                    ct);
            }
            else
            {
                await _db.UpsertGroupAliasAsync(incoming.ChatId, newGroupName, ct);
                await _zaloClient.SendMessageAsync(
                    config.BotToken,
                    incoming.ChatId,
                    $"✅ Đã lưu tên nhóm này là: \"{newGroupName}\" (Mã nhóm: {incoming.ChatId}).",
                    ct);
            }
            return;
        }

        // Admin-only private commands:
        // 1) /ds or /phieu -> list pending tickets with 1-tap links
        // 2) > <ReplyText> -> reply directly to latest pending ticket
        // 3) 102 <ReplyText> / T102 <ReplyText> / #T102 <ReplyText> / /traloi T102 <ReplyText> -> reply to specific ticket
        if (!config.IsPersonalMode && !isGroup && isAdminSender)
        {
            if (cleanQuestion.Equals("/ds", StringComparison.OrdinalIgnoreCase) ||
                cleanQuestion.Equals("/phieu", StringComparison.OrdinalIgnoreCase))
            {
                await SendPendingTicketsListAsync(config, incoming.ChatId, ct);
                return;
            }

            if (cleanQuestion.StartsWith('>'))
            {
                var quickBody = cleanQuestion[1..].Trim();
                if (string.IsNullOrWhiteSpace(quickBody))
                {
                    await _zaloClient.SendMessageAsync(
                        config.BotToken,
                        incoming.ChatId,
                        "Cú pháp trả lời nhanh phiếu mới nhất:\n> <Nội dung phản hồi kỹ thuật>",
                        ct);
                    return;
                }

                var latestPending = await _db.SupportTickets
                    .Find(x => x.Status == "Pending")
                    .SortByDescending(x => x.CreatedAt)
                    .FirstOrDefaultAsync(ct);

                if (latestPending is null)
                {
                    await _zaloClient.SendMessageAsync(
                        config.BotToken,
                        incoming.ChatId,
                        "✅ Hiện không còn phiếu hỗ trợ nào đang chờ xử lý.",
                        ct);
                    return;
                }

                var (_, msg, _) = await ReplyToTicketAsync(latestPending.TicketCode, quickBody, learnToKb: false, ct);
                await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, msg, ct);
                return;
            }

            if (cleanQuestion.Equals("/traloi", StringComparison.OrdinalIgnoreCase) ||
                cleanQuestion.Equals("/tl", StringComparison.OrdinalIgnoreCase))
            {
                await _zaloClient.SendMessageAsync(
                    config.BotToken,
                    incoming.ChatId,
                    "Cú pháp trả lời nhanh:\n• > <Nội dung> (trả lời phiếu mới nhất)\n• 102 <Nội dung> (trả lời đích danh phiếu #T102)\n• /ds (xem danh sách phiếu đang chờ)",
                    ct);
                return;
            }

            var match = QuickTicketReplyRegex().Match(cleanQuestion);
            if (match.Success)
            {
                var ticketCode = "T" + match.Groups["num"].Value;
                var replyContent = match.Groups["reply"].Value.Trim();
                var (_, msg, _) = await ReplyToTicketAsync(ticketCode, replyContent, learnToKb: false, ct);
                await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, msg, ct);
                return;
            }
        }

        if (config.IsPersonalMode && !isImageEvent && !isFileOrUnsupportedEvent)
        {
            var handledReply = await TryHandlePersonalUtilityCommandAsync(config, incoming, cleanQuestion, isGroup, isAdminSender, ct);
            if (handledReply is not null)
            {
                var (utilOk, utilErr) = isGroup
                    ? await _zaloClient.SendGroupReplyAsync(config.BotToken, incoming.ChatId, incoming.SenderName, quotedPreview: null, handledReply, ct)
                    : await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, handledReply, ct);

                await _db.ChatLogs.InsertOneAsync(new ChatLogModel
                {
                    MessageId = incoming.MessageId,
                    ChatId = incoming.ChatId,
                    ChatType = incoming.ChatType,
                    SenderId = incoming.SenderId,
                    SenderName = incoming.SenderName,
                    Question = cleanQuestion,
                    Reply = utilOk ? handledReply : $"[LỖI GỬI ZALO: {utilErr}]\n{handledReply}",
                    MatchedSources = [],
                    SentImages = [],
                    UsedAi = false,
                    AiProvider = "PersonalUtility",
                    CreatedAt = DateTime.UtcNow
                }, cancellationToken: ct);
                return;
            }
        }

        if (isFileOrUnsupportedEvent)
        {
            const string unsupportedReply =
                "📎 Hiện Zalo Bot mới hỗ trợ đọc tin nhắn chữ và hình ảnh trực tiếp, chưa đọc được tệp đính kèm (PDF/Word/Excel/âm thanh...). Bạn chụp ảnh nội dung cần xem gửi lên hoặc dán văn bản để mình hỗ trợ ngay nhé!";

            var (unsupOk, unsupErr) = config.IsPersonalMode && isGroup
                ? await _zaloClient.SendGroupReplyAsync(config.BotToken, incoming.ChatId, incoming.SenderName, quotedPreview: null, unsupportedReply, ct)
                : await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, unsupportedReply, ct);

            await _db.ChatLogs.InsertOneAsync(new ChatLogModel
            {
                MessageId = incoming.MessageId,
                ChatId = incoming.ChatId,
                ChatType = incoming.ChatType,
                SenderId = incoming.SenderId,
                SenderName = incoming.SenderName,
                Question = string.IsNullOrWhiteSpace(incoming.FileName) ? "[Tệp/Nội dung chưa hỗ trợ]" : $"[Tệp chưa hỗ trợ] {incoming.FileName}",
                Reply = unsupOk ? unsupportedReply : $"[LỖI GỬI ZALO: {unsupErr}]\n{unsupportedReply}",
                MatchedSources = [],
                SentImages = [],
                UsedAi = false,
                AiProvider = "UnsupportedAttachment",
                CreatedAt = DateTime.UtcNow
            }, cancellationToken: ct);
            return;
        }

        byte[]? downloadedImage = null;
        string? downloadedMime = null;
        AiReplyResultDto aiResult;

        using (var typingCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var typingTask = RunTypingLoopAsync(config.BotToken, incoming.ChatId, typingCts.Token);
            try
            {
                if (isImageEvent)
                {
                    var dl = await _zaloClient.DownloadMediaAsync(incoming.PhotoUrl, ct: ct);
                    if (!dl.Ok || dl.Bytes is null)
                    {
                        _logger.LogWarning("Tải ảnh từ Zalo thất bại (ChatId={ChatId}): {Error}", incoming.ChatId, dl.Error);
                        const string dlErrReply = "⚠️ Mình chưa tải được hình ảnh vừa gửi (có thể ảnh quá lớn >10MB hoặc link hết hạn). Bạn gửi lại giúp mình nhé!";
                        await typingCts.CancelAsync();
                        try { await typingTask; } catch { /* ignore */ }

                        var (errSentOk, errSentMsg) = config.IsPersonalMode && isGroup
                            ? await _zaloClient.SendGroupReplyAsync(config.BotToken, incoming.ChatId, incoming.SenderName, quotedPreview: null, dlErrReply, ct)
                            : await _zaloClient.SendMessageAsync(config.BotToken, incoming.ChatId, dlErrReply, ct);

                        await _db.ChatLogs.InsertOneAsync(new ChatLogModel
                        {
                            MessageId = incoming.MessageId,
                            ChatId = incoming.ChatId,
                            ChatType = incoming.ChatType,
                            SenderId = incoming.SenderId,
                            SenderName = incoming.SenderName,
                            Question = string.IsNullOrWhiteSpace(cleanQuestion) ? "[Hình ảnh]" : $"[Hình ảnh] {cleanQuestion}",
                            Reply = errSentOk ? dlErrReply : $"[LỖI GỬI ZALO: {errSentMsg}]\n{dlErrReply}",
                            MatchedSources = [],
                            SentImages = [],
                            UsedAi = false,
                            AiProvider = "ImageDownloadError",
                            CreatedAt = DateTime.UtcNow
                        }, cancellationToken: ct);
                        return;
                    }

                    downloadedImage = dl.Bytes;
                    downloadedMime = dl.MimeType;
                }

                _logger.LogInformation(
                    "Nhận tin nhắn Zalo [{ChatType}] từ {Sender} ({Event}): {Question}",
                    incoming.ChatType,
                    incoming.SenderName,
                    isImageEvent ? "IMAGE" : "TEXT",
                    cleanQuestion);

                aiResult = await _aiReply.GenerateReplyAsync(
                    cleanQuestion,
                    incoming.ChatId,
                    incoming.SenderName,
                    isGroup,
                    ct,
                    isWebTest: false,
                    senderId: incoming.SenderId,
                    imageBytes: downloadedImage,
                    imageMimeType: downloadedMime);
            }
            finally
            {
                await typingCts.CancelAsync();
                try { await typingTask; } catch { /* ignore */ }
            }
        }

        bool sentOk;
        string? sendErr;
        if (config.IsPersonalMode && isGroup)
        {
            (sentOk, sendErr) = await _zaloClient.SendGroupReplyAsync(
                config.BotToken,
                incoming.ChatId,
                incoming.SenderName,
                quotedPreview: null,
                aiResult.Reply,
                ct);
        }
        else
        {
            (sentOk, sendErr) = await _zaloClient.SendMessageAsync(
                config.BotToken,
                incoming.ChatId,
                aiResult.Reply,
                ct);
        }

        if (!sentOk)
        {
            _logger.LogError("Gửi tin nhắn trả lời lên Zalo thất bại (ChatId={ChatId}): {Error}", incoming.ChatId, sendErr);
        }

        var sentImages = new List<string>();
        if (!config.IsPersonalMode && sentOk && config.EnableSendPhotos && aiResult.Images.Count > 0)
        {
            var skipPhotosForQuota = false;
            if (config.AutoQuotaSaver)
            {
                try
                {
                    var quota = await _db.GetOrInitMonthlyQuotaAsync(ct);
                    skipPhotosForQuota = quota.MessagesSent >= (int)(MonthlyQuotaModel.BasicMessageLimit * 0.60);
                    if (skipPhotosForQuota)
                    {
                        _logger.LogInformation(
                            "AutoQuotaSaver kích hoạt ({Sent}/{Limit} tin tháng): tạm tắt gửi ảnh Zalo để tiết kiệm hạn mức.",
                            quota.MessagesSent,
                            MonthlyQuotaModel.BasicMessageLimit);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Không kiểm tra được quota tháng cho AutoQuotaSaver.");
                }
            }

            if (!skipPhotosForQuota)
            {
                foreach (var img in aiResult.Images)
                {
                    var resolvedUrl = ResolvePublicImageUrl(img.Url, config.PublicBaseUrl);
                    if (string.IsNullOrWhiteSpace(resolvedUrl))
                        continue;

                    var (photoOk, photoErr) = await _zaloClient.SendPhotoAsync(
                        config.BotToken,
                        incoming.ChatId,
                        resolvedUrl,
                        string.IsNullOrWhiteSpace(img.Caption) ? null : $"🖼️ {img.Caption}",
                        ct);

                    if (photoOk)
                    {
                        sentImages.Add(resolvedUrl);
                    }
                    else
                    {
                        _logger.LogWarning("Gửi ảnh minh họa lên Zalo không thành công ({Url}): {Error}", resolvedUrl, photoErr);
                    }
                }
            }
        }

        var escalatedToAdmin = false;
        if (!config.IsPersonalMode &&
            aiResult.NeedsAdminEscalation &&
            config.EnableAdminEscalation &&
            !string.IsNullOrWhiteSpace(config.AdminZaloChatId))
        {
            var adminChatId = config.AdminZaloChatId.Trim();
            var isAdminSelfPrivateTest = !isGroup && string.Equals(incoming.ChatId, adminChatId, StringComparison.Ordinal);

            if (!isAdminSelfPrivateTest)
            {
                var vnTime = DateTime.UtcNow.AddHours(7);
                var groupName = isGroup ? await _db.GetGroupNameAsync(incoming.ChatId, ct) : string.Empty;
                var ticketCode = await _db.GenerateNextTicketCodeAsync(ct);
                var replyToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
                var ticketNum = ticketCode.TrimStart('T', 't');

                var ticket = new SupportTicketModel
                {
                    TicketCode = ticketCode,
                    TargetChatId = incoming.ChatId,
                    TargetChatType = incoming.ChatType,
                    GroupName = groupName,
                    SenderId = incoming.SenderId,
                    SenderName = incoming.SenderName,
                    Question = cleanQuestion,
                    EscalationReason = aiResult.EscalationReason ?? "Chưa có trong tài liệu HDSD",
                    Status = "Pending",
                    ReplyToken = replyToken,
                    CreatedAt = DateTime.UtcNow
                };
                await _db.SupportTickets.InsertOneAsync(ticket, cancellationToken: ct);

                var sourceLine = isGroup
                    ? (string.IsNullOrWhiteSpace(groupName)
                        ? $"🏢 Nhóm: Nhóm chưa đặt tên ({incoming.ChatId})"
                        : $"🏢 Nhóm: {groupName} ({incoming.ChatId})")
                    : $"💬 Kênh: Chat riêng 1-1 ({incoming.ChatId})";

                var renameHint = isGroup && string.IsNullOrWhiteSpace(groupName)
                    ? "\n💡 Mẹo: Trong nhóm đó anh nhắn \"@Bot HSCBCC /datnhom <Tên nhóm>\" để đặt tên nhớ lâu dài."
                    : string.Empty;

                var quickLinkLine = BuildQuickReplyUrl(config.PublicBaseUrl, ticketCode, replyToken) is string qrUrl
                    ? $"\n👉 Bấm trả lời 1 chạm (có tùy chọn dạy Bot):\n{qrUrl}"
                    : string.Empty;

                var notifyMsg =
                    $"""
                    🔔 PHIẾU HỖ TRỢ #{ticketCode} — HSCBCCVC
                    👤 Người hỏi: {incoming.SenderName} (ID: {incoming.SenderId})
                    {sourceLine}
                    🕒 Thời gian: {vnTime:HH:mm dd/MM/yyyy}
                    ❓ Câu hỏi: {cleanQuestion}
                    📌 Lý do: {ticket.EscalationReason}{quickLinkLine}
                    💬 Gõ nhanh: "> <Nội dung>" (phiếu mới nhất) | "{ticketNum} <Nội dung>" | "/ds"{renameHint}
                    """.Replace("\r\n", "\n");

                var (escOk, escErr) = await _zaloClient.SendMessageAsync(config.BotToken, adminChatId, notifyMsg, ct);
                if (escOk)
                {
                    escalatedToAdmin = true;
                    _logger.LogInformation("Đã tạo phiếu #{TicketCode} và chuyển tiếp sang Zalo kỹ thuật ({AdminChatId}).", ticketCode, adminChatId);
                }
                else
                {
                    _logger.LogWarning("Chuyển tiếp phiếu #{TicketCode} sang Zalo kỹ thuật thất bại ({AdminChatId}): {Error}", ticketCode, adminChatId, escErr);
                }
            }
        }

        var loggedQuestion = isImageEvent
            ? (string.IsNullOrWhiteSpace(cleanQuestion) ? "[Hình ảnh]" : $"[Hình ảnh] {cleanQuestion}")
            : cleanQuestion;

        var log = new ChatLogModel
        {
            MessageId = incoming.MessageId,
            ChatId = incoming.ChatId,
            ChatType = incoming.ChatType,
            SenderId = incoming.SenderId,
            SenderName = incoming.SenderName,
            Question = config.IsPersonalMode ? loggedQuestion : AiReplyService.MaskSensitivePii(loggedQuestion),
            Reply = sentOk ? aiResult.Reply : $"[LỖI GỬI ZALO: {sendErr}]\n{aiResult.Reply}",
            MatchedSources = aiResult.MatchedSources,
            SentImages = sentImages,
            UsedAi = aiResult.UsedAi,
            AiProvider = aiResult.AiProvider,
            EscalatedToAdmin = escalatedToAdmin,
            EscalationReason = aiResult.EscalationReason,
            CreatedAt = DateTime.UtcNow
        };

        await _db.ChatLogs.InsertOneAsync(log, cancellationToken: ct);
        await CheckAndNotifyQuotaThresholdAsync(config, ct);
    }

    private static bool IsChatAllowed(BotConfigModel config, string chatId, string senderId)
    {
        var allowed = config.GetAllowedChatIdSet();
        if (allowed.Count > 0)
        {
            return (!string.IsNullOrWhiteSpace(chatId) && allowed.Contains(chatId.Trim())) ||
                   (!string.IsNullOrWhiteSpace(senderId) && allowed.Contains(senderId.Trim()));
        }

        // When AllowedChatIds is empty, keep open for testing even if AdminZaloChatId is configured for owner recognition
        return true;
    }

    private async Task CheckAndNotifyQuotaThresholdAsync(BotConfigModel config, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.AdminZaloChatId) || !config.EnableAdminEscalation)
            return;

        try
        {
            var threshold = await _db.ClaimQuotaWarningThresholdAsync(ct);
            if (!threshold.HasValue)
                return;

            var q = await _db.GetOrInitMonthlyQuotaAsync(ct);
            var alert =
                $"""
                ⚠️ CẢNH BÁO HẠN MỨC GÓI ZALO BOT BASIC ({threshold.Value}%)
                📊 Tháng {q.MonthKey}: đã dùng {q.MessagesSent}/{MonthlyQuotaModel.BasicMessageLimit} tin gửi
                👤 Người dùng tương tác: {q.UniqueUserIds.Count}/{MonthlyQuotaModel.BasicUserLimit}
                🏢 Nhóm chat: {q.UniqueGroupIds.Count}/{MonthlyQuotaModel.BasicGroupLimit}
                💡 Gợi ý: Anh theo dõi thêm lưu lượng tin nhắn hoặc cân nhắc nâng cấp gói khi Zalo Bot Platform mở gói Pro.
                """.Replace("\r\n", "\n");

            await _zaloClient.SendMessageAsync(config.BotToken, config.AdminZaloChatId.Trim(), alert, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kiểm tra/gửi cảnh báo hạn mức tháng thất bại.");
        }
    }

    private async Task SendPendingTicketsListAsync(BotConfigModel config, string adminChatId, CancellationToken ct)
    {
        var pending = await _db.SupportTickets
            .Find(x => x.Status == "Pending")
            .SortByDescending(x => x.CreatedAt)
            .Limit(8)
            .ToListAsync(ct);

        if (pending.Count == 0)
        {
            await _zaloClient.SendMessageAsync(config.BotToken, adminChatId, "✅ Hiện không có phiếu hỗ trợ nào đang chờ xử lý.", ct);
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"📋 DANH SÁCH {pending.Count} PHIẾU ĐANG CHỜ XỬ LÝ:");
        foreach (var t in pending)
        {
            var src = t.TargetChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
                ? (string.IsNullOrWhiteSpace(t.GroupName) ? t.TargetChatId : t.GroupName)
                : "Chat riêng";
            var qShort = t.Question.Length > 75 ? t.Question[..72].TrimEnd() + "..." : t.Question;
            var num = t.TicketCode.TrimStart('T', 't');
            sb.AppendLine();
            sb.AppendLine($"🔸 #{t.TicketCode} · {t.SenderName} ({src})");
            sb.AppendLine($"   ❓ {qShort}");
            if (BuildQuickReplyUrl(config.PublicBaseUrl, t.TicketCode, t.ReplyToken) is string qrUrl)
                sb.AppendLine($"   👉 {qrUrl}");
            else
                sb.AppendLine($"   💬 Gõ: {num} <Nội dung trả lời>");
        }

        sb.AppendLine();
        sb.Append("💡 Trả lời nhanh phiếu mới nhất: > <Nội dung>");

        await _zaloClient.SendMessageAsync(config.BotToken, adminChatId, sb.ToString().Trim(), ct);
    }

    private static string? BuildQuickReplyUrl(string publicBaseUrl, string ticketCode, string replyToken)
    {
        if (string.IsNullOrWhiteSpace(publicBaseUrl) || string.IsNullOrWhiteSpace(replyToken))
            return null;

        var baseClean = publicBaseUrl.Trim().TrimEnd('/');
        if (!baseClean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !baseClean.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"{baseClean}/quick-reply/{ticketCode}?k={replyToken}";
    }

    public async Task<(bool Ok, string Message, SupportTicketModel? Ticket)> ReplyToTicketAsync(
        string ticketCode,
        string replyText,
        bool learnToKb = false,
        CancellationToken ct = default)
    {
        var code = (ticketCode ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(replyText))
            return (false, "Vui lòng nhập đầy đủ mã phiếu (ví dụ T101) và nội dung phản hồi.", null);

        var ticket = await _db.SupportTickets
            .Find(x => x.TicketCode == code)
            .FirstOrDefaultAsync(ct);

        if (ticket is null)
            return (false, $"Không tìm thấy phiếu hỗ trợ #{code}.", null);

        var config = await _db.GetOrSeedConfigAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BotToken))
            return (false, "Chưa cấu hình Zalo Bot Token.", null);

        var isGroup = ticket.TargetChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase);
        var resolvedGroupName = isGroup ? await _db.GetGroupNameAsync(ticket.TargetChatId, ct) : string.Empty;
        var qPreview = ticket.Question.Length > 140
            ? ticket.Question[..137].TrimEnd() + "..."
            : ticket.Question;

        var outbound =
            $"""
            > 👤 {ticket.SenderName} hỏi: "{qPreview}"
            📩 PHẢN HỒI TỪ CÁN BỘ KỸ THUẬT (Phiếu #{ticket.TicketCode})
            Kính chào anh/chị {ticket.SenderName},
            {replyText.Trim()}
            Trân trọng!
            """.Replace("\r\n", "\n");

        var (sentOk, sendErr) = await _zaloClient.SendMessageAsync(
            config.BotToken,
            ticket.TargetChatId,
            outbound,
            ct,
            parseMode: "markdown");

        if (!sentOk)
            return (false, $"Gửi phản hồi Phiếu #{ticket.TicketCode} tới Zalo thất bại: {sendErr}", null);

        ticket.Status = "Replied";
        ticket.AdminReply = replyText.Trim();
        ticket.RepliedAt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(resolvedGroupName))
            ticket.GroupName = resolvedGroupName;

        if (learnToKb)
        {
            try
            {
                await _kb.AppendLearnedQaAsync(ticket.Question, replyText.Trim(), ct);
                ticket.LearnedToKb = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lưu kiến thức bổ sung cho phiếu #{TicketCode} gặp lỗi.", ticket.TicketCode);
            }
        }

        await _db.SupportTickets.ReplaceOneAsync(x => x.Id == ticket.Id, ticket, cancellationToken: ct);

        var destLabel = isGroup
            ? (string.IsNullOrWhiteSpace(resolvedGroupName)
                ? $"nhóm {ticket.TargetChatId}"
                : $"nhóm \"{resolvedGroupName}\" ({ticket.TargetChatId})")
            : $"chat riêng với {ticket.SenderName}";

        var learnNote = ticket.LearnedToKb ? " (Đã dạy Bot học cho các lần sau!)" : string.Empty;
        return (true, $"✅ Đã gửi phản hồi Phiếu #{ticket.TicketCode} tới {destLabel} (người hỏi: {ticket.SenderName}) thành công!{learnNote}", ticket);
    }

    public static string? ResolvePublicImageUrl(string rawUrl, string publicBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        var u = rawUrl.Trim();
        if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !u.Contains("localhost", StringComparison.OrdinalIgnoreCase) &&
             !u.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)))
        {
            return u;
        }

        if (u.StartsWith('/') && !string.IsNullOrWhiteSpace(publicBaseUrl))
        {
            var baseClean = publicBaseUrl.Trim().TrimEnd('/');
            if (baseClean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                (baseClean.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !baseClean.Contains("localhost", StringComparison.OrdinalIgnoreCase) &&
                 !baseClean.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase)))
            {
                return $"{baseClean}{u}";
            }
        }

        return null;
    }

    public static string CleanIncomingText(string rawText, string cachedBotName, bool isGroup)
    {
        var text = (rawText ?? string.Empty)
            .Replace("\u200B", string.Empty)
            .Replace("\uFEFF", string.Empty)
            .Trim();

        if (!isGroup)
            return text;

        var mentionPrefix = !string.IsNullOrWhiteSpace(cachedBotName)
            ? "@" + cachedBotName.Trim()
            : null;

        // Loop cleanly so repeated "@Bot HSCBCC @Bot HSCBCC ..." tags are completely removed
        while (text.StartsWith('@'))
        {
            if (mentionPrefix is not null && text.StartsWith(mentionPrefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[mentionPrefix.Length..].TrimStart(' ', ',', ':', '-', '\u00A0');
                continue;
            }

            var replaced = LeadingMentionRegex().Replace(text, string.Empty).Trim();
            if (replaced.Length == text.Length)
                break;

            text = replaced;
        }

        if (mentionPrefix is not null && text.Contains(mentionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = Regex.Replace(text, Regex.Escape(mentionPrefix), string.Empty, RegexOptions.IgnoreCase);
            text = MultiSpaceRegex().Replace(text, " ").Trim(' ', ',', ':', '-', '\u00A0');
        }

        return text;
    }

    private async Task<string?> TryHandlePersonalUtilityCommandAsync(
        BotConfigModel config,
        ZaloIncomingMessageDto incoming,
        string cleanQuestion,
        bool isGroup,
        bool isAdminSender,
        CancellationToken ct)
    {
        var trimmed = (cleanQuestion ?? string.Empty).Trim();
        if (!trimmed.StartsWith('/'))
            return null;

        // 1. /nhac — Đặt nhắc việc
        if (TryMatchSlashCommand(trimmed, ["/nhac", "/remind"], out var nhacBody))
        {
            if (string.IsNullOrWhiteSpace(nhacBody))
            {
                return
                    """
                    ⏰ Cú pháp đặt nhắc việc trên Zalo:
                    • /nhac 15p Kiểm tra lại server
                    • /nhac 1h30p Gửi báo cáo tổng hợp
                    • /nhac 17:00 Nộp báo cáo tuần
                    • /nhac 08:30 mai Họp giao ban
                    • /nhac 08:00 15/12 Họp Chi bộ

                    💡 Xem lịch đang chờ: /dsnhac | Hủy lịch: /xoanhac <mã>
                    """.Replace("\r\n", "\n");
            }

            if (!TryParseReminderInput(nhacBody, out var remindAtUtc, out var content, out var parseErr))
            {
                return $"⚠️ {parseErr}\n\n💡 Ví dụ đúng:\n• /nhac 20p Check lại API\n• /nhac 17:00 Nộp báo cáo\n• /nhac 08:00 15/12 Họp đơn vị";
            }

            var code = await _db.GenerateNextReminderCodeAsync(ct);
            var vnTime = remindAtUtc.AddHours(7);
            var reminder = new ReminderModel
            {
                ReminderCode = code,
                ChatId = incoming.ChatId,
                ChatType = incoming.ChatType,
                SenderId = incoming.SenderId,
                SenderName = incoming.SenderName,
                Content = content,
                RemindAtUtc = remindAtUtc,
                Status = "Pending",
                CreatedAt = DateTime.UtcNow
            };
            await _db.Reminders.InsertOneAsync(reminder, cancellationToken: ct);

            return
                $"""
                ✅ Đã đặt lịch nhắc việc #{code}
                📌 Nội dung: {content}
                🕒 Thời gian: {vnTime:HH:mm dd/MM/yyyy} (giờ VN)

                💡 Gõ /dsnhac để xem danh sách | /xoanhac {code} để hủy.
                """.Replace("\r\n", "\n");
        }

        // 2. /dsnhac — Danh sách nhắc việc
        if (TryMatchSlashCommand(trimmed, ["/dsnhac", "/reminders"], out _))
        {
            var filter = Builders<ReminderModel>.Filter.Eq(x => x.Status, "Pending") &
                         (Builders<ReminderModel>.Filter.Eq(x => x.ChatId, incoming.ChatId) |
                          Builders<ReminderModel>.Filter.Eq(x => x.SenderId, incoming.SenderId));

            var list = await _db.Reminders
                .Find(filter)
                .SortBy(x => x.RemindAtUtc)
                .Limit(25)
                .ToListAsync(ct);

            if (list.Count == 0)
            {
                return "⏰ Hiện chưa có lịch nhắc việc nào đang chờ.\n💡 Gõ: /nhac 15p <nội dung> để tạo lịch mới.";
            }

            var sb = new StringBuilder($"⏰ LỊCH NHẮC VIỆC ĐANG CHỜ ({list.Count}):\n");
            foreach (var r in list)
            {
                var vn = r.RemindAtUtc.AddHours(7);
                var dow = vn.DayOfWeek switch
                {
                    DayOfWeek.Monday => "T2",
                    DayOfWeek.Tuesday => "T3",
                    DayOfWeek.Wednesday => "T4",
                    DayOfWeek.Thursday => "T5",
                    DayOfWeek.Friday => "T6",
                    DayOfWeek.Saturday => "T7",
                    _ => "CN"
                };
                var repeatTag = string.Equals(r.RepeatRule, "Weekly", StringComparison.OrdinalIgnoreCase)
                    ? " [🔁 Hằng tuần]"
                    : string.Empty;
                sb.AppendLine($"• #{r.ReminderCode} · {dow} {vn:HH:mm dd/MM}{repeatTag} — {r.Content}");
            }
            sb.Append("\n💡 Hủy lịch: /xoanhac <mã> (VD: /xoanhac R101)");
            return sb.ToString();
        }

        // 3. /xoanhac <code_or_num>
        if (TryMatchSlashCommand(trimmed, ["/xoanhac", "/huy"], out var delRemBody))
        {
            var codeNorm = NormalizeShortCode(delRemBody, 'R');
            if (string.IsNullOrWhiteSpace(codeNorm))
            {
                return "💡 Cú pháp hủy nhắc việc: /xoanhac <mã lịch>\nVí dụ: /xoanhac R101 (xem mã bằng /dsnhac)";
            }

            var isOwner = !string.IsNullOrWhiteSpace(config.AdminZaloChatId) &&
                          string.Equals(incoming.SenderId, config.AdminZaloChatId.Trim(), StringComparison.Ordinal);

            var filter = isOwner
                ? Builders<ReminderModel>.Filter.Eq(x => x.ReminderCode, codeNorm)
                : Builders<ReminderModel>.Filter.Eq(x => x.ReminderCode, codeNorm) &
                  (Builders<ReminderModel>.Filter.Eq(x => x.SenderId, incoming.SenderId) |
                   Builders<ReminderModel>.Filter.Eq(x => x.ChatId, incoming.ChatId));

            var res = await _db.Reminders.DeleteOneAsync(filter, ct);
            return res.DeletedCount > 0
                ? $"🗑️ Đã xóa lịch nhắc việc #{codeNorm}."
                : $"⚠️ Không tìm thấy lịch nhắc việc #{codeNorm} thuộc về bạn.";
        }

        // 4. /luu — Lưu ghi chú nhanh
        if (TryMatchSlashCommand(trimmed, ["/luu", "/note"], out var noteBody))
        {
            if (string.IsNullOrWhiteSpace(noteBody))
            {
                return "💡 Cú pháp lưu ghi chú nhanh:\n/luu <nội dung cần nhớ>\n\nVí dụ:\n• /luu Docker: docker system prune -af\n• /luu Mật khẩu wifi phòng họp: 12345678\n\n💡 Tra lại: /tim <từ khóa> | Danh sách: /dsnote";
            }

            var colonIdx = noteBody.IndexOf(':');
            var title = colonIdx > 1 && colonIdx <= 60
                ? noteBody[..colonIdx].Trim()
                : (noteBody.Length > 60 ? noteBody[..57].TrimEnd() + "..." : noteBody);

            var code = await _db.GenerateNextNoteCodeAsync(ct);
            var note = new PersonalNoteModel
            {
                NoteCode = code,
                ChatId = incoming.ChatId,
                SenderId = incoming.SenderId,
                SenderName = incoming.SenderName,
                Title = title,
                Content = noteBody.Trim(),
                NormalizedSearch = DocumentParserService.NormalizeForSearch($"{title} {noteBody}"),
                CreatedAt = DateTime.UtcNow
            };
            await _db.Notes.InsertOneAsync(note, cancellationToken: ct);

            return $"📝 Đã lưu ghi chú #{code}: \"{title}\"\n💡 Gõ /tim <từ khóa> để tra lại hoặc hỏi bot tự nhiên, bot sẽ tự nhớ nội dung này!";
        }

        // 5. /tim [từ khóa] hoặc /dsnote
        if (TryMatchSlashCommand(trimmed, ["/tim", "/dsnote", "/notes"], out var searchBody))
        {
            var isListAll = string.IsNullOrWhiteSpace(searchBody);
            var notes = await _db.SearchNotesAsync(incoming.SenderId, incoming.ChatId, searchBody, limit: 8, ct);
            if (notes.Count == 0)
            {
                return isListAll
                    ? "📝 Bạn chưa lưu ghi chú nào.\n💡 Gõ: /luu <nội dung cần nhớ> để lưu nhanh."
                    : $"🔍 Không tìm thấy ghi chú nào khớp với \"{searchBody}\".\n💡 Gõ /dsnote để xem tất cả hoặc /luu <nội dung> để thêm mới.";
            }

            var sb = new StringBuilder(isListAll
                ? $"📝 GHI CHÚ GẦN NHẤT ({notes.Count}):\n"
                : $"🔍 KẾT QUẢ GHI CHÚ CHO \"{searchBody}\" ({notes.Count}):\n");
            foreach (var n in notes)
            {
                var preview = n.Content.Length > 110 ? n.Content[..107].TrimEnd() + "..." : n.Content;
                sb.AppendLine($"• #{n.NoteCode}: {preview}");
            }
            sb.Append("\n💡 Thêm: /luu <nội dung> | Xóa: /xoanote <mã>");
            return sb.ToString();
        }

        // 6. /xoanote <code_or_num>
        if (TryMatchSlashCommand(trimmed, ["/xoanote"], out var delNoteBody))
        {
            var codeNorm = NormalizeShortCode(delNoteBody, 'N');
            if (string.IsNullOrWhiteSpace(codeNorm))
            {
                return "💡 Cú pháp xóa ghi chú: /xoanote <mã ghi chú>\nVí dụ: /xoanote N101 (xem mã bằng /dsnote)";
            }

            var isOwner = !string.IsNullOrWhiteSpace(config.AdminZaloChatId) &&
                          string.Equals(incoming.SenderId, config.AdminZaloChatId.Trim(), StringComparison.Ordinal);

            var filter = isOwner
                ? Builders<PersonalNoteModel>.Filter.Eq(x => x.NoteCode, codeNorm)
                : Builders<PersonalNoteModel>.Filter.Eq(x => x.NoteCode, codeNorm) &
                  (Builders<PersonalNoteModel>.Filter.Eq(x => x.SenderId, incoming.SenderId) |
                   Builders<PersonalNoteModel>.Filter.Eq(x => x.ChatId, incoming.ChatId));

            var res = await _db.Notes.DeleteOneAsync(filter, ct);
            return res.DeletedCount > 0
                ? $"🗑️ Đã xóa ghi chú #{codeNorm}."
                : $"⚠️ Không tìm thấy ghi chú #{codeNorm} thuộc về bạn.";
        }

        // 7. /thatim — Tương tác API Thatim.vn (CHỈ dành cho chủ bot ở chat 1-1)
        if (TryMatchSlashCommand(trimmed, ["/thatim"], out var thatimBody))
        {
            if (isGroup || !isAdminSender)
            {
                return "🔒 Lệnh /thatim chỉ dành cho chủ bot ở chat riêng 1-1 để bảo vệ số dư tài khoản.";
            }

            return await _thatimApi.HandleCommandAsync(config, incoming.ChatId, thatimBody, ct);
        }

        return await TryHandleDevWorkflowCommandAsync(config, incoming, trimmed, isGroup, isAdminSender, ct);
    }

    private async Task<string?> TryHandleDevWorkflowCommandAsync(
        BotConfigModel config,
        ZaloIncomingMessageDto incoming,
        string trimmed,
        bool isGroup,
        bool isAdminSender,
        CancellationToken ct)
    {
        // Public proposal command: /gopy <idea> (everyone allowed, anti-spam max 3/24h)
        if (TryMatchSlashCommand(trimmed, ["/gopy", "/dexuat"], out var gopyBody))
        {
            if (string.IsNullOrWhiteSpace(gopyBody))
            {
                return "💡 Góp ý tính năng hoặc đề xuất cải tiến cho Bot:\n/gopy <mô tả tính năng bạn muốn thêm>\n\nVí dụ:\n• /gopy Thêm lệnh /tygia để xem tỷ giá ngoại tệ hôm nay";
            }

            if (!isAdminSender)
            {
                var recentCount = await _db.CountRecentProposalsBySenderAsync(incoming.SenderId, TimeSpan.FromHours(24), ct);
                if (recentCount >= 3)
                {
                    return "⏳ Hôm nay bạn đã gửi tối đa 3 góp ý trong 24 giờ qua. Cảm ơn bạn rất nhiều, ngày mai bạn có thể gửi tiếp nhé!";
                }
            }

            var repoSlug = GitHubDevAgentService.NormalizeRepoSlug(config.GitHubRepo);
            if (string.IsNullOrWhiteSpace(repoSlug))
                repoSlug = "dangcntt/zalo-bot-personal";

            var code = await _db.GenerateNextDevJobCodeAsync(ct);
            var job = new DevJobModel
            {
                JobCode = code,
                Status = DevJobModel.StatusProposed,
                Source = DevJobModel.SourceProposal,
                ProposerId = incoming.SenderId ?? string.Empty,
                ProposerName = string.IsNullOrWhiteSpace(incoming.SenderName) ? "Người dùng Zalo" : incoming.SenderName.Trim(),
                ProposerChatId = incoming.ChatId ?? string.Empty,
                ProposerIsGroup = isGroup,
                Prompt = gopyBody,
                RepoSlug = repoSlug,
                BranchName = $"bot/{code.ToLowerInvariant()}",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };
            await _db.DevJobs.InsertOneAsync(job, cancellationToken: ct);

            // Notify owner privately via 1-1 Zalo if configured
            if (!isAdminSender && !string.IsNullOrWhiteSpace(config.AdminZaloChatId))
            {
                var whereLabel = isGroup ? $"trong nhóm ({incoming.ChatId})" : "qua chat riêng";
                var notifyMsg =
                    $"""
                    💡 ĐỀ XUẤT TÍNH NĂNG MỚI #{code}
                    👤 Người góp ý: {job.ProposerName} ({whereLabel})
                    📝 Nội dung: {gopyBody}

                    ⚙️ Lệnh cho chủ nhân (nhắn tại đây 1-1):
                    • /chay {code} — Cho máy ảo AI tự code ra nhánh {job.BranchName}
                    • /tuchoi {code} [lý do] — Từ chối đề xuất
                    """.Replace("\r\n", "\n");
                _ = _zaloClient.SendMessageAsync(config.BotToken, config.AdminZaloChatId.Trim(), notifyMsg, CancellationToken.None);
            }

            return
                $"""
                ✅ Đã ghi nhận đề xuất #{code} của bạn!
                📝 Nội dung: {gopyBody}

                🔒 Đề xuất đã được đưa vào kho chờ chủ sở hữu Bot xem xét. Khi nào được duyệt chạy & hoàn thiện, hệ thống sẽ cập nhật trên Bot nhé!
                """.Replace("\r\n", "\n");
        }

        // Strict Owner-only commands: /dev, /chay, /sua, /duyet, /huy, /tuchoi, /dsdev
        string devBody = string.Empty, runBody = string.Empty, reviseBody = string.Empty,
               approveBody = string.Empty, cancelBody = string.Empty, rejectBody = string.Empty;
        var isDevCmd = TryMatchSlashCommand(trimmed, ["/dev"], out devBody);
        var isRunCmd = !isDevCmd && TryMatchSlashCommand(trimmed, ["/chay", "/run"], out runBody);
        var isReviseCmd = !isDevCmd && !isRunCmd && TryMatchSlashCommand(trimmed, ["/sua", "/fix"], out reviseBody);
        var isApproveCmd = !isDevCmd && !isRunCmd && !isReviseCmd && TryMatchSlashCommand(trimmed, ["/duyet", "/merge"], out approveBody);
        var isCancelCmd = !isDevCmd && !isRunCmd && !isReviseCmd && !isApproveCmd && TryMatchSlashCommand(trimmed, ["/huy", "/cancel"], out cancelBody);
        var isRejectCmd = !isDevCmd && !isRunCmd && !isReviseCmd && !isApproveCmd && !isCancelCmd && TryMatchSlashCommand(trimmed, ["/tuchoi", "/reject"], out rejectBody);
        var isListCmd = !isDevCmd && !isRunCmd && !isReviseCmd && !isApproveCmd && !isCancelCmd && !isRejectCmd &&
                        TryMatchSlashCommand(trimmed, ["/dsdev", "/jobs"], out _);

        if (!isDevCmd && !isRunCmd && !isReviseCmd && !isApproveCmd && !isCancelCmd && !isRejectCmd && !isListCmd)
            return null;

        if (!isAdminSender)
        {
            return "🔒 Lệnh điều khiển code & deploy chỉ dành riêng cho chủ sở hữu Bot.\nBạn có thể đóng góp ý tưởng tính năng bằng lệnh:\n/gopy <nội dung đề xuất>";
        }

        if (isGroup)
        {
            return "🔒 Vì lý do bảo mật, các lệnh /dev, /chay, /sua, /duyet, /huy, /dsdev chỉ nhận khi anh nhắn riêng 1-1 với Bot thôi nhé!";
        }

        if (isListCmd)
        {
            var jobs = await _db.DevJobs
                .Find(_ => true)
                .SortByDescending(x => x.UpdatedAtUtc)
                .Limit(8)
                .ToListAsync(ct);

            if (jobs.Count == 0)
                return "📋 Hiện chưa có đề xuất hay AI Dev Job nào. Dùng /dev <yêu cầu> hoặc mở kho /gopy để tạo mới nhé anh!";

            var sb = new StringBuilder();
            sb.AppendLine("🛠️ DANH SÁCH AI DEV JOBS GẦN NHẤT:");
            foreach (var j in jobs)
            {
                if (j.Status == DevJobModel.StatusRunning && j.PullRequestNumber is null)
                {
                    var (found, prNum, prUrl) = await _githubDev.SyncOpenPullRequestAsync(config, j, ct);
                    if (found && prNum.HasValue)
                    {
                        j.Status = DevJobModel.StatusReadyForReview;
                        j.PullRequestNumber = prNum;
                        j.PullRequestUrl = prUrl ?? string.Empty;
                        j.UpdatedAtUtc = DateTime.UtcNow;
                        await _db.DevJobs.ReplaceOneAsync(x => x.Id == j.Id, j, cancellationToken: ct);
                    }
                }

                var icon = j.Status switch
                {
                    DevJobModel.StatusProposed => "💡 Chờ duyệt chạy",
                    DevJobModel.StatusRunning => "⏳ Máy ảo đang code",
                    DevJobModel.StatusReadyForReview => "🧪 Sẵn sàng review",
                    DevJobModel.StatusMerged => "✅ Đã merge & deploy",
                    DevJobModel.StatusFailed => "❌ Lỗi build/AI",
                    DevJobModel.StatusCancelled => "🗑️ Đã hủy nhánh",
                    DevJobModel.StatusRejected => "⛔ Từ chối",
                    _ => j.Status
                };
                var shortPrompt = j.Prompt.Length > 55 ? j.Prompt[..52].TrimEnd() + "..." : j.Prompt;
                sb.AppendLine($"• #{j.JobCode} [{icon}] ({j.ProposerName}): {shortPrompt}");
                if (!string.IsNullOrWhiteSpace(j.PullRequestUrl))
                    sb.AppendLine($"  🔗 {j.PullRequestUrl}");
            }
            sb.Append("\n👉 Dùng: /chay <mã> | /sua <mã> <ý> | /duyet <mã> | /huy <mã>");
            return sb.ToString();
        }

        if (isDevCmd)
        {
            if (string.IsNullOrWhiteSpace(devBody))
                return "💡 Cú pháp ra lệnh trực tiếp cho máy ảo Cloud:\n/dev <mô tả chức năng cần code>\n\nVí dụ:\n• /dev Thêm lệnh /tygia tra cứu tỷ giá Vietcombank";

            var repoSlug = GitHubDevAgentService.NormalizeRepoSlug(config.GitHubRepo);
            if (string.IsNullOrWhiteSpace(repoSlug))
                repoSlug = "dangcntt/zalo-bot-personal";

            var code = await _db.GenerateNextDevJobCodeAsync(ct);
            var job = new DevJobModel
            {
                JobCode = code,
                Status = DevJobModel.StatusRunning,
                Source = DevJobModel.SourceOwnerDirect,
                ProposerId = incoming.SenderId ?? string.Empty,
                ProposerName = string.IsNullOrWhiteSpace(incoming.SenderName) ? "Minh Đăng" : incoming.SenderName.Trim(),
                ProposerChatId = incoming.ChatId ?? string.Empty,
                ProposerIsGroup = false,
                Prompt = devBody,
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
                await _db.DevJobs.InsertOneAsync(job, cancellationToken: ct);
                return $"⚠️ Đã lưu Job #{code} nhưng chưa bật được GitHub Actions:\n{msg}";
            }

            await _db.DevJobs.InsertOneAsync(job, cancellationToken: ct);
            return
                $"""
                🚀 Đã giao Job #{code} cho máy ảo GitHub Actions (chạy 24/7)!
                🌿 Nhánh tách riêng: {job.BranchName}
                📝 Yêu cầu: {devBody}
                🔗 Theo dõi trực tiếp: https://github.com/{repoSlug}/actions

                ⏳ Máy ảo sẽ tự sửa code, build kiểm lỗi và gửi link Review (PR) về đây cho anh sau ~1–2 phút.
                """.Replace("\r\n", "\n");
        }

        if (isRunCmd)
        {
            var codeNorm = NormalizeShortCode(runBody, 'D');
            if (string.IsNullOrWhiteSpace(codeNorm))
                return "💡 Cú pháp: /chay <mã job> (VD: /chay D101)";

            var job = await _db.FindDevJobByCodeAsync(codeNorm, ct);
            if (job is null)
                return $"⚠️ Không tìm thấy Job #{codeNorm}. Gõ /dsdev để xem danh sách.";

            if (job.Status == DevJobModel.StatusMerged)
                return $"ℹ️ Job #{job.JobCode} đã được merge trước đó rồi anh.";

            var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, job, "code", ct);
            if (!ok)
            {
                job.LastError = msg;
                job.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
                return $"⚠️ Chưa kích hoạt được máy ảo cho #{job.JobCode}: {msg}";
            }

            job.Status = DevJobModel.StatusRunning;
            job.PullRequestNumber = null;
            job.PullRequestUrl = string.Empty;
            job.LastError = string.Empty;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);

            return $"🚀 Đã duyệt cho máy ảo chạy Job #{job.JobCode} trên nhánh {job.BranchName}!\n🔗 https://github.com/{job.RepoSlug}/actions";
        }

        if (isReviseCmd)
        {
            var parts = (reviseBody ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
                return "💡 Cú pháp yêu cầu sửa thêm trên nhánh nháp:\n/sua <mã job> <yêu cầu chỉnh sửa>\nVD: /sua D101 Đổi màu nút sang xanh lá";

            var codeNorm = NormalizeShortCode(parts[0], 'D');
            var job = await _db.FindDevJobByCodeAsync(codeNorm, ct);
            if (job is null)
                return $"⚠️ Không tìm thấy Job #{codeNorm}.";

            job.RevisionNotes.Add(parts[1]);
            var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, job, "revise", ct);
            if (!ok)
            {
                job.LastError = msg;
                job.UpdatedAtUtc = DateTime.UtcNow;
                await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
                return $"⚠️ Chưa gửi được yêu cầu sửa cho #{job.JobCode}: {msg}";
            }

            job.Status = DevJobModel.StatusRunning;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);

            return $"🛠️ Đã yêu cầu máy ảo sửa tiếp trên nhánh {job.BranchName} của Job #{job.JobCode}!";
        }

        if (isApproveCmd)
        {
            var codeNorm = NormalizeShortCode(approveBody, 'D');
            if (string.IsNullOrWhiteSpace(codeNorm))
                return "💡 Cú pháp duyệt & deploy lên main:\n/duyet <mã job> (VD: /duyet D101)";

            var job = await _db.FindDevJobByCodeAsync(codeNorm, ct);
            if (job is null)
                return $"⚠️ Không tìm thấy Job #{codeNorm}.";

            var (ok, msg, prNum, prUrl) = await _githubDev.MergePullRequestAsync(config, job, ct);
            if (!ok)
            {
                var isConflict = msg.Contains("conflict", StringComparison.OrdinalIgnoreCase) ||
                                 msg.Contains("405", StringComparison.OrdinalIgnoreCase) ||
                                 msg.Contains("not mergeable", StringComparison.OrdinalIgnoreCase);
                if (isConflict)
                {
                    await _githubDev.CancelPullRequestAndBranchAsync(config, job, ct);
                    job.PullRequestNumber = null;
                    job.PullRequestUrl = string.Empty;
                    var (reOk, reMsg) = await _githubDev.DispatchWorkflowAsync(config, job, "code", ct);
                    if (reOk)
                    {
                        job.Status = DevJobModel.StatusRunning;
                        job.LastError = "Đang tự đồng bộ & code lại trên main mới để xử lý merge conflict.";
                        job.UpdatedAtUtc = DateTime.UtcNow;
                        await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
                        return
                            $"""
                            ⚠️ PR cũ bị xung đột (merge conflicts) với bản main mới nhất!
                            🔄 Bot đã tự đóng PR cũ và cho máy ảo code lại #{job.JobCode} trên nền main mới nhất (nhánh {job.BranchName}).
                            ⏳ Khoảng ~1 phút nữa PR mới sạch conflict sẽ gửi về đây để anh nhắn /duyet {job.JobCode} nhé!
                            """.Replace("\r\n", "\n");
                    }
                    return $"⚠️ {msg}\nThử tự chạy lại cũng gặp lỗi: {reMsg}";
                }
                return $"⚠️ {msg}";
            }

            job.Status = DevJobModel.StatusMerged;
            if (prNum.HasValue) job.PullRequestNumber = prNum;
            if (!string.IsNullOrWhiteSpace(prUrl)) job.PullRequestUrl = prUrl;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);

            // Thank proposer privately if it came from a 1-1 proposal by another user
            if (job.Source == DevJobModel.SourceProposal &&
                !job.ProposerIsGroup &&
                !string.IsNullOrWhiteSpace(job.ProposerChatId) &&
                !string.Equals(job.ProposerChatId, config.AdminZaloChatId?.Trim(), StringComparison.Ordinal))
            {
                _ = _zaloClient.SendMessageAsync(
                    config.BotToken,
                    job.ProposerChatId,
                    $"🎉 Tin vui! Đề xuất #{job.JobCode} của bạn đã được chủ sở hữu duyệt, hoàn thiện code và đang deploy lên Bot. Cảm ơn bạn đã đóng góp!",
                    CancellationToken.None);
            }

            return _deployNotify.BuildSuccessMessage(job, config);
        }

        if (isCancelCmd)
        {
            var codeNorm = NormalizeShortCode(cancelBody, 'D');
            if (string.IsNullOrWhiteSpace(codeNorm))
                return "💡 Cú pháp hủy nhánh nháp:\n/huy <mã job> (VD: /huy D101)";

            var job = await _db.FindDevJobByCodeAsync(codeNorm, ct);
            if (job is null)
                return $"⚠️ Không tìm thấy Job #{codeNorm}.";

            var (_, msg) = await _githubDev.CancelPullRequestAndBranchAsync(config, job, ct);
            job.Status = DevJobModel.StatusCancelled;
            job.PullRequestNumber = null;
            job.PullRequestUrl = string.Empty;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
            return $"🗑️ Đã hủy Job #{job.JobCode}. {msg}";
        }

        if (isRejectCmd)
        {
            var parts = (rejectBody ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
                return "💡 Cú pháp từ chối đề xuất:\n/tuchoi <mã job> [lý do]";

            var codeNorm = NormalizeShortCode(parts[0], 'D');
            var job = await _db.FindDevJobByCodeAsync(codeNorm, ct);
            if (job is null)
                return $"⚠️ Không tìm thấy Job #{codeNorm}.";

            job.Status = DevJobModel.StatusRejected;
            if (parts.Length > 1)
                job.LastError = $"Từ chối: {parts[1]}";
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
            return $"⛔ Đã từ chối đề xuất #{job.JobCode}.";
        }

        return null;
    }

    private static bool TryMatchSlashCommand(string input, string[] commands, out string body)
    {
        foreach (var cmd in commands)
        {
            if (input.Equals(cmd, StringComparison.OrdinalIgnoreCase))
            {
                body = string.Empty;
                return true;
            }
            if (input.StartsWith(cmd + " ", StringComparison.OrdinalIgnoreCase))
            {
                body = input[cmd.Length..].Trim();
                return true;
            }
        }

        body = string.Empty;
        return false;
    }

    private static string NormalizeShortCode(string raw, char prefix)
    {
        var clean = (raw ?? string.Empty).Trim().TrimStart('#').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(clean))
            return string.Empty;

        var firstToken = clean.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (firstToken.Length > 0 && char.IsDigit(firstToken[0]))
            return prefix + firstToken;

        return firstToken;
    }

    private static bool TryParseReminderInput(string input, out DateTime remindAtUtc, out string content, out string error)
    {
        remindAtUtc = default;
        content = string.Empty;
        error = "Không hiểu mốc thời gian.";

        var text = (input ?? string.Empty).Trim();
        var vnNow = DateTime.UtcNow.AddHours(7);

        // Pattern 1: Relative combined "1h30p", "2g15p", "15p", "2g", "45s"
        var relHmMatch = RelHourMinRegex().Match(text);
        if (relHmMatch.Success && int.TryParse(relHmMatch.Groups["h"].Value, out var hVal) && int.TryParse(relHmMatch.Groups["m"].Value, out var mVal))
        {
            var rest = relHmMatch.Groups["rest"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rest))
            {
                error = "Bạn chưa nhập nội dung nhắc việc sau thời gian.";
                return false;
            }
            if (hVal == 0 && mVal == 0)
            {
                error = "Thời gian hẹn phải lớn hơn 0.";
                return false;
            }
            remindAtUtc = DateTime.UtcNow.AddHours(hVal).AddMinutes(mVal);
            content = rest;
            return true;
        }

        var relSingleMatch = RelSingleUnitRegex().Match(text);
        if (relSingleMatch.Success && int.TryParse(relSingleMatch.Groups["val"].Value, out var unitVal) && unitVal > 0)
        {
            var rest = relSingleMatch.Groups["rest"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rest))
            {
                error = "Bạn chưa nhập nội dung nhắc việc sau thời gian.";
                return false;
            }

            var unit = relSingleMatch.Groups["unit"].Value.ToLowerInvariant();
            var span = unit.StartsWith('s') || unit.StartsWith("giay") || unit.StartsWith("giây")
                ? TimeSpan.FromSeconds(unitVal)
                : (unit.StartsWith('h') || unit.StartsWith("gio") || unit.StartsWith("giờ") || unit == "g"
                    ? TimeSpan.FromHours(unitVal)
                    : (unit.StartsWith('d') || unit.StartsWith("ngay") || unit.StartsWith("ngày")
                        ? TimeSpan.FromDays(unitVal)
                        : TimeSpan.FromMinutes(unitVal)));

            remindAtUtc = DateTime.UtcNow.Add(span);
            content = rest;
            return true;
        }

        // Pattern 2: Time + optional "mai" or dd/MM[/yyyy] (or dd/MM[/yyyy] + Time)
        var absMatch = AbsTimeDateRegex().Match(text);
        if (absMatch.Success)
        {
            if (!int.TryParse(absMatch.Groups["hh"].Value, out var hh) || hh is < 0 or > 23)
            {
                error = "Giờ phải từ 0 đến 23.";
                return false;
            }

            var mmStr = absMatch.Groups["mm"].Value;
            var mm = string.IsNullOrEmpty(mmStr) ? 0 : (int.TryParse(mmStr, out var parsedMm) ? parsedMm : -1);
            if (mm is < 0 or > 59)
            {
                error = "Phút phải từ 00 đến 59.";
                return false;
            }

            var rest = absMatch.Groups["rest"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rest))
            {
                error = "Bạn chưa nhập nội dung nhắc việc.";
                return false;
            }

            DateTime targetVn;
            var dateStr = absMatch.Groups["date"].Value;
            var tomorrowWord = absMatch.Groups["mai"].Value;

            if (!string.IsNullOrEmpty(dateStr))
            {
                var dateParts = dateStr.Split(['/', '-'], StringSplitOptions.RemoveEmptyEntries);
                if (dateParts.Length < 2 ||
                    !int.TryParse(dateParts[0], out var day) ||
                    !int.TryParse(dateParts[1], out var month))
                {
                    error = "Định dạng ngày không hợp lệ (dùng dd/MM hoặc dd/MM/yyyy).";
                    return false;
                }

                var year = dateParts.Length >= 3 && int.TryParse(dateParts[2], out var yVal)
                    ? (yVal < 100 ? 2000 + yVal : yVal)
                    : vnNow.Year;

                try
                {
                    targetVn = new DateTime(year, month, day, hh, mm, 0);
                    if (dateParts.Length < 3 && targetVn <= vnNow)
                        targetVn = targetVn.AddYears(1);
                }
                catch
                {
                    error = $"Ngày {dateStr} không hợp lệ.";
                    return false;
                }
            }
            else if (!string.IsNullOrEmpty(tomorrowWord))
            {
                targetVn = vnNow.Date.AddDays(1).AddHours(hh).AddMinutes(mm);
            }
            else
            {
                targetVn = vnNow.Date.AddHours(hh).AddMinutes(mm);
                if (targetVn <= vnNow)
                    targetVn = targetVn.AddDays(1);
            }

            remindAtUtc = DateTime.SpecifyKind(targetVn.AddHours(-7), DateTimeKind.Utc);
            if (remindAtUtc <= DateTime.UtcNow)
            {
                error = "Mốc thời gian hẹn đã ở trong quá khứ.";
                return false;
            }

            content = rest;
            return true;
        }

        error = "Chưa nhận diện được thời gian. Dùng: <số>p (15p), <số>g (2g), HH:mm (17:00), hoặc HH:mm dd/MM (08:30 15/12).";
        return false;
    }

    private static string GetSlashCommandsHelpMessage(bool isAdmin, bool isPersonalMode)
    {
        var sb = new StringBuilder();
        sb.AppendLine("📌 DANH SÁCH CÁC LỆNH / (SLASH COMMANDS) CỦA BOT:\n");

        sb.AppendLine("🔍 1. TRUY VẤN & TIỆN ÍCH:");
        sb.AppendLine("• /myid : Xem Zalo Chat ID cá nhân/nhóm của bạn");
        sb.AppendLine("• /tygia : Tra cứu tỷ giá ngoại tệ Vietcombank mới nhất");
        sb.AppendLine("• /giavang : Xem giá vàng SJC/9999/Thế giới & báo sáng 08:00");
        sb.AppendLine("• /taivideo <link> : Tải video TikTok/Douyin không logo");
        sb.AppendLine("• /sticker : Tạo hoặc lấy link tải gói sticker/ảnh sticker");
        sb.AppendLine("• /lenh | /trogiup | /help | / : Xem danh sách tất cả các lệnh /");

        sb.AppendLine("\n⏰ 2. NHẮC VIỆC & GHI CHÚ CÁ NHÂN:");
        sb.AppendLine("• /nhac <thời gian> <nội dung> : Hẹn giờ nhắc việc (VD: /nhac 15p họp nhóm, /nhac 17:30 đón con)");
        sb.AppendLine("• /dsnhac : Xem danh sách các nhắc nhở đang chờ");
        sb.AppendLine("• /xoanhac <mã> : Hủy/xóa lịch nhắc việc");
        sb.AppendLine("• /ghichu <nội dung> : Lưu ghi chú cá nhân (gõ /ghichu hoặc /dsghichu để xem tất cả)");
        sb.AppendLine("• /xoaghichu <mã> : Xóa ghi chú cá nhân");

        sb.AppendLine("\n💡 3. ĐỀ XUẤT TÍNH NĂNG:");
        sb.AppendLine("• /gopy <mô tả> : Gửi đề xuất tính năng mới cho Admin/Chủ sở hữu");

        if (isAdmin)
        {
            sb.AppendLine("\n⚙️ 4. QUẢN TRỊ (DÀNH CHO ADMIN):");
            sb.AppendLine("• /datnhom <Tên nhóm> : (Trong nhóm) Đặt tên gợi nhớ cho nhóm Zalo");
            if (!isPersonalMode)
            {
                sb.AppendLine("• /ds hoặc /phieu : Xem danh sách các phiếu hỗ trợ đang chờ");
                sb.AppendLine("• /tl <MãPhiếu> <Nội dung> (hoặc > <Nội dung>) : Trả lời phiếu hỗ trợ");
            }

            sb.AppendLine("\n🚀 5. AI CODER & TỰ ĐỘNG PHÁT TRIỂN (ADMIN):");
            sb.AppendLine("• /dev <mô tả> : Ra lệnh cho AI Coder tự viết code & tạo PR GitHub");
            sb.AppendLine("• /dsdev : Xem danh sách các Dev Jobs");
            sb.AppendLine("• /chay <MãJob> : Chạy/kích hoạt lại máy ảo Cloud cho Job");
            sb.AppendLine("• /sua <MãJob> <yêu cầu> : Yêu cầu AI sửa tiếp code trên nhánh nháp");
            sb.AppendLine("• /duyet <MãJob> : Duyệt PR, merge main & tự động deploy Render");
            sb.AppendLine("• /huy <MãJob> : Hủy nhánh nháp của Job");
            sb.AppendLine("• /tuchoi <MãJob> [lý do] : Từ chối đề xuất tính năng");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task RunTypingLoopAsync(string botToken, string chatId, CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < 15 && !ct.IsCancellationRequested; i++)
            {
                var ok = await _zaloClient.SendTypingActionAsync(botToken, chatId, ct);
                if (!ok || ct.IsCancellationRequested)
                    break;

                await Task.Delay(TimeSpan.FromSeconds(4), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation once bot reply is ready
        }
        catch
        {
            // Typing indicator is best-effort only
        }
    }

    private static void PruneOldIds()
    {
        if (ProcessedMessageIds.Count < 500)
            return;

        var cutoff = DateTime.UtcNow.AddHours(-6);
        foreach (var kv in ProcessedMessageIds)
        {
            if (kv.Value < cutoff)
                ProcessedMessageIds.TryRemove(kv.Key, out _);
        }
    }

    [GeneratedRegex(@"^@\S+[\s,:\-]*")]
    private static partial Regex LeadingMentionRegex();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"^(?:(?:/(?:traloi|tl)\s+)?#?[Tt]?(?<num>\d{3,5}))\s+(?<reply>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QuickTicketReplyRegex();

    [GeneratedRegex(@"^(?<h>\d{1,2})\s*(?:h|g|giờ|gio)\s*(?<m>\d{1,2})\s*(?:p|ph|phút|phut|m)?\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RelHourMinRegex();

    [GeneratedRegex(@"^(?<val>\d{1,4})\s*(?<unit>phút|phut|ph|p|min|m|giờ|gio|h|g|giây|giay|s|ngày|ngay|d)\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RelSingleUnitRegex();

    [GeneratedRegex(@"^(?:(?<mai>mai|ngay\s*mai)\s+|(?<date>\d{1,2}[/\-]\d{1,2}(?:[/\-]\d{2,4})?)\s+)?(?<hh>\d{1,2})(?::|h|g)(?<mm>\d{2})?(?:\s+(?:(?<mai>mai|ngay\s*mai)|(?<date>\d{1,2}[/\-]\d{1,2}(?:[/\-]\d{2,4})?)))?\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AbsTimeDateRegex();
}
