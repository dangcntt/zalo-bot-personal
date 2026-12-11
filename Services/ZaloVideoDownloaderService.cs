using System.Text.Json;
using System.Text.RegularExpressions;

namespace ZaloBotHSCB.Services;

public class ZaloVideoDownloaderService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ZaloVideoDownloaderService> _logger;

    public ZaloVideoDownloaderService(IHttpClientFactory httpClientFactory, ILogger<ZaloVideoDownloaderService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<(bool Success, string? DownloadUrl, string? Title, string? Error)> GetNoWatermarkVideoAsync(string text, CancellationToken ct = default)
    {
        var match = Regex.Match(text, @"(https?:\/\/(?:www\.|vm\.|vt\.)?tiktok\.com\/[^\s]+|https?:\/\/(?:www\.)?douyin\.com\/[^\s]+)", RegexOptions.IgnoreCase);
        if (!match.Success) return (false, null, null, null);

        var videoUrl = match.Value;
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);

            // Sử dụng API TikWM (miễn phí, không cần key cho mức độ thấp)
            var requestUrl = $"https://www.tikwm.com/api/?url={Uri.EscapeDataString(videoUrl)}";
            var response = await client.GetAsync(requestUrl, ct);
            if (!response.IsSuccessStatusCode) return (false, null, null, "Không thể kết nối dịch vụ tải video.");

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("code", out var code) && code.GetInt32() == 0 && root.TryGetProperty("data", out var data))
            {
                var playUrl = data.TryGetProperty("play", out var p) ? p.GetString() : null;
                var title = data.TryGetProperty("title", out var t) ? t.GetString() : "Video";
                
                if (!string.IsNullOrEmpty(playUrl))
                {
                    // TikWM play URL sometimes needs prefix
                    if (playUrl.StartsWith("/")) playUrl = "https://www.tikwm.com" + playUrl;
                    return (true, playUrl, title, null);
                }
            }

            return (false, null, null, "Không tìm thấy link video không logo cho URL này.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi khi lấy link video không logo từ {Url}", videoUrl);
            return (false, null, null, "Đã xảy ra lỗi khi xử lý video.");
        }
    }
}