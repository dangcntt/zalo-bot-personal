namespace ZaloBotHSCB.Models;

public class ZaloBotInfoDto
{
    public bool Ok { get; set; }

    public string BotId { get; set; } = string.Empty;

    public string BotName { get; set; } = string.Empty;

    public string AccountType { get; set; } = string.Empty;

    public bool CanJoinGroups { get; set; }

    public string? ErrorMessage { get; set; }
}
