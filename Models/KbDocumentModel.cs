using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ZaloBotHSCB.Models;

public class KbDocumentModel
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    public string FileName { get; set; } = string.Empty;

    public string FileType { get; set; } = string.Empty;

    public long FileSize { get; set; }

    public int ChunkCount { get; set; }

    public string Source { get; set; } = "Upload";

    public string ContentHash { get; set; } = string.Empty;

    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}
