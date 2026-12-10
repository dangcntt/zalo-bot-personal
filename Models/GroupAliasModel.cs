using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class GroupAliasModel
{
    [BsonId]
    public string GroupId { get; set; } = string.Empty;

    public string GroupName { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
