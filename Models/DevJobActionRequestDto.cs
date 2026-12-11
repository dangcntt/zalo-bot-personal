namespace ZaloBotHSCB.Models;

public class DevJobActionRequestDto
{
    public string? JobCode { get; set; }

    public string Action { get; set; } = string.Empty;

    public string? Note { get; set; }
}
