namespace ZaloBotHSCB.Models;

public class BotConfigUpdateDto
{
    public string? BotToken { get; set; }

    public string? GeminiApiKey { get; set; }

    public bool ClearGeminiApiKey { get; set; }

    public string? GeminiModel { get; set; }

    public string? OpenRouterApiKey { get; set; }

    public bool ClearOpenRouterApiKey { get; set; }

    public string? OpenRouterModel { get; set; }

    public string? AiPrimaryProvider { get; set; }

    public bool? EnableWebSearch { get; set; }

    public string? SystemPrompt { get; set; }

    public string? WelcomeMessage { get; set; }

    public string? FallbackMessage { get; set; }

    public bool? EnablePolling { get; set; }

    public string? WebhookSecretToken { get; set; }

    public string? PublicBaseUrl { get; set; }

    public bool? EnableSendPhotos { get; set; }

    public string? AdminZaloChatId { get; set; }

    public string? OwnerName { get; set; }

    public bool? EnableAdminEscalation { get; set; }

    public string? BotMode { get; set; }

    public string? AllowedChatIds { get; set; }

    public bool? AutoQuotaSaver { get; set; }

    public string? GitHubToken { get; set; }

    public bool ClearGitHubToken { get; set; }

    public string? GitHubRepo { get; set; }

    public string? ThatimApiKey { get; set; }

    public bool ClearThatimApiKey { get; set; }
}
