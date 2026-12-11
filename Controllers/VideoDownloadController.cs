using Microsoft.AspNetCore.Mvc;
using ZaloBotHSCB.Services;

namespace ZaloBotHSCB.Controllers;

[ApiController]
[Route("api/video")]
public class VideoDownloadController : ControllerBase
{
    private readonly VideoDownloadService _videoService;

    public VideoDownloadController(VideoDownloadService videoService)
    {
        _videoService = videoService;
    }

    [HttpGet("download/{token}")]
    public IActionResult DownloadVideo(string token)
    {
        if (!_videoService.TryGetCachedVideo(token, out var entry) || entry is null)
        {
            return Content("⚠️ Link video đã hết hạn (chỉ có hiệu lực trong 30 phút) hoặc không tồn tại. Vui lòng sử dụng lệnh /taivideo để tạo link mới.", "text/plain; charset=utf-8");
        }

        if (!System.IO.File.Exists(entry.FilePath))
        {
            return Content("⚠️ File video tạm thời không còn tồn tại trên máy chủ.", "text/plain; charset=utf-8");
        }

        Response.Headers.Append("Content-Disposition", $"inline; filename=\"{entry.FileName}\"");
        return PhysicalFile(entry.FilePath, entry.ContentType, enableRangeProcessing: true);
    }
}
