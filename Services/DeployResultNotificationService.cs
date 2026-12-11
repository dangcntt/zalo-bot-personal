using System.Text;
using System.Text.RegularExpressions;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class DeployResultNotificationService
{
    public string BuildSuccessMessage(DevJobModel job, BotConfigModel config)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"✅ Đã duyệt & deploy thành công Job #{job.JobCode}!");
        sb.AppendLine($"📝 Yêu cầu: {job.Prompt}");

        var baseUrl = (config.PublicBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        var hasUrl = !string.IsNullOrWhiteSpace(baseUrl);

        // Detect path like /api/something or /new-page
        var pathMatch = Regex.Match(job.Prompt ?? "", @"(/[a-zA-Z0-9\-_/]+)");
        var isWeb = (job.Prompt ?? "").Contains("web", StringComparison.OrdinalIgnoreCase) || 
                    (job.Prompt ?? "").Contains("giao diện", StringComparison.OrdinalIgnoreCase);

        if (hasUrl)
        {
            if (pathMatch.Success)
            {
                sb.AppendLine($"🔗 Đường dẫn mới: {baseUrl}{pathMatch.Value}");
            }
            else if (isWeb)
            {
                sb.AppendLine($"🔗 Truy cập tại: {baseUrl}");
            }
        }

        if (!string.IsNullOrWhiteSpace(job.Summary))
        {
            sb.AppendLine($"\n📖 Hướng dẫn sử dụng:\n{job.Summary}");
        }
        else
        {
            sb.AppendLine("\n💡 Hướng dẫn: Tính năng đã được tích hợp vào hệ thống, bạn có thể kiểm tra ngay.");
        }

        if (job.PullRequestNumber.HasValue)
        {
            sb.AppendLine($"\n📦 PR: #{job.PullRequestNumber} (Merged)");
        }

        return sb.ToString().Trim();
    }
}