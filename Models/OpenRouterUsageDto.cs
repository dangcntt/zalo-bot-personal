namespace ZaloBotHSCB.Models;

public class OpenRouterUsageDto
{
    public bool Available { get; set; }

    public int DailyUsed { get; set; }

    public int DailyLimit { get; set; }

    public int DailyRemaining { get; set; }

    public double LimitUsd { get; set; }

    public string? ExpiresAt { get; set; }

    public string? Error { get; set; }
}
