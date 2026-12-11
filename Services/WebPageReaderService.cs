using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public partial class WebPageReaderService
{
    private const int MaxHtmlBytes = 1536 * 1024; // 1.5 MB
    private const int MaxCleanTextChars = 8000;
    private const int MaxTikTokVideoBytes = 15 * 1024 * 1024; // 15 MB
    private const int MaxTikTokAudioBytes = 8 * 1024 * 1024;  // 8 MB
    private const int MaxSlideImageBytes = 3 * 1024 * 1024;   // 3 MB per slide

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WebPageReaderService> _logger;

    public WebPageReaderService(IHttpClientFactory httpClientFactory, ILogger<WebPageReaderService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<(bool Ok, string Title, string CleanText, string FinalUrl, string? Error)> FetchCleanPageAsync(
        string rawUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, string.Empty, string.Empty, rawUrl ?? string.Empty, "URL không hợp lệ (chỉ hỗ trợ http:// hoặc https://).");
        }

        if (await IsPrivateOrLocalHostAsync(uri.Host, ct))
        {
            return (false, string.Empty, string.Empty, uri.ToString(), "Không cho phép truy cập địa chỉ nội bộ hoặc localhost.");
        }

        try
        {
            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "vi-VN,vi;q=0.9,en;q=0.8");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var finalUri = resp.RequestMessage?.RequestUri ?? uri;
            if (!string.Equals(finalUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase) &&
                await IsPrivateOrLocalHostAsync(finalUri.Host, ct))
            {
                return (false, string.Empty, string.Empty, finalUri.ToString(), "Liên kết chuyển hướng tới địa chỉ nội bộ không hợp lệ.");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return (false, string.Empty, string.Empty, finalUri.ToString(), $"Trang web trả về mã HTTP {(int)resp.StatusCode}.");
            }

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "text/html";
            if (!mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("text", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return (false, string.Empty, string.Empty, finalUri.ToString(), $"Định dạng trang không phải văn bản/HTML ({mediaType}).");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                var toCopy = Math.Min(read, MaxHtmlBytes - total);
                if (toCopy > 0)
                {
                    ms.Write(buffer, 0, toCopy);
                    total += toCopy;
                }
                if (total >= MaxHtmlBytes)
                    break;
            }

            var rawText = Encoding.UTF8.GetString(ms.ToArray());
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return (false, string.Empty, string.Empty, finalUri.ToString(), "Trang web không trả về nội dung.");
            }

            var titleMatch = HtmlTitleRegex().Match(rawText);
            var title = titleMatch.Success
                ? CollapseWhitespace(WebUtility.HtmlDecode(HtmlTagRegex().Replace(titleMatch.Groups[1].Value, " ")))
                : finalUri.Host;

            string cleanText;
            if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                cleanText = CleanHtmlToText(rawText);
            }
            else
            {
                cleanText = CollapseWhitespace(rawText);
            }

            if (cleanText.Length > MaxCleanTextChars)
                cleanText = cleanText[..MaxCleanTextChars];

            if (string.IsNullOrWhiteSpace(cleanText))
            {
                return (false, title, string.Empty, finalUri.ToString(), "Không trích xuất được nội dung văn bản (có thể trang yêu cầu JavaScript hoặc đăng nhập).");
            }

            return (true, title, cleanText, finalUri.ToString(), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, string.Empty, string.Empty, uri.ToString(), ex.Message);
        }
    }

    public async Task<List<(string Title, string Snippet, string Url, string Published)>> SearchWebLiveAsync(
        string query,
        int maxResults = 5,
        CancellationToken ct = default)
    {
        var results = new List<(string Title, string Snippet, string Url, string Published)>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(query))
            return results;

        var client = _httpClientFactory.CreateClient("WebReaderClient");

        // Tier A: Google News RSS (fast, Vietnamese-friendly, 0-cost)
        try
        {
            var rssUrl = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query.Trim())}&hl=vi&gl=VN&ceid=VN:vi";
            using var req = new HttpRequestMessage(HttpMethod.Get, rssUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; ZaloPersonalBot/1.0)");

            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var xmlText = await resp.Content.ReadAsStringAsync(ct);
                var xdoc = XDocument.Parse(xmlText);
                foreach (var item in xdoc.Descendants("item"))
                {
                    if (results.Count >= maxResults)
                        break;

                    var title = item.Element("title")?.Value?.Trim() ?? string.Empty;
                    var link = item.Element("link")?.Value?.Trim() ?? string.Empty;
                    var pubDate = item.Element("pubDate")?.Value?.Trim() ?? string.Empty;
                    var descRaw = item.Element("description")?.Value ?? string.Empty;
                    var snippet = CollapseWhitespace(WebUtility.HtmlDecode(HtmlTagRegex().Replace(descRaw, " ")));

                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(link) && seenUrls.Add(link))
                    {
                        results.Add((title, snippet, link, pubDate));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Google News RSS search failed for query: {Query}", query);
        }

        // Tier B: Supplement with DuckDuckGo HTML if fewer than 2 news hits
        if (results.Count < 2)
        {
            try
            {
                var ddgUrl = $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query.Trim())}";
                using var req = new HttpRequestMessage(HttpMethod.Get, ddgUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36");

                using var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var html = await resp.Content.ReadAsStringAsync(ct);
                    var linkMatches = DdgResultLinkRegex().Matches(html);
                    var snippetMatches = DdgResultSnippetRegex().Matches(html);

                    for (var i = 0; i < linkMatches.Count && results.Count < maxResults; i++)
                    {
                        var rawHref = WebUtility.HtmlDecode(linkMatches[i].Groups["href"].Value.Trim());
                        var title = CollapseWhitespace(WebUtility.HtmlDecode(HtmlTagRegex().Replace(linkMatches[i].Groups["title"].Value, " ")));
                        var resolvedUrl = ResolveDuckDuckGoUrl(rawHref);
                        var snippet = i < snippetMatches.Count
                            ? CollapseWhitespace(WebUtility.HtmlDecode(HtmlTagRegex().Replace(snippetMatches[i].Groups[1].Value, " ")))
                            : string.Empty;

                        if (!string.IsNullOrWhiteSpace(title) &&
                            !string.IsNullOrWhiteSpace(resolvedUrl) &&
                            (resolvedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                             resolvedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
                            seenUrls.Add(resolvedUrl))
                        {
                            results.Add((title, snippet, resolvedUrl, string.Empty));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "DuckDuckGo HTML search failed for query: {Query}", query);
            }
        }

        return results;
    }

    private static string ResolveDuckDuckGoUrl(string rawHref)
    {
        if (string.IsNullOrWhiteSpace(rawHref))
            return string.Empty;

        var href = rawHref.StartsWith("//", StringComparison.Ordinal) ? "https:" + rawHref : rawHref;
        if (Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            var query = uri.Query;
            if (!string.IsNullOrEmpty(query) && query.Contains("uddg=", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var kv in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (kv.StartsWith("uddg=", StringComparison.OrdinalIgnoreCase))
                    {
                        return Uri.UnescapeDataString(kv[5..]);
                    }
                }
            }
        }

        return href;
    }

    private static async Task<bool> IsPrivateOrLocalHostAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;

        var h = host.Trim().ToLowerInvariant();
        if (h == "localhost" || h.EndsWith(".local", StringComparison.Ordinal) || h.EndsWith(".internal", StringComparison.Ordinal))
            return true;

        if (IPAddress.TryParse(h, out var directIp))
            return IsPrivateIp(directIp);

        try
        {
            var addrs = await Dns.GetHostAddressesAsync(h, ct);
            if (addrs.Length == 0)
                return true;
            return addrs.Any(IsPrivateIp);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsPrivateIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                return true;

            var v6 = ip.GetAddressBytes();
            return (v6[0] & 0xFE) == 0xFC; // Unique local address fc00::/7
        }

        var b = ip.GetAddressBytes();
        if (b.Length != 4)
            return true;

        if (b[0] == 0) return true; // 0.0.0.0/8
        if (b[0] == 10) return true; // 10.0.0.0/8
        if (b[0] == 127) return true; // 127.0.0.0/8
        if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
        if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
        return false;
    }

    public static bool TryDetectVideoPlatform(string? rawUrl, out string platform, out string normalizedUrl)
    {
        platform = string.Empty;
        normalizedUrl = string.Empty;

        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be")
        {
            var videoId = ExtractYouTubeVideoId(uri);
            if (!string.IsNullOrWhiteSpace(videoId))
            {
                platform = "YouTube";
                normalizedUrl = $"https://www.youtube.com/watch?v={videoId}";
                return true;
            }
        }

        if (host == "tiktok.com" || host.EndsWith(".tiktok.com", StringComparison.Ordinal))
        {
            platform = "TikTok";
            normalizedUrl = uri.ToString();
            return true;
        }

        return false;
    }

    private static string? ExtractYouTubeVideoId(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.Trim('/');

        if (host == "youtu.be")
        {
            var seg = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return IsValidYouTubeId(seg) ? seg : null;
        }

        if (!string.IsNullOrWhiteSpace(uri.Query))
        {
            var q = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var pair in q)
            {
                var idx = pair.IndexOf('=');
                if (idx <= 0)
                    continue;
                if (string.Equals(pair[..idx], "v", StringComparison.OrdinalIgnoreCase))
                {
                    var val = Uri.UnescapeDataString(pair[(idx + 1)..]).Trim();
                    if (IsValidYouTubeId(val))
                        return val;
                }
            }
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 &&
            parts[0].ToLowerInvariant() is "shorts" or "embed" or "live" or "v" &&
            IsValidYouTubeId(parts[1]))
        {
            return parts[1];
        }

        return null;
    }

    private static bool IsValidYouTubeId(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) && YouTubeVideoIdRegex().IsMatch(id.Trim());
    }

    public async Task<VideoMediaResultDto> FetchVideoMediaAsync(string rawUrl, CancellationToken ct = default)
    {
        if (!TryDetectVideoPlatform(rawUrl, out var platform, out var normalizedUrl))
        {
            return new VideoMediaResultDto
            {
                Ok = false,
                SourceUrl = rawUrl ?? string.Empty,
                Error = "Liên kết không phải video YouTube hoặc TikTok hợp lệ."
            };
        }

        if (platform == "YouTube")
        {
            var (ytTitle, ytAuthor) = await TryFetchOEmbedMetadataAsync(
                $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(normalizedUrl)}&format=json",
                TimeSpan.FromSeconds(6),
                ct);

            return new VideoMediaResultDto
            {
                Ok = true,
                Platform = "YouTube",
                SourceUrl = normalizedUrl,
                DirectFileUri = normalizedUrl,
                Title = ytTitle,
                Author = ytAuthor
            };
        }

        // TikTok: resolve short link (vt.tiktok.com / vm.tiktok.com) if applicable
        var resolvedUrl = normalizedUrl;
        if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var ttUri) &&
            (ttUri.Host.StartsWith("vt.", StringComparison.OrdinalIgnoreCase) ||
             ttUri.Host.StartsWith("vm.", StringComparison.OrdinalIgnoreCase)))
        {
            resolvedUrl = await ResolvePublicRedirectUrlAsync(normalizedUrl, ct) ?? normalizedUrl;
        }

        var tikTitle = string.Empty;
        var tikAuthor = string.Empty;
        var durationSec = 0;

        // Tier 1: TikWM public extractor (video <= 15MB, slideshow images, or audio fallback)
        try
        {
            using var tikCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tikCts.CancelAfter(TimeSpan.FromSeconds(14));

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.tikwm.com/api/")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("url", resolvedUrl)])
            };
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var resp = await client.SendAsync(req, tikCts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(tikCts.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var code = root.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.Number
                    ? cEl.GetInt32()
                    : -1;

                if (code == 0 && root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    if (dataEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                        tikTitle = (tEl.GetString() ?? string.Empty).Trim();

                    if (dataEl.TryGetProperty("duration", out var dEl) && dEl.ValueKind == JsonValueKind.Number)
                        durationSec = dEl.GetInt32();

                    if (dataEl.TryGetProperty("author", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
                    {
                        var nick = aEl.TryGetProperty("nickname", out var nEl) && nEl.ValueKind == JsonValueKind.String
                            ? nEl.GetString()?.Trim() ?? string.Empty
                            : string.Empty;
                        var uid = aEl.TryGetProperty("unique_id", out var uEl) && uEl.ValueKind == JsonValueKind.String
                            ? uEl.GetString()?.Trim() ?? string.Empty
                            : string.Empty;
                        tikAuthor = !string.IsNullOrWhiteSpace(nick) ? nick : uid;
                    }

                    // Slideshow carousel TikTok
                    if (dataEl.TryGetProperty("images", out var imgsEl) &&
                        imgsEl.ValueKind == JsonValueKind.Array &&
                        imgsEl.GetArrayLength() > 0)
                    {
                        var slides = new List<byte[]>();
                        foreach (var item in imgsEl.EnumerateArray())
                        {
                            if (slides.Count >= 5)
                                break;
                            if (item.ValueKind != JsonValueKind.String)
                                continue;
                            var imgUrl = NormalizeTikWmMediaUrl(item.GetString());
                            if (string.IsNullOrWhiteSpace(imgUrl))
                                continue;
                            var imgBytes = await TryDownloadCappedBytesAsync(imgUrl, MaxSlideImageBytes, ct);
                            if (imgBytes is { Length: > 1000 })
                                slides.Add(imgBytes);
                        }

                        if (slides.Count > 0)
                        {
                            return new VideoMediaResultDto
                            {
                                Ok = true,
                                Platform = "TikTok",
                                SourceUrl = resolvedUrl,
                                Title = tikTitle,
                                Author = tikAuthor,
                                DurationSeconds = durationSec,
                                SlideshowImages = slides
                            };
                        }
                    }

                    var reportedSize = dataEl.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number
                        ? sEl.GetInt64()
                        : 0;
                    var playUrl = dataEl.TryGetProperty("play", out var pEl) && pEl.ValueKind == JsonValueKind.String
                        ? NormalizeTikWmMediaUrl(pEl.GetString())
                        : null;
                    var wmPlayUrl = dataEl.TryGetProperty("wmplay", out var wpEl) && wpEl.ValueKind == JsonValueKind.String
                        ? NormalizeTikWmMediaUrl(wpEl.GetString())
                        : null;
                    var musicUrl = dataEl.TryGetProperty("music", out var mEl) && mEl.ValueKind == JsonValueKind.String
                        ? NormalizeTikWmMediaUrl(mEl.GetString())
                        : null;

                    if (!string.IsNullOrWhiteSpace(playUrl) &&
                        (reportedSize <= 0 || reportedSize <= MaxTikTokVideoBytes))
                    {
                        var videoBytes = await TryDownloadCappedBytesAsync(playUrl, MaxTikTokVideoBytes, ct);
                        if (videoBytes is { Length: > 10_000 })
                        {
                            return new VideoMediaResultDto
                            {
                                Ok = true,
                                Platform = "TikTok",
                                SourceUrl = resolvedUrl,
                                Title = tikTitle,
                                Author = tikAuthor,
                                DurationSeconds = durationSec,
                                MediaBytes = videoBytes,
                                MediaMimeType = "video/mp4"
                            };
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(wmPlayUrl))
                    {
                        var wmVideoBytes = await TryDownloadCappedBytesAsync(wmPlayUrl, MaxTikTokVideoBytes, ct);
                        if (wmVideoBytes is { Length: > 10_000 })
                        {
                            return new VideoMediaResultDto
                            {
                                Ok = true,
                                Platform = "TikTok",
                                SourceUrl = resolvedUrl,
                                Title = tikTitle,
                                Author = tikAuthor,
                                DurationSeconds = durationSec,
                                MediaBytes = wmVideoBytes,
                                MediaMimeType = "video/mp4"
                            };
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(musicUrl))
                    {
                        var audioBytes = await TryDownloadCappedBytesAsync(musicUrl, MaxTikTokAudioBytes, ct);
                        if (audioBytes is { Length: > 5_000 })
                        {
                            return new VideoMediaResultDto
                            {
                                Ok = true,
                                Platform = "TikTok",
                                SourceUrl = resolvedUrl,
                                Title = tikTitle,
                                Author = tikAuthor,
                                DurationSeconds = durationSec,
                                MediaBytes = audioBytes,
                                MediaMimeType = "audio/mpeg",
                                FallbackNote = "Clip vượt ngưỡng tải 15 MB hoặc luồng video bị giới hạn nên bot đã tách luồng âm thanh để nghe & tóm tắt."
                            };
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TikWM không tải được video cho {Url}, chuyển sang fallback oEmbed.", resolvedUrl);
        }

        // Tier 2: Official TikTok oEmbed + HTML meta fallback
        if (string.IsNullOrWhiteSpace(tikTitle))
        {
            var (oeTitle, oeAuthor) = await TryFetchOEmbedMetadataAsync(
                $"https://www.tiktok.com/oembed?url={Uri.EscapeDataString(resolvedUrl)}",
                TimeSpan.FromSeconds(8),
                ct);
            if (!string.IsNullOrWhiteSpace(oeTitle))
                tikTitle = oeTitle;
            if (string.IsNullOrWhiteSpace(tikAuthor) && !string.IsNullOrWhiteSpace(oeAuthor))
                tikAuthor = oeAuthor;
        }

        if (string.IsNullOrWhiteSpace(tikTitle))
        {
            tikTitle = await TryFetchHtmlMetaDescriptionAsync(resolvedUrl, ct);
        }

        if (!string.IsNullOrWhiteSpace(tikTitle))
        {
            return new VideoMediaResultDto
            {
                Ok = true,
                Platform = "TikTok",
                SourceUrl = resolvedUrl,
                Title = tikTitle,
                Author = tikAuthor,
                DurationSeconds = durationSec,
                MetadataOnlyFallback = true,
                FallbackNote = "Hiện cổng tải video TikTok đang tạm giới hạn hoặc video được bảo vệ nên bot tóm tắt theo tiêu đề/mô tả công khai."
            };
        }

        return new VideoMediaResultDto
        {
            Ok = false,
            Platform = "TikTok",
            SourceUrl = resolvedUrl,
            Error = "Không truy cập được video TikTok này (có thể video đặt chế độ riêng tư, đã bị xóa hoặc TikTok đang chặn tạm thời)."
        };
    }

    private static string? NormalizeTikWmMediaUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var clean = raw.Trim();
        if (clean.StartsWith("//", StringComparison.Ordinal))
            return "https:" + clean;
        if (clean.StartsWith('/'))
            return "https://www.tikwm.com" + clean;
        return clean;
    }

    private async Task<string?> ResolvePublicRedirectUrlAsync(string rawUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || await IsPrivateOrLocalHostAsync(uri.Host, ct))
            return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            if (uri.Host.Contains("tiktok", StringComparison.OrdinalIgnoreCase))
                req.Headers.TryAddWithoutValidation("Referer", "https://www.tiktok.com/");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri is null || await IsPrivateOrLocalHostAsync(finalUri.Host, ct))
                return null;
            return finalUri.ToString();
        }
        catch
        {
            return null;
        }
    }

    private async Task<(string Title, string Author)> TryFetchOEmbedMetadataAsync(
        string oembedUrl,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, oembedUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var resp = await client.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
                return (string.Empty, string.Empty);

            var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            var title = doc.RootElement.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? (tEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            var author = doc.RootElement.TryGetProperty("author_name", out var aEl) && aEl.ValueKind == JsonValueKind.String
                ? (aEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            return (title, author);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private async Task<byte[]?> TryDownloadCappedBytesAsync(string rawUrl, int maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            await IsPrivateOrLocalHostAsync(uri.Host, ct))
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(22));

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            if (uri.Host.Contains("tiktok", StringComparison.OrdinalIgnoreCase))
                req.Headers.TryAddWithoutValidation("Referer", "https://www.tiktok.com/");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var finalUri = resp.RequestMessage?.RequestUri ?? uri;
            if (!string.Equals(finalUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase) &&
                await IsPrivateOrLocalHostAsync(finalUri.Host, timeoutCts.Token))
            {
                return null;
            }

            if (!resp.IsSuccessStatusCode)
                return null;

            if (resp.Content.Headers.ContentLength is > 0 && resp.Content.Headers.ContentLength.Value > maxBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var ms = new MemoryStream();
            var buffer = new byte[32768];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, timeoutCts.Token)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return null;
                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string> TryFetchHtmlMetaDescriptionAsync(string rawUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || await IsPrivateOrLocalHostAsync(uri.Host, ct))
            return string.Empty;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

            var client = _httpClientFactory.CreateClient("WebReaderClient");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
                return string.Empty;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            var total = 0;
            int read;
            const int maxMetaBytes = 256 * 1024;
            while ((read = await stream.ReadAsync(buffer, timeoutCts.Token)) > 0)
            {
                var toCopy = Math.Min(read, maxMetaBytes - total);
                if (toCopy > 0)
                {
                    ms.Write(buffer, 0, toCopy);
                    total += toCopy;
                }
                if (total >= maxMetaBytes)
                    break;
            }

            var html = Encoding.UTF8.GetString(ms.ToArray());
            var ogMatch = OgDescriptionRegex().Match(html);
            if (ogMatch.Success)
            {
                var og = CollapseWhitespace(WebUtility.HtmlDecode(ogMatch.Groups[1].Value));
                if (!string.IsNullOrWhiteSpace(og))
                    return og;
            }

            var descMatch = MetaDescriptionRegex().Match(html);
            if (descMatch.Success)
            {
                var desc = CollapseWhitespace(WebUtility.HtmlDecode(descMatch.Groups[1].Value));
                if (!string.IsNullOrWhiteSpace(desc))
                    return desc;
            }

            var titleMatch = HtmlTitleRegex().Match(html);
            if (titleMatch.Success)
            {
                var title = CollapseWhitespace(WebUtility.HtmlDecode(HtmlTagRegex().Replace(titleMatch.Groups[1].Value, " ")));
                if (!string.IsNullOrWhiteSpace(title) && !title.Equals("TikTok", StringComparison.OrdinalIgnoreCase))
                    return title;
            }

            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string CleanHtmlToText(string html)
    {
        var stripped = HtmlNoiseBlockRegex().Replace(html, " ");
        stripped = HtmlBlockTagRegex().Replace(stripped, "\n");
        stripped = HtmlTagRegex().Replace(stripped, " ");
        stripped = WebUtility.HtmlDecode(stripped);
        return CollapseWhitespace(stripped);
    }

    private static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var normalized = input.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = HorizontalSpacesRegex().Replace(normalized, " ");
        normalized = ExcessNewlinesRegex().Replace(normalized, "\n\n");
        return normalized.Trim();
    }

    [GeneratedRegex(@"<title[^>]*>([\s\S]*?)</title>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"<(script|style|noscript|svg|nav|footer|header)[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlNoiseBlockRegex();

    [GeneratedRegex(@"</?(?:p|div|li|br|h[1-6]|tr|section|article)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[ \t\u00A0]{2,}")]
    private static partial Regex HorizontalSpacesRegex();

    [GeneratedRegex(@"\n[ \t]*\n(?:\s*\n)+")]
    private static partial Regex ExcessNewlinesRegex();

    [GeneratedRegex(@"class=""result__a""[^>]*href=""(?<href>[^""]+)""[^>]*>(?<title>[\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgResultLinkRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeVideoIdRegex();

    [GeneratedRegex(@"<meta[^>]+(?:property|name)=[""']og:description[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex OgDescriptionRegex();

    [GeneratedRegex(@"<meta[^>]+name=[""']description[""'][^>]+content=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex MetaDescriptionRegex();

    [GeneratedRegex(@"class=""result__snippet""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgResultSnippetRegex();
}
