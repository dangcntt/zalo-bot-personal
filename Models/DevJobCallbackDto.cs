namespace ZaloBotHSCB.Models;

public class DevJobCallbackDto
{
    public string JobCode { get; set; } = string.Empty;

    public bool Ok { get; set; }

    public string? BranchName { get; set; }

    public int? PullRequestNumber { get; set; }

    public string? PullRequestUrl { get; set; }

    public string? CompareUrl { get; set; }

    public string? Summary { get; set; }

    public List<string>? ChangedFiles { get; set; }

    public string? BuildOutput { get; set; }

    public string? Error { get; set; }
}
