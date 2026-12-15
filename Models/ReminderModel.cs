using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

[BsonIgnoreExtraElements]
public class ReminderModel
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string ReminderCode { get; set; } = string.Empty;

    public string ChatId { get; set; } = string.Empty;

    public string ChatType { get; set; } = "PRIVATE";

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public DateTime RemindAtUtc { get; set; }

    public string Status { get; set; } = "Pending"; // Pending | Sent | Cancelled

    public string RepeatRule { get; set; } = "None"; // None | Daily | Weekly | Monthly

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? SentAt { get; set; }
}
