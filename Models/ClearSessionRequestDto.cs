namespace ZaloBotHSCB.Models;

public class ClearSessionRequestDto
{
    public string? ChatId { get; set; }

    public string? SenderId { get; set; }

    public bool ClearAll { get; set; }
}
