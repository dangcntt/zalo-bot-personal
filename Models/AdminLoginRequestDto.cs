namespace ZaloBotHSCB.Models;

public class AdminLoginRequestDto
{
    public string? Username { get; set; }

    public string Password { get; set; } = string.Empty;

    public bool RememberMe { get; set; } = true;
}
