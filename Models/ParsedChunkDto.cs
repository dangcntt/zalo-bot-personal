namespace ZaloBotHSCB.Models;

public class ParsedChunkDto
{
    public string SectionTitle { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public List<GuideImageDto> Images { get; set; } = [];
}
