using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

[BsonIgnoreExtraElements]
public class ChatSessionModel
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string ChatId { get; set; } = string.Empty;

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public List<ChatSessionTurn> Turns { get; set; } = [];

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
