namespace ZaloBotHSCB.Models;

public class VideoMediaResultDto
{
    public bool Ok { get; set; }

    public string Platform { get; set; } = string.Empty;

    public string SourceUrl { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    public int DurationSeconds { get; set; }

    public string? DirectFileUri { get; set; }

    public byte[]? MediaBytes { get; set; }

    public string? MediaMimeType { get; set; }

    public List<byte[]> SlideshowImages { get; set; } = [];

    public bool MetadataOnlyFallback { get; set; }

    public string? FallbackNote { get; set; }

    public string? Error { get; set; }
}
