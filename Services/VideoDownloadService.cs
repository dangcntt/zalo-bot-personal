using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;

namespace ZaloBotHSCB.Services;

public sealed record CachedVideoEntry(
    string FilePath,
    string FileName,
    string ContentType,
    DateTime CreatedAtUtc,
    long FileSizeBytes);

public partial class VideoDownloadService
{
    private const string TikWmApiEndpoint = "https://www.tikwm.com/api/";
    private const int MaxCachedFiles = 10;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
    private static readonly string VideoTempDir = Path.Combine(Path.GetTempPath(), "zalobot_videos");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<VideoDownloadService> _logger;
    private readonly ConcurrentDictionary<string, CachedVideoEntry> _cache = new(StringComparer.Ordinal);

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
        return Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public bool TryGetCachedVideo(string token, out CachedVideoEntry? entry)
    {
        entry = null;
        CleanupExpiredFiles();

        if (string.IsNullOrWhiteSpace(token) || !HexTokenRegex().IsMatch(token))
            return false;

        if (!_cache.TryGetValue(token, out var candidate))
            return false;

        if (DateTime.UtcNow - candidate.CreatedAtUtc > CacheTtl || !File.Exists(candidate.FilePath))
        {
            _cache.TryRemove(token, out _);
            TryDeleteFile(candidate.FilePath);
            return false;
        }

        entry = candidate;
        return true;
    }

    public async Task<string> ProcessVideoDownloadAsync(
        string rawUrl,
        string? publicBaseUrl = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "⚠️ Đường dẫn video không hợp lệ. Vui lòng gửi đúng link dạng https://...";
        }

        var host = uri.Host.ToLowerInvariant();
        var isTikTokOrDouyin = host.Contains("tiktok.com") || host.Contains("douyin.com");
        var isSupportedPlatform = isTikTokOrDouyin ||
                                  host.Contains("facebook.com") ||
                                  host.Contains("fb.watch") ||
                                  host.Contains("instagram.com") ||
                                  host.Contains("instagr.am") ||
                                  host.Contains("youtube.com") ||
                                  host.Contains("youtu.be");

        if (!isSupportedPlatform)
        {
            return "ℹ️ Nền tảng này chưa được hỗ trợ.\n💡 Lệnh /taivideo hỗ trợ tốt nhất cho **TikTok, Douyin, Facebook, Instagram, YouTube Shorts** (VD: `/taivideo https://vt.tiktok.com/...`).";
        }

        // Tier 1: TikTok / Douyin qua TikWM API (nhanh, khong ton bang thong server neu khong bi chan IP)
        if (isTikTokOrDouyin)
        {
            var tikWmReply = await TryTikWmAsync(uri, ct);
            if (!string.IsNullOrWhiteSpace(tikWmReply))
                return tikWmReply;
        }

        // Tier 2: yt-dlp tai file tam ve server va cap link download truc tiep qua /api/video/download/{token}
        return await TryYtDlpDownloadAsync(uri, publicBaseUrl, ct);
    }

    private async Task<string?> TryTikWmAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var tikCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tikCts.CancelAfter(TimeSpan.FromSeconds(10));

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Post, TikWmApiEndpoint);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("Origin", "https://www.tikwm.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.tikwm.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("url", uri.ToString()),
                new KeyValuePair<string, string>("hd", "1")
            ]);

            using var res = await client.SendAsync(req, tikCts.Token);
            var body = await res.Content.ReadAsStringAsync(tikCts.Token);

            if (!res.IsSuccessStatusCode || !body.TrimStart().StartsWith('{'))
            {
                _logger.LogWarning("TikWM trả về HTTP {Status} cho URL {Url}, chuyển sang yt-dlp.", (int)res.StatusCode, uri);
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : -1;

            if (code != 0 || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                var apiMsg = root.TryGetProperty("msg", out var msgEl) ? msgEl.GetString() : null;
                _logger.LogWarning("TikWM code={Code}, msg={Msg} cho URL {Url}, chuyển sang yt-dlp.", code, apiMsg, uri);
                return null;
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
                return null;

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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TikWM không khả dụng cho {Url}, chuyển sang yt-dlp.", uri);
            return null;
        }
    }

    private async Task<string> TryYtDlpDownloadAsync(Uri uri, string? publicBaseUrl, CancellationToken ct)
    {
        CleanupExpiredFiles();
        Directory.CreateDirectory(VideoTempDir);

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var outputTemplate = Path.Combine(VideoTempDir, $"{token}.%(ext)s");

        try
        {
            using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dlCts.CancelAfter(TimeSpan.FromSeconds(45));

            var stdOutBuffer = new StringBuilder();
            var stdErrBuffer = new StringBuilder();

            var args = new[]
            {
                "--no-simulate",
                "--no-warnings",
                "--no-playlist",
                "--no-progress",
                "-f", "bestvideo[vcodec^=avc1][ext=mp4]+bestaudio[acodec^=mp4a][ext=m4a]/bestvideo[ext=mp4]+bestaudio[ext=m4a]/best[ext=mp4]/best",
                "--merge-output-format", "mp4",
                "--max-filesize", "45M",
                "--socket-timeout", "15",
                "--user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
                "--print", "after_move:TITLE:%(title).120s",
                "--print", "after_move:UPLOADER:%(uploader,creator,channel).80s",
                "--print", "after_move:DURATION:%(duration_string,duration)s",
                "--print", "after_move:FILEPATH:%(filepath)s",
                "-o", outputTemplate,
                uri.ToString()
            };

            var result = await Cli.Wrap("yt-dlp")
                .WithArguments(args)
                .WithStandardOutputPipe(PipeTarget.ToStringBuilder(stdOutBuffer, Encoding.UTF8))
                .WithStandardErrorPipe(PipeTarget.ToStringBuilder(stdErrBuffer, Encoding.UTF8))
                .WithValidation(CommandResultValidation.None)
                .ExecuteAsync(dlCts.Token);

            var stdout = stdOutBuffer.ToString();
            var stderr = stdErrBuffer.ToString();

            string? title = null;
            string? uploader = null;
            string? durationStr = null;
            string? parsedFilePath = null;

            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("TITLE:", StringComparison.Ordinal))
                    title = CleanMetaValue(line["TITLE:".Length..]);
                else if (line.StartsWith("UPLOADER:", StringComparison.Ordinal))
                    uploader = CleanMetaValue(line["UPLOADER:".Length..]);
                else if (line.StartsWith("DURATION:", StringComparison.Ordinal))
                    durationStr = CleanMetaValue(line["DURATION:".Length..]);
                else if (line.StartsWith("FILEPATH:", StringComparison.Ordinal))
                    parsedFilePath = line["FILEPATH:".Length..].Trim();
            }

            var downloadedPath = ResolveDownloadedFilePath(token, parsedFilePath);
            if (downloadedPath is not null)
            {
                var fi = new FileInfo(downloadedPath);
                if (fi.Exists && fi.Length > 1024)
                {
                    var ext = string.IsNullOrWhiteSpace(fi.Extension) ? ".mp4" : fi.Extension.ToLowerInvariant();
                    var contentType = ResolveContentType(ext);
                    var fileName = $"video_{token[..8]}{ext}";

                    _cache[token] = new CachedVideoEntry(
                        fi.FullName,
                        fileName,
                        contentType,
                        DateTime.UtcNow,
                        fi.Length);
                    CleanupExpiredFiles();

                    var baseUrl = ResolvePublicBaseUrl(publicBaseUrl);
                    var downloadUrl = $"{baseUrl}/api/video/download/{token}";
                    var sizeMb = (fi.Length / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);

                    var sb = new StringBuilder();
                    sb.AppendLine("🎬 ĐÃ TẢI VIDEO THÀNH CÔNG!");
                    if (!string.IsNullOrWhiteSpace(title))
                        sb.AppendLine($"📝 Tiêu đề: {title}");
                    if (!string.IsNullOrWhiteSpace(uploader))
                        sb.AppendLine($"👤 Tác giả: {uploader}");
                    if (!string.IsNullOrWhiteSpace(durationStr))
                        sb.AppendLine($"⏱️ Thời lượng: {durationStr}");
                    sb.AppendLine($"📦 Dung lượng: {sizeMb} MB");
                    sb.AppendLine();
                    sb.AppendLine($"📥 Link tải trực tiếp (MP4):\n{downloadUrl}");
                    sb.Append("⏳ Link có hiệu lực trong 30 phút. Bấm trực tiếp để xem hoặc tải về máy.");
                    return sb.ToString();
                }
            }

            DeletePartialFiles(token);
            var errSummary = SummarizeYtDlpError(stderr, result.ExitCode);
            _logger.LogWarning("yt-dlp thất bại (exit={ExitCode}) cho {Url}: {Stderr}", result.ExitCode, uri, stderr.Trim());
            return errSummary;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DeletePartialFiles(token);
            return "⏱️ Quá thời gian chờ tải video (45 giây). Video có thể quá dài hoặc kết nối nền tảng đang chậm.";
        }
        catch (Exception ex)
        {
            DeletePartialFiles(token);
            _logger.LogWarning(ex, "Lỗi chạy yt-dlp cho {Url}", uri);
            return "⚠️ Máy chủ hiện chưa chạy được công cụ trích xuất video (yt-dlp). Vui lòng thử lại sau.";
        }
    }

    private string? ResolveDownloadedFilePath(string token, string? parsedFilePath)
    {
        var fullTempDir = Path.GetFullPath(VideoTempDir);
        if (!string.IsNullOrWhiteSpace(parsedFilePath))
        {
            try
            {
                var candidate = Path.GetFullPath(parsedFilePath);
                if (candidate.StartsWith(fullTempDir, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore malformed path from stdout and fall back to directory lookup
            }
        }

        if (!Directory.Exists(fullTempDir))
            return null;

        return Directory.GetFiles(fullTempDir, $"{token}.*")
            .FirstOrDefault(f =>
                !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase));
    }

    private string SummarizeYtDlpError(string stderr, int exitCode)
    {
        var lower = stderr.ToLowerInvariant();
        if (lower.Contains("file is larger than max-filesize") || lower.Contains("max-filesize"))
            return "⚠️ Video vượt quá giới hạn dung lượng 45 MB của máy chủ nên chưa thể tải trực tiếp.";

        if (lower.Contains("private") || lower.Contains("login") || lower.Contains("cookies") || lower.Contains("sign in"))
            return "⚠️ Video đang đặt chế độ riêng tư hoặc nền tảng yêu cầu đăng nhập mới xem được.";

        if (lower.Contains("ip address is blocked") || lower.Contains("http error 403") || lower.Contains("unable to extract webpage video data") || lower.Contains("429"))
            return $"⚠️ Nền tảng video đang chặn hoặc giới hạn IP máy chủ đám mây (yt-dlp exit={exitCode}).";

        if (lower.Contains("unsupported url") || lower.Contains("video unavailable") || lower.Contains("not available"))
            return "⚠️ Link video không tồn tại, đã bị xóa hoặc không khả dụng ở khu vực máy chủ.";

        return $"⚠️ Không thể trích xuất video từ link này (mã lỗi yt-dlp exit={exitCode}).";
    }

    private void CleanupExpiredFiles()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _cache)
        {
            if (now - kv.Value.CreatedAtUtc > CacheTtl || !File.Exists(kv.Value.FilePath))
            {
                if (_cache.TryRemove(kv.Key, out var removed))
                    TryDeleteFile(removed.FilePath);
            }
        }

        if (_cache.Count > MaxCachedFiles)
        {
            var excess = _cache
                .OrderBy(kv => kv.Value.CreatedAtUtc)
                .Take(_cache.Count - MaxCachedFiles)
                .ToList();

            foreach (var kv in excess)
            {
                if (_cache.TryRemove(kv.Key, out var removed))
                    TryDeleteFile(removed.FilePath);
            }
        }

        try
        {
            if (Directory.Exists(VideoTempDir))
            {
                foreach (var file in Directory.GetFiles(VideoTempDir))
                {
                    if (now - File.GetCreationTimeUtc(file) > TimeSpan.FromMinutes(35))
                        TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Ignore temp cleanup failure
        }
    }

    private static void DeletePartialFiles(string token)
    {
        try
        {
            if (!Directory.Exists(VideoTempDir))
                return;

            foreach (var file in Directory.GetFiles(VideoTempDir, $"{token}.*"))
                TryDeleteFile(file);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore file-in-use errors
        }
    }

    private static string ResolvePublicBaseUrl(string? configuredBaseUrl)
    {
        if (TryNormalizeHttpBaseUrl(configuredBaseUrl, out var normalized))
            return normalized;

        var renderUrl = Environment.GetEnvironmentVariable("RENDER_EXTERNAL_URL");
        if (TryNormalizeHttpBaseUrl(renderUrl, out normalized))
            return normalized;

        return "https://zalo-bot-personal.onrender.com";
    }

    private static bool TryNormalizeHttpBaseUrl(string? candidate, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var trimmed = candidate.Trim().TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            normalized = trimmed;
            return true;
        }

        return false;
    }

    private static string? CleanMetaValue(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            string.Equals(trimmed, "NA", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    private static string ResolveContentType(string ext) => ext switch
    {
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        _ => "video/mp4"
    };

    private static string? NormalizeTikWmUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('/'))
            return "https://www.tikwm.com" + trimmed;

        return Uri.TryCreate(trimmed, UriKind.Absolute, out _) ? trimmed : null;
    }

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex HexTokenRegex();

    [GeneratedRegex(@"https?://(?:[a-zA-Z0-9-]+\.)*(?:tiktok\.com|douyin\.com|facebook\.com|fb\.watch|instagram\.com|instagr\.am|youtube\.com|youtu\.be)/\S+", RegexOptions.IgnoreCase)]
    private static partial Regex VideoUrlRegex();
}
