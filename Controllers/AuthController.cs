using System.Net;
using Microsoft.AspNetCore.Mvc;
using ZaloBotHSCB.Models;
using ZaloBotHSCB.Services;

namespace ZaloBotHSCB.Controllers;

[ApiController]
public class AuthController : ControllerBase
{
    private readonly AdminAuthService _auth;
    private readonly IConfiguration _config;
    private readonly IWebHostEnvironment _env;

    public AuthController(AdminAuthService auth, IConfiguration config, IWebHostEnvironment env)
    {
        _auth = auth;
        _config = config;
        _env = env;
    }

    [HttpGet("/login")]
    public IActionResult LoginPage()
    {
        var loginPath = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), "login.html");
        if (!System.IO.File.Exists(loginPath))
            return NotFound("Missing login page.");

        return PhysicalFile(loginPath, "text/html; charset=utf-8");
    }

    [HttpGet("/api/auth/me")]
    public IActionResult GetSessionStatus()
    {
        var isExternal = IsExternalRequest();
        var adminPassword = _auth.GetConfiguredPassword(_config);
        var authRequired = isExternal || !string.IsNullOrWhiteSpace(adminPassword);

        if (!isExternal && string.IsNullOrWhiteSpace(adminPassword))
        {
            return Ok(new { authenticated = true, authRequired = false, username = "localhost" });
        }

        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            return Ok(new { authenticated = false, authRequired = true, username = string.Empty });
        }

        var token = Request.Cookies[AdminAuthService.SessionCookieName];
        if (_auth.ValidateSessionToken(token, adminPassword, out var cookieUser))
        {
            return Ok(new { authenticated = true, authRequired, username = cookieUser });
        }

        if (_auth.IsValidBasicAuth(Request.Headers.Authorization.FirstOrDefault(), adminPassword))
        {
            return Ok(new { authenticated = true, authRequired, username = "admin" });
        }

        return Ok(new { authenticated = false, authRequired, username = string.Empty });
    }

    [HttpPost("/api/auth/login")]
    public IActionResult Login([FromBody] AdminLoginRequestDto dto)
    {
        var ip = GetClientIp();
        if (_auth.IsRateLimited(ip))
        {
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new { message = "Bạn đã nhập sai quá nhiều lần. Vui lòng thử lại sau 5 phút." });
        }

        var adminPassword = _auth.GetConfiguredPassword(_config);
        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { message = "Chưa cấu hình ZaloBot__AdminPassword trên server." });
        }

        var username = string.IsNullOrWhiteSpace(dto.Username) ? "admin" : dto.Username.Trim();
        if (!string.Equals(username, "admin", StringComparison.OrdinalIgnoreCase) ||
            !_auth.VerifyPassword(dto.Password, adminPassword))
        {
            _auth.RecordFailedAttempt(ip);
            return Unauthorized(new { message = "Tên đăng nhập hoặc mật khẩu không đúng." });
        }

        _auth.ClearFailedAttempts(ip);
        var token = _auth.CreateSessionToken("admin", adminPassword, dto.RememberMe);
        var isHttps = Request.IsHttps ||
                      string.Equals(Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

        Response.Cookies.Append(AdminAuthService.SessionCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = isHttps,
            Path = "/",
            Expires = dto.RememberMe
                ? DateTimeOffset.UtcNow.AddDays(7)
                : DateTimeOffset.UtcNow.AddHours(12)
        });

        return Ok(new { ok = true, username = "admin" });
    }

    [HttpPost("/api/auth/logout")]
    public IActionResult Logout()
    {
        Response.Cookies.Delete(AdminAuthService.SessionCookieName, new CookieOptions { Path = "/" });
        return Ok(new { ok = true });
    }

    private bool IsExternalRequest()
    {
        var hasProxyHeader = Request.Headers.ContainsKey("CF-Connecting-IP") ||
                             Request.Headers.ContainsKey("X-Forwarded-For");
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        return hasProxyHeader || (remoteIp is not null && !IPAddress.IsLoopback(remoteIp));
    }

    private string GetClientIp()
    {
        var forwarded = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
            return forwarded.Split(',')[0].Trim();

        return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
