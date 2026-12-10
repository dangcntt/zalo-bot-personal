namespace ZaloBotHSCB.Models;

public class AiReplyResultDto
{
    public string Reply { get; set; } = string.Empty;

    public List<string> MatchedSources { get; set; } = [];

    public List<GuideImageDto> Images { get; set; } = [];

    public bool UsedAi { get; set; }

    public string AiProvider { get; set; } = "Fallback-0d";

    public bool NeedsAdminEscalation { get; set; }

    public string? EscalationReason { get; set; }

    public string? ErrorDetail { get; set; }
}
