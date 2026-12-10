namespace ZaloBotHSCB.Models;

public class DbCollectionStatDto
{
    public string Name { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public long DocumentCount { get; set; }

    public long DataSizeBytes { get; set; }

    public long StorageSizeBytes { get; set; }

    public long IndexSizeBytes { get; set; }

    public long TotalUsedBytes => StorageSizeBytes + IndexSizeBytes;
}
