using System.Text;
using System.Text.Json;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class ZaloBotClient
{
    private const string BaseApiUrl = "https://bot-api.zaloplatforms.com";
    private const int MaxMessageLength = 1900;

    private readonly BotMongoContext _db;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ZaloBotClient> _logger;

    public string CachedBotName { get; private set; } = string.Empty;

    public ZaloBotClient(BotMongoContext db, IHttpClientFactory httpClientFactory, ILogger<ZaloBotClient> logger)
    {
        _db = db;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<ZaloBotInfoDto> GetMeAsync(string botToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return new ZaloBotInfoDto
            {
                Ok = false,
                ErrorMessage = "Chưa cấu hình Zalo Bot Token."
            };
        }

        try
        {
            var client = _httpClientFactory.CreateClient("ZaloClient");
            var url = $"{BaseApiUrl}/bot{botToken.Trim()}/getMe";
            using var resp = await client.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;

            if (!ok)
            {
                var desc = GetStringProp(root, "description") ?? GetStringProp(root, "error_name") ?? $"HTTP {(int)resp.StatusCode}";
                return new ZaloBotInfoDto { Ok = false, ErrorMessage = desc };
            }

            if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object)
            {
                var botName = GetStringProp(res, "display_name")
                              ?? GetStringProp(res, "bot_name")
                              ?? GetStringProp(res, "account_name")
                              ?? GetStringProp(res, "name")
                              ?? "Zalo Bot";

                if (!string.IsNullOrWhiteSpace(botName))
                    CachedBotName = botName;

                return new ZaloBotInfoDto
                {
                    Ok = true,
                    BotId = GetStringProp(res, "id") ?? string.Empty,
                    BotName = botName,
                    AccountType = GetStringProp(res, "account_type") ?? "BOT",
                    CanJoinGroups = res.TryGetProperty("can_join_groups", out var cjg) && cjg.ValueKind == JsonValueKind.True
                };
            }

            return new ZaloBotInfoDto { Ok = true, BotName = "Zalo Bot" };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi gọi Zalo Bot API getMe.");
            return new ZaloBotInfoDto
            {
                Ok = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<(bool Ok, List<ZaloIncomingMessageDto> Messages, string? Error)> GetUpdatesAsync(
        string botToken,
        int timeoutSeconds = 30,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            return (false, [], "Chưa có Bot Token.");

        try
        {
            var client = _httpClientFactory.CreateClient("ZaloPollingClient");
            var url = $"{BaseApiUrl}/bot{botToken.Trim()}/getUpdates";
            var payload = JsonSerializer.Serialize(new { timeout = timeoutSeconds });

            using var resp = await client.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (string.IsNullOrWhiteSpace(body))
                return (true, [], null);

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                var errorCode = root.TryGetProperty("error_code", out var ecEl) && ecEl.TryGetInt32(out var ec) ? ec : 0;
                var desc = GetStringProp(root, "description") ?? GetStringProp(root, "error_name") ?? body;

                // Long-polling timeout (408) is normal when no new messages arrived during the window
                if (errorCode == 408 || desc.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, [], null);
                }

                return (false, [], $"Zalo API ({errorCode}): {desc}");
            }

            var messages = new List<ZaloIncomingMessageDto>();
            if (root.TryGetProperty("result", out var result))
            {
                if (result.ValueKind == JsonValueKind.Object)
                {
                    var parsed = ParseUpdateElement(result);
                    if (parsed is not null)
                        messages.Add(parsed);
                }
                else if (result.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in result.EnumerateArray())
                    {
                        var parsed = ParseUpdateElement(item);
                        if (parsed is not null)
                            messages.Add(parsed);
                    }
                }
            }

            return (true, messages, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            // HTTP client timeout during long-poll -> retry cleanly
            return (true, [], null);
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> SendMessageAsync(
        string botToken,
        string chatId,
        string text,
        CancellationToken ct = default,
        string? parseMode = null)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(text))
            return (false, "Thiếu botToken, chatId hoặc nội dung tin nhắn.");

        var client = _httpClientFactory.CreateClient("ZaloClient");
        var url = $"{BaseApiUrl}/bot{botToken.Trim()}/sendMessage";

        foreach (var part in SplitMessage(text, MaxMessageLength))
        {
            var (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, part, parseMode, ct);
            if (!partOk && !string.IsNullOrWhiteSpace(parseMode))
            {
                // Fallback to plain text if parse_mode fails on Zalo server
                (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, part, null, ct);
            }

            if (!partOk)
                return (false, partErr);

            try { await _db.RecordOutboundSendAsync(messageParts: 1, photos: 0, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "Không ghi nhận được quota gửi tin nhắn."); }
        }

        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> SendGroupReplyAsync(
        string botToken,
        string chatId,
        string senderName,
        string? quotedPreview,
        string text,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(text))
            return (false, "Thiếu botToken, chatId hoặc nội dung tin nhắn.");

        var displayName = string.IsNullOrWhiteSpace(senderName) ? "Bạn" : senderName.Trim();
        var cleanQuote = string.IsNullOrWhiteSpace(quotedPreview)
            ? string.Empty
            : quotedPreview.Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleanQuote.Length > 90)
            cleanQuote = cleanQuote[..87].TrimEnd() + "...";

        var parts = SplitMessage(text, 1650);
        if (parts.Count == 0)
            return (false, "Thiếu nội dung tin nhắn.");

        var client = _httpClientFactory.CreateClient("ZaloClient");
        var url = $"{BaseApiUrl}/bot{botToken.Trim()}/sendMessage";

        for (var i = 0; i < parts.Count; i++)
        {
            bool partOk;
            string? partErr;

            if (i == 0)
            {
                var headerHtml = $"<b>@{EscapeZaloHtml(displayName)}</b>";
                var headerPlain = $"@{displayName}";
                var sep = "\n";
                if (!string.IsNullOrWhiteSpace(cleanQuote))
                {
                    headerHtml += $"\n<i>💬 \"{EscapeZaloHtml(cleanQuote)}\"</i>";
                    headerPlain += $"\n💬 \"{cleanQuote}\"";
                    sep = "\n\n";
                }

                var htmlPart = $"{headerHtml}{sep}{EscapeZaloHtml(parts[0])}";
                var plainPart = $"{headerPlain}{sep}{parts[0]}";

                if (htmlPart.Length <= 1980)
                {
                    (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, htmlPart, "html", ct);
                    if (!partOk)
                    {
                        (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, plainPart, null, ct);
                    }
                }
                else
                {
                    (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, plainPart, null, ct);
                }
            }
            else
            {
                (partOk, partErr) = await SendSingleMessageAsync(client, url, chatId, parts[i], null, ct);
            }

            if (!partOk)
                return (false, partErr);

            try { await _db.RecordOutboundSendAsync(messageParts: 1, photos: 0, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "Không ghi nhận được quota gửi tin nhắn."); }
        }

        return (true, null);
    }

    public async Task<bool> SendTypingActionAsync(
        string botToken,
        string chatId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var client = _httpClientFactory.CreateClient("ZaloClient");
            var url = $"{BaseApiUrl}/bot{botToken.Trim()}/sendChatAction";
            var payload = JsonSerializer.Serialize(new { chat_id = chatId.Trim(), action = "typing" });

            using var resp = await client.PostAsync(
                url,
                new StringContent(payload, Encoding.UTF8, "application/json"),
                timeoutCts.Token);

            if (!resp.IsSuccessStatusCode)
                return false;

            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Không gửi được trạng thái typing tới ChatId={ChatId}.", chatId);
            return false;
        }
    }

    public async Task<(bool Ok, byte[]? Bytes, string MimeType, string? Error)> DownloadMediaAsync(
        string mediaUrl,
        long maxBytes = 10 * 1024 * 1024,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl) ||
            !Uri.TryCreate(mediaUrl.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, null, "image/jpeg", "URL hình ảnh không hợp lệ.");
        }

        try
        {
            var client = _httpClientFactory.CreateClient("ZaloClient");
            using var resp = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, "image/jpeg", $"HTTP {(int)resp.StatusCode} khi tải ảnh.");
            }

            if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > maxBytes)
            {
                return (false, null, "image/jpeg", "Hình ảnh vượt quá giới hạn 10MB.");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > maxBytes)
                    return (false, null, "image/jpeg", "Hình ảnh vượt quá giới hạn 10MB.");
                ms.Write(buffer, 0, read);
            }

            var bytes = ms.ToArray();
            if (bytes.Length == 0)
                return (false, null, "image/jpeg", "Hình ảnh tải về rỗng.");

            var headerMime = resp.Content.Headers.ContentType?.MediaType;
            var mime = !string.IsNullOrWhiteSpace(headerMime) && headerMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? headerMime.ToLowerInvariant()
                : DetectImageMimeType(bytes);

            return (true, bytes, mime, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, "image/jpeg", ex.Message);
        }
    }

    private static string EscapeZaloHtml(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        return input
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");
    }

    private static string DetectImageMimeType(byte[] bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return "image/webp";
        if (bytes.Length >= 4 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            return "image/gif";
        return "image/jpeg";
    }

    private static async Task<(bool Ok, string? Error)> SendSingleMessageAsync(
        HttpClient client,
        string url,
        string chatId,
        string part,
        string? parseMode,
        CancellationToken ct)
    {
        object bodyObj = string.IsNullOrWhiteSpace(parseMode)
            ? new { chat_id = chatId, text = part }
            : new { chat_id = chatId, text = part, parse_mode = parseMode.Trim() };

        var payload = JsonSerializer.Serialize(bodyObj);
        using var resp = await client.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            return (false, $"HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var desc = GetStringProp(doc.RootElement, "description") ?? body;
            return (false, desc);
        }

        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> SendPhotoAsync(
        string botToken,
        string chatId,
        string photoUrl,
        string? caption = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(photoUrl))
            return (false, "Thiếu botToken, chatId hoặc photoUrl.");

        try
        {
            var client = _httpClientFactory.CreateClient("ZaloClient");
            var url = $"{BaseApiUrl}/bot{botToken.Trim()}/sendPhoto";

            var cleanCaption = string.IsNullOrWhiteSpace(caption)
                ? null
                : (caption.Trim().Length > MaxMessageLength
                    ? caption.Trim()[..(MaxMessageLength - 3)] + "..."
                    : caption.Trim());

            object bodyObj = cleanCaption is null
                ? new { chat_id = chatId, photo = photoUrl.Trim() }
                : new { chat_id = chatId, photo = photoUrl.Trim(), caption = cleanCaption };

            var payload = JsonSerializer.Serialize(bodyObj);
            using var resp = await client.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)resp.StatusCode}: {body}");
            }

            using var doc = JsonDocument.Parse(body);
            var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                var desc = GetStringProp(doc.RootElement, "description") ?? body;
                return (false, desc);
            }

            try { await _db.RecordOutboundSendAsync(messageParts: 0, photos: 1, ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "Không ghi nhận được quota gửi ảnh."); }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> SetWebhookAsync(
        string botToken,
        string webhookUrl,
        string secretToken,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(webhookUrl))
            return (false, "Thiếu Bot Token hoặc Webhook URL.");

        var client = _httpClientFactory.CreateClient("ZaloClient");
        var url = $"{BaseApiUrl}/bot{botToken.Trim()}/setWebhook";
        var payload = JsonSerializer.Serialize(new
        {
            url = webhookUrl.Trim(),
            secret_token = secretToken.Trim()
        });

        using var resp = await client.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        return ok ? (true, null) : (false, GetStringProp(doc.RootElement, "description") ?? body);
    }

    public async Task<(bool Ok, string? Error)> DeleteWebhookAsync(string botToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            return (false, "Thiếu Bot Token.");

        var client = _httpClientFactory.CreateClient("ZaloClient");
        var url = $"{BaseApiUrl}/bot{botToken.Trim()}/deleteWebhook";
        using var resp = await client.PostAsync(url, new StringContent("{}", Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
        return ok ? (true, null) : (false, GetStringProp(doc.RootElement, "description") ?? body);
    }

    public async Task<(bool Ok, string? Error)> SendStickerAsync(
        string botToken,
        string chatId,
        string stickerId,
        string? packageId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId) || string.IsNullOrWhiteSpace(stickerId))
            return (false, "Thiếu botToken, chatId hoặc stickerId.");

        try
        {
            var client = _httpClientFactory.CreateClient("ZaloClient");
            var url = $"{BaseApiUrl}/bot{botToken.Trim()}/sendSticker";
            var payload = JsonSerializer.Serialize(new
            {
                chat_id = chatId,
                sticker_id = stickerId.Trim(),
                package_id = string.IsNullOrWhiteSpace(packageId) ? null : packageId.Trim()
            });

            using var resp = await client.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"), ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}: {body}");

            using var doc = JsonDocument.Parse(body);
            var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            return ok ? (true, null) : (false, GetStringProp(doc.RootElement, "description") ?? body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static ZaloIncomingMessageDto? ParseUpdateElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        if (!element.TryGetProperty("event_name", out _) &&
            element.TryGetProperty("result", out var resultEl) &&
            resultEl.ValueKind == JsonValueKind.Object)
        {
            element = resultEl;
        }

        var eventName = GetStringProp(element, "event_name") ?? string.Empty;
        if (!element.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            return null;

        var dto = new ZaloIncomingMessageDto
        {
            EventName = eventName,
            MessageId = GetStringProp(msg, "message_id") ?? GetStringProp(msg, "msg_id") ?? string.Empty,
            Text = GetStringProp(msg, "text") ?? string.Empty,
            PhotoUrl = GetStringProp(msg, "photo_url") ?? string.Empty,
            Caption = GetStringProp(msg, "caption") ?? string.Empty,
            FileUrl = GetStringProp(msg, "file_url") ?? string.Empty,
            FileName = GetStringProp(msg, "file_name") ?? string.Empty
        };

        if (msg.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in attEl.EnumerateArray())
            {
                if (att.ValueKind != JsonValueKind.Object)
                    continue;

                var attType = GetStringProp(att, "type") ?? string.Empty;
                if (!att.TryGetProperty("payload", out var payloadEl) || payloadEl.ValueKind != JsonValueKind.Object)
                    continue;

                var payloadUrl = GetStringProp(payloadEl, "url") ?? string.Empty;
                if (attType.Equals("image", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(dto.PhotoUrl) &&
                    !string.IsNullOrWhiteSpace(payloadUrl))
                {
                    dto.PhotoUrl = payloadUrl;
                }
                else if (attType.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(dto.FileUrl) && !string.IsNullOrWhiteSpace(payloadUrl))
                        dto.FileUrl = payloadUrl;
                    if (string.IsNullOrWhiteSpace(dto.FileName))
                        dto.FileName = GetStringProp(payloadEl, "name") ?? GetStringProp(payloadEl, "file_name") ?? string.Empty;
                }
            }
        }

        if (msg.TryGetProperty("date", out var dateEl) && dateEl.TryGetInt64(out var ts))
            dto.TimestampMs = ts;

        if (msg.TryGetProperty("from", out var fromEl) && fromEl.ValueKind == JsonValueKind.Object)
        {
            dto.SenderId = GetStringProp(fromEl, "id") ?? string.Empty;
            dto.SenderName = GetStringProp(fromEl, "display_name")
                             ?? GetStringProp(fromEl, "name")
                             ?? "Cán bộ";
            dto.SenderIsBot = fromEl.TryGetProperty("is_bot", out var isBotEl) && isBotEl.ValueKind == JsonValueKind.True;
        }

        if (msg.TryGetProperty("chat", out var chatEl) && chatEl.ValueKind == JsonValueKind.Object)
        {
            dto.ChatId = GetStringProp(chatEl, "id") ?? string.Empty;
            dto.ChatType = (GetStringProp(chatEl, "chat_type") ?? "PRIVATE").ToUpperInvariant();
            dto.ChatTitle = GetStringProp(chatEl, "title")
                            ?? GetStringProp(chatEl, "name")
                            ?? GetStringProp(chatEl, "group_name")
                            ?? string.Empty;
        }

        return dto;
    }

    private static List<string> SplitMessage(string text, int maxLen)
    {
        var parts = new List<string>();
        var remaining = text.Trim();

        while (remaining.Length > maxLen)
        {
            var splitAt = remaining.LastIndexOf('\n', maxLen);
            if (splitAt < maxLen / 2)
                splitAt = remaining.LastIndexOf(' ', maxLen);
            if (splitAt < maxLen / 2)
                splitAt = maxLen;

            parts.Add(remaining[..splitAt].Trim());
            remaining = remaining[splitAt..].Trim();
        }

        if (remaining.Length > 0)
            parts.Add(remaining);

        return parts;
    }

    private static string? GetStringProp(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop))
            return null;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }
}
