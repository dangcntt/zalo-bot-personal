using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

[BsonIgnoreExtraElements]
public class DevJobModel
{
    public const string StatusProposed = "Proposed";
    public const string StatusRunning = "Running";
    public const string StatusReadyForReview = "ReadyForReview";
    public const string StatusMerged = "Merged";
    public const string StatusFailed = "Failed";
    public const string StatusCancelled = "Cancelled";
    public const string StatusRejected = "Rejected";

    public const string SourceProposal = "Proposal";
    public const string SourceOwnerDirect = "OwnerDirect";

    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string JobCode { get; set; } = string.Empty;

    public string Status { get; set; } = StatusProposed;

    public string Source { get; set; } = SourceProposal;

    public string ProposerId { get; set; } = string.Empty;

    public string ProposerName { get; set; } = string.Empty;

    public string ProposerChatId { get; set; } = string.Empty;

    public bool ProposerIsGroup { get; set; }

    public string Prompt { get; set; } = string.Empty;

    public List<string> RevisionNotes { get; set; } = [];

    public string RepoSlug { get; set; } = string.Empty;

    public string BranchName { get; set; } = string.Empty;

    public int? PullRequestNumber { get; set; }

    public string PullRequestUrl { get; set; } = string.Empty;

    public string CompareUrl { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public List<string> ChangedFiles { get; set; } = [];

    public string BuildOutput { get; set; } = string.Empty;

    public string LastError { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
