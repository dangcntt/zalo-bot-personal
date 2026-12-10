using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class KbChunkModel
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string DocumentId { get; set; } = string.Empty;

    public string DocumentName { get; set; } = string.Empty;

    public string SectionTitle { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string NormalizedSearchText { get; set; } = string.Empty;

    public int ChunkIndex { get; set; }

    public List<GuideImageDto> Images { get; set; } = [];

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
