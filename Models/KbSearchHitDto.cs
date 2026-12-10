namespace ZaloBotHSCB.Models;

public class KbSearchHitDto
{
    public KbChunkModel Chunk { get; set; } = new();

    public double Score { get; set; }
}
