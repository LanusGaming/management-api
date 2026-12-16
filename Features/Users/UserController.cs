using Management.Api.Data;
using Management.Api.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Management.Api.Features.Users;

// The logged-in user (docs/api.md, section 3): log in, log out, who am I
[ApiController]
[Route("api/user")]
[Authorize]
public class UserController(AppDbContext db, SessionService sessions) : ControllerBase
{
    public const string LoginRateLimit = "login";

    public sealed record LoginRequest(string? Username, string? Password);
    public sealed record UserResponse(long Id, string Name, string Role);

    // Compared against when the user doesn't exist, so a wrong name takes as long as a wrong password
    // (otherwise the answer time would tell which names exist)
    private static readonly string NoUserHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString());

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(LoginRateLimit)]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(request.Username)) errors["username"] = ["Enter a username"];
        if (string.IsNullOrEmpty(request.Password)) errors["password"] = ["Enter a password"];
        if (errors.Count > 0)
            return Problems.InvalidInput("Username and password are needed", errors).ToResult();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Name == request.Username);
        var passwordMatches = BCrypt.Net.BCrypt.Verify(request.Password, user?.PasswordHash ?? NoUserHash);
        if (user is null || !passwordMatches)
            return Problems.Create(401, "Wrong username or password").ToResult();

        var token = await sessions.CreateAsync(user.Id, Request.Headers.UserAgent.ToString());
        Response.Cookies.Append(SessionService.CookieName, token, CookieOptions(SessionService.MaxAge));
        return NoContent();
    }

    // Works without a valid session too, so an ended session's cookie still gets deleted
    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout()
    {
        if (Request.Cookies.TryGetValue(SessionService.CookieName, out var token) && !string.IsNullOrEmpty(token))
            await sessions.EndAsync(token);
        Response.Cookies.Delete(SessionService.CookieName, CookieOptions(null));
        return NoContent();
    }

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        var id = User.UserId();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            // The account was deleted while still logged in
            await sessions.EndForUserAsync(id);
            return Problems.Create(401, "This account no longer exists").ToResult();
        }
        return Ok(new UserResponse(user.Id, user.Name, user.Role.ToString().ToLowerInvariant()));
    }

    // HttpOnly: scripts can't read it. Secure: HTTPS only. SameSite=Strict: not sent along when another
    // site links or posts here. Path=/api: not sent with pages and static files.
    private static CookieOptions CookieOptions(TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/api",
        MaxAge = maxAge,
    };
}
