using MongoDB.Driver;
using ZaloBotHSCB.Models;

namespace ZaloBotHSCB.Services;

public class D103Service
{
    private readonly BotMongoContext _db;
    private readonly GitHubDevAgentService _githubDev;
    private readonly ILogger<D103Service> _logger;

    public D103Service(
        BotMongoContext db,
        GitHubDevAgentService githubDev,
        ILogger<D103Service> logger)
    {
        _db = db;
        _githubDev = githubDev;
        _logger = logger;
    }

    public async Task<string> ProcessCommandAsync(string input, ZaloIncomingMessageDto incoming, CancellationToken ct = default)
    {
        _logger.LogInformation("Xử lý lệnh D103 tự xây từ ChatId={ChatId}, SenderId={SenderId}", incoming.ChatId, incoming.SenderId);

        var argument = input.Length > 5 ? input[5..].Trim() : string.Empty;
        var config = await _db.GetOrSeedConfigAsync(ct);

        if (string.IsNullOrWhiteSpace(argument))
        {
            var existingJob = await _db.FindDevJobByCodeAsync("D103", ct);
            if (existingJob is not null)
            {
                return $"""
                🤖 [D103 - TỰ XÂY TÍNH NĂNG]
                📌 Mã Job: #{existingJob.JobCode}
                📊 Trạng thái: {existingJob.Status}
                🌿 Branch: {existingJob.BranchName}
                📝 Yêu cầu: {existingJob.Prompt}
                {(string.IsNullOrWhiteSpace(existingJob.PullRequestUrl) ? "" : $"🔗 PR: {existingJob.PullRequestUrl}")}
                """.Trim();
            }

            return "🛠️ [D103 - TỰ XÂY TÍNH NĂNG]\nCú pháp: /d103 <mô tả tính năng tự xây>\nVí dụ: /d103 Thêm module tự kiểm tra sức khỏe hệ thống và tối ưu bộ nhớ.";
        }

        var repoSlug = GitHubDevAgentService.NormalizeRepoSlug(config.GitHubRepo);
        if (string.IsNullOrWhiteSpace(repoSlug))
            repoSlug = "dangcntt/zalo-bot-personal";

        var job = await _db.FindDevJobByCodeAsync("D103", ct);
        if (job is null)
        {
            job = new DevJobModel
            {
                JobCode = "D103",
                Status = DevJobModel.StatusRunning,
                Source = DevJobModel.SourceOwnerDirect,
                ProposerId = incoming.SenderId,
                ProposerName = string.IsNullOrWhiteSpace(incoming.SenderName) ? "Admin" : incoming.SenderName,
                ProposerChatId = incoming.ChatId,
                ProposerIsGroup = incoming.ChatType.Equals("GROUP", StringComparison.OrdinalIgnoreCase),
                Prompt = argument,
                RepoSlug = repoSlug,
                BranchName = "bot/d103-self-build",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };
            await _db.DevJobs.InsertOneAsync(job, cancellationToken: ct);
        }
        else
        {
            job.Prompt = argument;
            job.Status = DevJobModel.StatusRunning;
            job.UpdatedAtUtc = DateTime.UtcNow;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
        }

        var (ok, msg) = await _githubDev.DispatchWorkflowAsync(config, job, "code", ct);
        if (!ok)
        {
            job.Status = DevJobModel.StatusProposed;
            job.LastError = msg;
            await _db.DevJobs.ReplaceOneAsync(x => x.Id == job.Id, job, cancellationToken: ct);
            return $"⚠️ Đã ghi nhận Job D103 nhưng chưa kích hoạt được GitHub Actions: {msg}";
        }

        return $"""
        🚀 [D103 - TỰ XÂY ĐÃ KÍCH HOẠT]
        📌 Mã Job: #D103
        📝 Yêu cầu: {argument}
        🌿 Nhánh: {job.BranchName}
        ⚡ Trạng thái: Đã gửi tín hiệu tới máy ảo tự động viết code!
        """.Trim();
    }
}
