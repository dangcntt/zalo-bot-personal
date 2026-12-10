namespace ZaloBotHSCB.Models;

public class ReplyTicketRequestDto
{
    public string TicketCode { get; set; } = string.Empty;

    public string ReplyText { get; set; } = string.Empty;

    public bool LearnToKb { get; set; }

    public string? Token { get; set; }
}
