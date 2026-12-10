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
    private readonly ILogger<ZaloMessageProcessorService> _logger;

    private static readonly ConcurrentDictionary<string, DateTime> ProcessedMessageIds = new();

    public ZaloMessageProcessorService(
        BotMongoContext db,
        AiReplyService aiReply,
        ZaloBotClient zaloClient,
        KnowledgeBaseService kb,
        ILogger<ZaloMessageProcessorService> logger)
    {
        _db = db;
        _aiReply = aiReply;
        _zaloClient = zaloClient;
        _kb = kb;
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

        // Admin-only group command: /datnhom <Tên nhóm>
        if (!config.IsPersonalMode && isGroup && isAdminSender &&
            (cleanQuestion.Equals("/datnhom", StringComparison.OrdinalIgnoreCase) ||
             cleanQuestion.StartsWith("/datnhom ", StringComparison.OrdinalIgnoreCase)))
        {
            var newGroupName = cleanQuestion.Length > 8 ? cleanQuestion[8..].Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(newGroupName))
            {
                await _zaloClient.SendMessageAsync(
                    config.BotToken,
                    incoming.ChatId,
                    "Cú pháp đặt tên nhóm: @Bot HSCBCC /datnhom <Tên nhóm>\nVí dụ: @Bot HSCBCC /datnhom Nhóm Hỗ trợ Xã Phường",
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

        if (isFileOrUnsupportedEvent)
        {
            const string unsupportedReply =
                "📎 Hiện Zalo Bot mới hỗ trợ đọc tin nhắn chữ và hình ảnh trực tiếp, chưa đọc được tệp đính kèm (PDF/Word/Excel/âm thanh...). Bạn chụp ảnh nội dung cần xem gửi lên hoặc dán văn bản để mình hỗ trợ ngay nhé!";

            var (unsupOk, unsupErr) = config.IsPersonalMode && isGroup
                ? await _zaloClient.SendGroupReplyAsync(config.BotToken, incoming.ChatId, incoming.SenderName, incoming.FileName, unsupportedReply, ct)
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
        if (isImageEvent)
        {
            var dl = await _zaloClient.DownloadMediaAsync(incoming.PhotoUrl, ct: ct);
            if (!dl.Ok || dl.Bytes is null)
            {
                _logger.LogWarning("Tải ảnh từ Zalo thất bại (ChatId={ChatId}): {Error}", incoming.ChatId, dl.Error);
                const string dlErrReply = "⚠️ Mình chưa tải được hình ảnh vừa gửi (có thể ảnh quá lớn >10MB hoặc link hết hạn). Bạn gửi lại giúp mình nhé!";
                var (errSentOk, errSentMsg) = config.IsPersonalMode && isGroup
                    ? await _zaloClient.SendGroupReplyAsync(config.BotToken, incoming.ChatId, incoming.SenderName, cleanQuestion, dlErrReply, ct)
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

        var aiResult = await _aiReply.GenerateReplyAsync(
            cleanQuestion,
            incoming.ChatId,
            incoming.SenderName,
            isGroup,
            ct,
            isWebTest: false,
            senderId: incoming.SenderId,
            imageBytes: downloadedImage,
            imageMimeType: downloadedMime);

        bool sentOk;
        string? sendErr;
        if (config.IsPersonalMode && isGroup)
        {
            var quotePreview = isImageEvent
                ? (string.IsNullOrWhiteSpace(cleanQuestion) ? "🖼️ [Hình ảnh]" : $"🖼️ {cleanQuestion}")
                : cleanQuestion;
            (sentOk, sendErr) = await _zaloClient.SendGroupReplyAsync(
                config.BotToken,
                incoming.ChatId,
                incoming.SenderName,
                quotePreview,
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
}
