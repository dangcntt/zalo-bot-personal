namespace ZaloBotHSCB.Models;

public class TestChatRequestDto
{
    public string Question { get; set; } = string.Empty;

    public string? ChatId { get; set; }

    public string? SenderName { get; set; }

    public string? SenderId { get; set; }

    public bool IsGroupChat { get; set; }
}
