using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZaloBotHSCB.Services;

public partial class VideoDownloadService
{
    private const string TikWmApiEndpoint = "https://www.tikwm.com/api/";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<VideoDownloadService> _logger;

    public VideoDownloadService(IHttpClientFactory httpClientFactory, ILogger<VideoDownloadService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool TryExtractVideoUrl(string text, out string videoUrl)
    {
        videoUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var match = VideoUrlRegex().Match(text);
        if (!match.Success)
            return false;

        videoUrl = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '"', '\'');
        return Uri.TryCreate(videoUrl, UriKind.Absolute, out _);
    }

    public async Task<string> ProcessVideoDownloadAsync(string rawUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return "⚠️ Đường dẫn video không hợp lệ. Vui lòng gửi đúng link dạng https://...";

        var host = uri.Host.ToLowerInvariant();
        
        // Sử dụng yt-dlp nếu có thể cho các nền tảng
        try
        {
            var stdOutBuffer = new System.Text.StringBuilder();
            var stdErrBuffer = new System.Text.StringBuilder();

            var result = await CliWrap.Cli.Wrap("yt-dlp")
                .WithArguments(new[] { "--get-url", "--get-title", "--get-duration", "--no-warnings", uri.ToString() })
                .WithStandardOutputPipe(CliWrap.PipeTarget.ToStringBuilder(stdOutBuffer))
                .WithStandardErrorPipe(CliWrap.PipeTarget.ToStringBuilder(stdErrBuffer))
                .WithValidation(CliWrap.CommandResultValidation.None)
                .ExecuteAsync(ct);

            if (result.ExitCode == 0 && stdOutBuffer.Length > 0)
            {
                var lines = stdOutBuffer.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 0)
                {
                    var title = lines[0].Trim();
                    var downloadUrl = lines.Length > 1 ? lines[lines.Length - 1].Trim() : lines[0].Trim();

                    var sb = new StringBuilder();
                    sb.AppendLine("🎬 ĐÃ TẢI/TRÍCH XUẤT VIDEO QUA YT-DLP THÀNH CÔNG!");
                    if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("http"))
                        sb.AppendLine($"📝 Tiêu đề: {title}");
                    sb.AppendLine();
                    sb.AppendLine($"🎥 Link tải video trực tiếp:\n{downloadUrl}");
                    sb.Append("💡 Bấm trực tiếp vào link trên để xem hoặc tải về máy.");
                    return sb.ToString();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "yt-dlp không khả dụng hoặc gặp lỗi, fallback sang API thông thường.");
        }

        if (host.Contains("youtube.com") || host.Contains("youtu.be"))
        {
            return "ℹ️ Lệnh /taivideo hiện chuyên hỗ trợ tải video **không logo** cho **TikTok và Douyin**.\n💡 Với link YouTube, bạn hãy dùng lệnh `/tomtat " + rawUrl + "` để tóm tắt nội dung nhé!";
        }

        if (host.Contains("facebook.com") || host.Contains("fb.watch") || host.Contains("instagram.com") || host.Contains("instagr.am"))
        {
            return "ℹ️ Hiện tại máy chủ chưa hỗ trợ lấy link tải trực tiếp từ Facebook/Instagram do nền tảng chặn truy cập ẩn danh.\n💡 Bạn có thể gửi link **TikTok** hoặc **Douyin** (VD: `/taivideo https://vt.tiktok.com/...`) để tải video không logo nhé!";
        }

        if (!host.Contains("tiktok.com") && !host.Contains("douyin.com"))
        {
            return "ℹ️ Nền tảng này chưa được hỗ trợ tải video không logo.\n💡 Hiện hỗ trợ tốt nhất cho link **TikTok** và **Douyin** (VD: `/taivideo https://vt.tiktok.com/...`).";
        }

        try
        {
            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Post, TikWmApiEndpoint);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("url", uri.ToString()),
                new KeyValuePair<string, string>("hd", "1")
            ]);

            using var res = await client.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("TikWM trả về HTTP {Status} cho URL {Url}", (int)res.StatusCode, uri);
                return $"⚠️ Máy chủ trích xuất video tạm thời phản hồi lỗi (HTTP {(int)res.StatusCode}). Bạn thử lại sau ít phút nhé!";
            }

            if (!body.TrimStart().StartsWith('{'))
            {
                _logger.LogWarning("TikWM trả về nội dung không phải JSON cho URL {Url}", uri);
                return "⚠️ Dịch vụ tải video tạm thời bị giới hạn truy cập từ máy chủ đám mây. Bạn vui lòng thử lại sau ít phút.";
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;

            if (code != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                var apiMsg = root.TryGetProperty("msg", out var msgEl) ? msgEl.GetString() : null;
                _logger.LogWarning("TikWM code={Code}, msg={Msg} cho URL {Url}", code, apiMsg, uri);
                return "⚠️ Không thể lấy link tải cho video này (có thể video đang đặt riêng tư, đã bị xóa hoặc hệ thống đang bận).";
            }

            var title = data.TryGetProperty("title", out var tEl) ? tEl.GetString()?.Trim() : null;
            var duration = data.TryGetProperty("duration", out var dEl) && dEl.ValueKind == JsonValueKind.Number
                ? dEl.GetInt32()
                : 0;
            string? authorName = null;
            if (data.TryGetProperty("author", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
            {
                authorName = aEl.TryGetProperty("nickname", out var nEl) ? nEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(authorName))
                    authorName = aEl.TryGetProperty("unique_id", out var uEl) ? uEl.GetString()?.Trim() : null;
            }

            var hdUrl = NormalizeTikWmUrl(data.TryGetProperty("hdplay", out var hdEl) ? hdEl.GetString() : null);
            var sdUrl = NormalizeTikWmUrl(data.TryGetProperty("play", out var playEl) ? playEl.GetString() : null);
            var musicUrl = NormalizeTikWmUrl(data.TryGetProperty("music", out var mEl) ? mEl.GetString() : null);

            var imageUrls = new List<string>();
            if (data.TryGetProperty("images", out var imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in imgsEl.EnumerateArray())
                {
                    var img = NormalizeTikWmUrl(item.GetString());
                    if (!string.IsNullOrWhiteSpace(img))
                        imageUrls.Add(img);
                }
            }

            if (string.IsNullOrWhiteSpace(hdUrl) && string.IsNullOrWhiteSpace(sdUrl) && imageUrls.Count == 0)
            {
                return "⚠️ Video này không trả về tệp phương tiện khả dụng để tải trực tiếp.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("🎬 ĐÃ TÁCH VIDEO KHÔNG LOGO THÀNH CÔNG!");
            if (!string.IsNullOrWhiteSpace(title))
            {
                var shortTitle = title.Length > 120 ? title[..117].TrimEnd() + "..." : title;
                sb.AppendLine($"📝 Tiêu đề: {shortTitle}");
            }
            if (!string.IsNullOrWhiteSpace(authorName))
                sb.AppendLine($"👤 Tác giả: {authorName}");
            if (duration > 0)
                sb.AppendLine($"⏱️ Thời lượng: {duration / 60:D2}:{duration % 60:D2}");

            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(hdUrl))
                sb.AppendLine($"🎥 Link tải HD (không logo):\n{hdUrl}");
            if (!string.IsNullOrWhiteSpace(sdUrl) && !string.Equals(sdUrl, hdUrl, StringComparison.Ordinal))
                sb.AppendLine($"📥 Link tải MP4 chuẩn (không logo):\n{sdUrl}");

            if (imageUrls.Count > 0)
            {
                sb.AppendLine($"🖼️ Bài đăng dạng ảnh ({imageUrls.Count} ảnh):");
                foreach (var img in imageUrls.Take(5))
                    sb.AppendLine($"• {img}");
                if (imageUrls.Count > 5)
                    sb.AppendLine($"• ... và {imageUrls.Count - 5} ảnh khác");
            }

            if (!string.IsNullOrWhiteSpace(musicUrl))
                sb.AppendLine($"🎵 Nhạc nền (MP3):\n{musicUrl}");

            sb.Append("💡 Bấm trực tiếp vào link trên để xem hoặc tải về máy.");
            return sb.ToString();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "⏱️ Quá thời gian chờ máy chủ xử lý video. Bạn vui lòng thử lại nhé!";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi trích xuất video không logo cho URL: {Url}", rawUrl);
            return "⚠️ Có lỗi kết nối khi trích xuất video không logo. Vui lòng thử lại sau ít phút.";
        }
    }

    private static string? NormalizeTikWmUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('/'))
            return "https://www.tikwm.com" + trimmed;

        return Uri.TryCreate(trimmed, UriKind.Absolute, out _) ? trimmed : null;
    }

    [GeneratedRegex(@"https?://(?:[a-zA-Z0-9-]+\.)*(?:tiktok\.com|douyin\.com|facebook\.com|fb\.watch|instagram\.com|instagr\.am|youtube\.com|youtu\.be)/\S+", RegexOptions.IgnoreCase)]
    private static partial Regex VideoUrlRegex();
}
