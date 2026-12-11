using System.Net;
using System.Text;
using System.Text.Json;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class GitHubDevAgentService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GitHubDevAgentService> _logger;

    public GitHubDevAgentService(IHttpClientFactory httpClientFactory, ILogger<GitHubDevAgentService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public static string NormalizeRepoSlug(string? repoSlug)
    {
        var raw = (repoSlug ?? string.Empty).Trim();
        if (raw.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            raw = raw["https://github.com/".Length..];
        if (raw.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^4];
        return raw.Trim('/');
    }

    public async Task<(bool Ok, string Message)> DispatchWorkflowAsync(
        BotConfigModel config,
        DevJobModel job,
        string mode,
        CancellationToken ct = default)
    {
        var token = config.GitHubToken?.Trim() ?? string.Empty;
        var repo = NormalizeRepoSlug(string.IsNullOrWhiteSpace(job.RepoSlug) ? config.GitHubRepo : job.RepoSlug);

        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, "Chưa gắn GitHub Token trong phần Cấu hình -> GitHub Cloud Dev Agent.");
        }

        if (!repo.Contains('/', StringComparison.Ordinal))
        {
            return (false, "Tên Repo GitHub không hợp lệ (cần dạng owner/repo, ví dụ: dangcntt/zalo-bot-personal).");
        }

        var fullPrompt = BuildCompositePrompt(job);
        var callbackUrl = string.IsNullOrWhiteSpace(config.PublicBaseUrl)
            ? string.Empty
            : $"{config.PublicBaseUrl.Trim().TrimEnd('/')}/api/bot/dev-jobs/callback";

        var payload = new
        {
            @ref = "main",
            inputs = new
            {
                job_code = job.JobCode,
                branch_name = job.BranchName,
                mode = string.IsNullOrWhiteSpace(mode) ? "code" : mode.Trim(),
                prompt = fullPrompt,
                callback_url = callbackUrl
            }
        };

        try
        {
            var client = _httpClientFactory.CreateClient("GitHubClient");
            var url = $"https://api.github.com/repos/{repo}/actions/workflows/ai-dev-agent.yml/dispatches";
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Add("Authorization", $"Bearer {token}");

            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                return (true, $"Đã kích hoạt máy ảo GitHub Actions chạy job {job.JobCode} trên nhánh {job.BranchName}.");
            }

            var errBody = await resp.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("GitHub workflow_dispatch lỗi HTTP {Status}: {Body}", (int)resp.StatusCode, errBody);
            return (false, $"GitHub từ chối kích hoạt workflow (HTTP {(int)resp.StatusCode}): {ExtractGitHubError(errBody)}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi gọi GitHub Actions API cho job {JobCode}", job.JobCode);
            return (false, $"Lỗi kết nối GitHub API: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message, int? PrNumber, string? PrUrl)> MergePullRequestAsync(
        BotConfigModel config,
        DevJobModel job,
        CancellationToken ct = default)
    {
        var token = config.GitHubToken?.Trim() ?? string.Empty;
        var repo = NormalizeRepoSlug(string.IsNullOrWhiteSpace(job.RepoSlug) ? config.GitHubRepo : job.RepoSlug);
        if (string.IsNullOrWhiteSpace(token) || !repo.Contains('/', StringComparison.Ordinal))
            return (false, "Thiếu GitHub Token hoặc Repo hợp lệ trong Cấu hình.", null, null);

        var prNumber = job.PullRequestNumber;
        var prUrl = job.PullRequestUrl;
        if (prNumber is null)
        {
            var (_, foundNum, foundUrl) = await SyncOpenPullRequestAsync(config, job, ct);
            prNumber = foundNum;
            if (!string.IsNullOrWhiteSpace(foundUrl))
                prUrl = foundUrl;
        }

        if (prNumber is null)
        {
            return (false, $"Chưa tìm thấy Pull Request đang mở cho nhánh {job.BranchName} (có thể máy ảo đang build hoặc đã lỗi).", null, null);
        }

        try
        {
            var client = _httpClientFactory.CreateClient("GitHubClient");
            var mergeUrl = $"https://api.github.com/repos/{repo}/pulls/{prNumber.Value}/merge";
            var payload = new
            {
                commit_title = $"feat({job.JobCode}): merge AI dev branch",
                merge_method = "squash"
            };

            using var req = new HttpRequestMessage(HttpMethod.Put, mergeUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Add("Authorization", $"Bearer {token}");

            using var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"Merge PR #{prNumber.Value} thất bại (HTTP {(int)resp.StatusCode}): {ExtractGitHubError(body)}", prNumber, prUrl);
            }

            // Best-effort cleanup of merged branch
            await DeleteBranchBestEffortAsync(client, token, repo, job.BranchName, ct);

            return (true, $"Đã merge PR #{prNumber.Value} ({job.BranchName} → main) thành công! Render sẽ tự deploy trong ~90 giây.", prNumber, prUrl);
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi khi merge PR #{prNumber.Value}: {ex.Message}", prNumber, prUrl);
        }
    }

    public async Task<(bool Ok, string Message)> CancelPullRequestAndBranchAsync(
        BotConfigModel config,
        DevJobModel job,
        CancellationToken ct = default)
    {
        var token = config.GitHubToken?.Trim() ?? string.Empty;
        var repo = NormalizeRepoSlug(string.IsNullOrWhiteSpace(job.RepoSlug) ? config.GitHubRepo : job.RepoSlug);
        if (string.IsNullOrWhiteSpace(token) || !repo.Contains('/', StringComparison.Ordinal))
            return (true, "Đã đánh dấu hủy job cục bộ (chưa có GitHub Token để xóa nhánh từ xa).");

        try
        {
            var client = _httpClientFactory.CreateClient("GitHubClient");
            var prNumber = job.PullRequestNumber;
            if (prNumber is null)
            {
                var (_, foundNum, _) = await SyncOpenPullRequestAsync(config, job, ct);
                prNumber = foundNum;
            }

            if (prNumber.HasValue)
            {
                var closeUrl = $"https://api.github.com/repos/{repo}/pulls/{prNumber.Value}";
                using var closeReq = new HttpRequestMessage(HttpMethod.Patch, closeUrl)
                {
                    Content = new StringContent("{\"state\":\"closed\"}", Encoding.UTF8, "application/json")
                };
                closeReq.Headers.Add("Authorization", $"Bearer {token}");
                await client.SendAsync(closeReq, ct);
            }

            await DeleteBranchBestEffortAsync(client, token, repo, job.BranchName, ct);
            return (true, $"Đã đóng PR và dọn sạch nhánh nháp {job.BranchName}.");
        }
        catch (Exception ex)
        {
            return (false, $"Lỗi khi dọn nhánh GitHub: {ex.Message}");
        }
    }

    public async Task<(bool Found, int? PrNumber, string? PrUrl)> SyncOpenPullRequestAsync(
        BotConfigModel config,
        DevJobModel job,
        CancellationToken ct = default)
    {
        var token = config.GitHubToken?.Trim() ?? string.Empty;
        var repo = NormalizeRepoSlug(string.IsNullOrWhiteSpace(job.RepoSlug) ? config.GitHubRepo : job.RepoSlug);
        if (string.IsNullOrWhiteSpace(token) || !repo.Contains('/', StringComparison.Ordinal) || string.IsNullOrWhiteSpace(job.BranchName))
            return (false, null, null);

        try
        {
            var owner = repo.Split('/')[0];
            var client = _httpClientFactory.CreateClient("GitHubClient");
            var url = $"https://api.github.com/repos/{repo}/pulls?state=open&head={Uri.EscapeDataString($"{owner}:{job.BranchName}")}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Authorization", $"Bearer {token}");

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, null);

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return (false, null, null);

            var first = doc.RootElement[0];
            var num = first.TryGetProperty("number", out var nEl) && nEl.TryGetInt32(out var nVal) ? nVal : (int?)null;
            var htmlUrl = first.TryGetProperty("html_url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                ? uEl.GetString()
                : null;
            return (num.HasValue, num, htmlUrl);
        }
        catch
        {
            return (false, null, null);
        }
    }

    private static async Task DeleteBranchBestEffortAsync(
        HttpClient client,
        string token,
        string repo,
        string branchName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return;

        try
        {
            var refUrl = $"https://api.github.com/repos/{repo}/git/refs/heads/{branchName}";
            using var delReq = new HttpRequestMessage(HttpMethod.Delete, refUrl);
            delReq.Headers.Add("Authorization", $"Bearer {token}");
            using var resp = await client.SendAsync(delReq, ct);
            _ = resp.StatusCode == HttpStatusCode.NoContent;
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    private static string BuildCompositePrompt(DevJobModel job)
    {
        var sb = new StringBuilder();
        sb.Append(job.Prompt?.Trim() ?? string.Empty);

        if (job.RevisionNotes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("CÁC YÊU CẦU CHỈNH SỬA BỔ SUNG TỪ CHỦ NHÂN:");
            for (var i = 0; i < job.RevisionNotes.Count; i++)
            {
                sb.AppendLine($"{i + 1}. {job.RevisionNotes[i]}");
            }
        }

        var combined = sb.ToString().Trim();
        return combined.Length <= 3500 ? combined : combined[..3497] + "...";
    }

    private static string ExtractGitHubError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "Không có chi tiết";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                return mEl.GetString() ?? body;
        }
        catch
        {
            // ignore parse error
        }

        return body.Length <= 220 ? body : body[..217] + "...";
    }
}
