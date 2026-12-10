using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class SupportTicketModel
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string TicketCode { get; set; } = string.Empty;

    public string TargetChatId { get; set; } = string.Empty;

    public string TargetChatType { get; set; } = "GROUP";

    public string GroupName { get; set; } = string.Empty;

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public string Question { get; set; } = string.Empty;

    public string EscalationReason { get; set; } = string.Empty;

    public string Status { get; set; } = "Pending";

    public string AdminReply { get; set; } = string.Empty;

    public string ReplyToken { get; set; } = string.Empty;

    public bool LearnedToKb { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? RepliedAt { get; set; }
}
