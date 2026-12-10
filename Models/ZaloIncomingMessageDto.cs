namespace ZaloBotHSCB.Models;

public class ZaloIncomingMessageDto
{
    public string EventName { get; set; } = string.Empty;

    public string MessageId { get; set; } = string.Empty;

    public long TimestampMs { get; set; }

    public string Text { get; set; } = string.Empty;

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public bool SenderIsBot { get; set; }

    public string ChatId { get; set; } = string.Empty;

    public string ChatType { get; set; } = "PRIVATE";

    public string ChatTitle { get; set; } = string.Empty;

    public string PhotoUrl { get; set; } = string.Empty;

    public string Caption { get; set; } = string.Empty;

    public string FileUrl { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;
}
