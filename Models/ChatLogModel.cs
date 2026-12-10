using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class ChatLogModel
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string MessageId { get; set; } = string.Empty;

    public string ChatId { get; set; } = string.Empty;

    public string ChatType { get; set; } = "PRIVATE";

    public string SenderId { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;

    public string Question { get; set; } = string.Empty;

    public string Reply { get; set; } = string.Empty;

    public List<string> MatchedSources { get; set; } = [];

    public List<string> SentImages { get; set; } = [];

    public bool UsedAi { get; set; }

    public string AiProvider { get; set; } = "Fallback-0d";

    public bool EscalatedToAdmin { get; set; }

    public string? EscalationReason { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
