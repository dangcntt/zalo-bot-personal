using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ZaloBotHSCB.Services;

public partial class WebPageReaderService
{
    private const int MaxHtmlBytes = 1536 * 1024; // 1.5 MB
    private const int MaxCleanTextChars = 8000;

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

    [GeneratedRegex(@"class=""result__snippet""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex DdgResultSnippetRegex();
}
