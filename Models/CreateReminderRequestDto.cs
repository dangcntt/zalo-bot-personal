namespace ZaloBotHSCB.Models;

public class CreateReminderRequestDto
{
    public string ChatId { get; set; } = string.Empty;

    public string ChatType { get; set; } = "PRIVATE";

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string RemindAtIso { get; set; } = string.Empty;

    public string RepeatRule { get; set; } = "None";
}
