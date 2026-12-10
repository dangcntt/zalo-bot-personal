namespace ZaloBotHSCB.Models;

public class DbStatsDto
{
    public const long FreeM0LimitBytes = 512L * 1024 * 1024; // 512 MB MongoDB Atlas Free M0

    public string DatabaseName { get; set; } = string.Empty;

    public long DataSizeBytes { get; set; }

    public long StorageSizeBytes { get; set; }

    public long IndexSizeBytes { get; set; }

    public long TotalUsedBytes { get; set; }

    public long QuotaLimitBytes { get; set; } = FreeM0LimitBytes;

    public double PercentUsed { get; set; }

    public string StatusLevel { get; set; } = "ok"; // ok | warning | danger

    public long TotalDocuments { get; set; }

    public List<DbCollectionStatDto> Collections { get; set; } = [];

    public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;
}
