using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

[BsonIgnoreExtraElements]
public class ChatSessionTurn
{
    public string User { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
