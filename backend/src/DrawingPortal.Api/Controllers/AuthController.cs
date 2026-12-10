using DrawingPortal.Api.Common;
using DrawingPortal.Api.Data;
using DrawingPortal.Api.Domain;
using DrawingPortal.Api.Dtos;
using DrawingPortal.Api.Options;
using DrawingPortal.Api.Security;
using DrawingPortal.Api.Services;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DrawingPortal.Api.Controllers;

[ApiController, Route("api/auth")]
public sealed class AuthController(ISsoUserSync sso, ITokenService tokens, AppDbContext db, ICurrentUser me, IOptions<AuthOptions> auth, IAuditService audit, ILogger<AuthController> log) : ControllerBase
{
    public const string AccessCookie = "dp_at", RefreshCookie = "dp_rt", SsoScheme = "Saml2", SsoTempScheme = "SsoTemp";
    private static UserDto ToDto(User u) => new(u.Id, u.Email, u.FullName, u.Department, u.Role.ToString(), u.IsActive, u.LastLoginAtUtc, u.CreatedAtUtc);

    private void SetCookies(IssuedTokens t)
    {
        CookieOptions Opt(DateTime exp, string path) => new() { HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Strict, Path = path, Expires = exp, IsEssential = true };
        Response.Cookies.Append(AccessCookie, t.AccessToken, Opt(t.AccessExpiresUtc, "/"));
        Response.Cookies.Append(RefreshCookie, t.RefreshToken, Opt(t.RefreshExpiresUtc, "/api/auth"));
    }
    private void ClearCookies()
    {
        Response.Cookies.Delete(AccessCookie, new CookieOptions { Path = "/", Secure = Request.IsHttps, SameSite = SameSiteMode.Strict });
        Response.Cookies.Delete(RefreshCookie, new CookieOptions { Path = "/api/auth", Secure = Request.IsHttps, SameSite = SameSiteMode.Strict });
    }

    /// <summary>What the login page may offer: Microsoft sign-in, and (test/trial only) a one-click test sign-in.</summary>
    [HttpGet("config"), AllowAnonymous]
    public IActionResult Config() => Ok(new { ssoEnabled = auth.Value.Sso.Enabled, testLogin = auth.Value.TestAdmin.Enabled, testEmail = auth.Value.TestAdmin.Enabled ? auth.Value.TestAdmin.Email : null });

    [HttpGet("sso/login"), AllowAnonymous]
    public IActionResult SsoLogin()
    {
        if (!auth.Value.Sso.Enabled) return NotFound();
        return Challenge(new AuthenticationProperties { RedirectUri = "/api/auth/sso/complete" }, SsoScheme);
    }

    [HttpGet("sso/complete"), AllowAnonymous]
    public async Task<IActionResult> SsoComplete(CancellationToken ct)
    {
        if (!auth.Value.Sso.Enabled) return NotFound();
        var result = await HttpContext.AuthenticateAsync(SsoTempScheme);
        await HttpContext.SignOutAsync(SsoTempScheme);
        if (!result.Succeeded || result.Principal is null) { log.LogWarning("Single sign-in did not complete: the temporary sign-in cookie was missing or invalid ({Reason}).", result.Failure?.Message ?? "no cookie"); return Redirect(LoginError("Sign-in was not completed. Please try again.")); }
        var p = result.Principal;
        var email = p.FindFirstValue(ClaimTypes.Email) ?? p.FindFirstValue(ClaimTypes.Upn) ?? p.FindFirstValue(ClaimTypes.Name) ?? p.FindFirstValue(ClaimTypes.NameIdentifier);
        var name = p.FindFirstValue("http://schemas.microsoft.com/identity/claims/displayname")
            ?? string.Join(' ', new[] { p.FindFirstValue(ClaimTypes.GivenName), p.FindFirstValue(ClaimTypes.Surname) }.Where(x => !string.IsNullOrWhiteSpace(x)));
        log.LogInformation("Single sign-in returned e-mail {Email}, name {Name}.", email, name);
        try
        {
            var user = await sso.SyncAsync(email, name, ct);
            SetCookies(await tokens.IssueAndStoreAsync(user, me.Ip, ct));
            return Redirect("/");
        }
        catch (ApiException ex) { return Redirect(LoginError(ex.Message)); }
    }

    /// <summary>Trial / test only (Auth:TestAdmin:Enabled): signs in an existing active user by e-mail without Microsoft.</summary>
    [HttpPost("test-login"), AllowAnonymous]
    public async Task<ActionResult<UserDto>> TestLogin(TestLoginDto dto, CancellationToken ct)
    {
        if (!auth.Value.TestAdmin.Enabled) return NotFound();
        var email = (dto.Email ?? "").Trim().ToLowerInvariant();
        if (!auth.Value.TestAdmin.AllowAnyUser && email != auth.Value.TestAdmin.Email.Trim().ToLowerInvariant()) return Problem(statusCode: 403, title: "You do not have access to this portal. Please contact Admin.");
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email && u.IsActive, ct);
        if (user is null) return Problem(statusCode: 403, title: "You do not have access to this portal. Please contact Admin.");
        user.LastLoginAtUtc = DateTime.UtcNow;
        audit.Add("Login", "User", user.Id, $"{user.Email} signed in", actorId: user.Id, actorEmail: user.Email);
        await db.SaveChangesAsync(ct);
        SetCookies(await tokens.IssueAndStoreAsync(user, me.Ip, ct));
        return ToDto(user);
    }

    private static string LoginError(string message) => "/login?error=" + Uri.EscapeDataString(message);

    [HttpPost("refresh"), AllowAnonymous]
    public async Task<ActionResult<UserDto>> Refresh(CancellationToken ct)
    {
        var rt = Request.Cookies[RefreshCookie];
        if (string.IsNullOrEmpty(rt)) return Problem(statusCode: 401, title: "Not signed in.");
        var (user, t) = await tokens.RefreshAsync(rt, me.Ip, ct);
        if (user is null || t is null) { ClearCookies(); return Problem(statusCode: 401, title: "Session expired. Please sign in again."); }
        SetCookies(t);
        return ToDto(user);
    }

    [HttpPost("logout"), AllowAnonymous]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await tokens.RevokeAsync(Request.Cookies[RefreshCookie], ct);
        ClearCookies();
        return NoContent();
    }

    [HttpGet("me"), Authorize]
    public async Task<ActionResult<UserDto>> Me(CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == me.Id && x.IsActive, ct);
        return u is null ? Problem(statusCode: 401, title: "Not signed in.") : ToDto(u);
    }
}