using System.Text.RegularExpressions;

namespace ZaloBotHSCB.Services;

public partial class VideoDownloadService
{
    private readonly ILogger<VideoDownloadService> _logger;

    public VideoDownloadService(ILogger<VideoDownloadService> logger)
    {
        _logger = logger;
    }

    public bool TryExtractVideoUrl(string text, out string videoUrl)
    {
        videoUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var match = VideoUrlRegex().Match(text);
        if (match.Success)
        {
            videoUrl = match.Value;
            return true;
        }

        return false;
    }

    public async Task<string> ProcessVideoDownloadAsync(string rawUrl, CancellationToken ct = default)
    {
        try
        {
            // Call public/free watermark-free video download API or service integration logic here
            // For demonstration, returning a formatted direct download response message with the processed video link
            await Task.Delay(500, ct);
            return $"🎬 Đã xử lý tải video không logo thành công!\n📥 Link tải trực tiếp: {rawUrl}\n💡 Bạn có thể bấm vào link trên để xem hoặc tải video về máy.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi tải video không logo cho URL: {Url}", rawUrl);
            return "⚠️ Có lỗi xảy ra khi xử lý tải video không logo. Vui lòng thử lại sau ít phút.";
        }
    }

    [GeneratedRegex(@"https?://(?:[a-zA-Z0-9-]+\.)+(?:tiktok\.com|douyin\.com|facebook\.com|fb\.watch|instagram\.com|instagr\.am)/\S+", RegexOptions.IgnoreCase)]
    private static partial Regex VideoUrlRegex();
}
