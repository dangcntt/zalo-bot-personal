using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class MonthlyQuotaModel
{
    public const int BasicMessageLimit = 3000;
    public const int BasicUserLimit = 50;
    public const int BasicGroupLimit = 3;

    [BsonId]
    public string MonthKey { get; set; } = string.Empty;

    public int MessagesSent { get; set; }

    public int PhotosSent { get; set; }

    public List<string> UniqueUserIds { get; set; } = [];

    public List<string> UniqueGroupIds { get; set; } = [];

    public bool Warned80 { get; set; }

    public bool Warned95 { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
