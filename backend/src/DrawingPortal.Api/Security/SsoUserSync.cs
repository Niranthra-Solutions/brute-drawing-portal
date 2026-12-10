using DrawingPortal.Api.Common;
using DrawingPortal.Api.Data;
using DrawingPortal.Api.Domain;
using DrawingPortal.Api.Options;
using DrawingPortal.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DrawingPortal.Api.Security;

public interface ISsoUserSync
{
    Task<User> SyncAsync(string? email, string? fullName, CancellationToken ct);
}

/// <summary>Turns a verified Microsoft Sign-in into a portal user: creates it on first sign-in, keeps the name in step, refuses disabled users and non-company addresses.</summary>
public sealed class SsoUserSync(AppDbContext db, IAuditService audit, IOptions<AuthOptions> authOpt, ILogger<SsoUserSync> log) : ISsoUserSync
{
    private const string NoAccess = "You do not have access to this portal. Please contact Admin.";
    private AuthOptions A => authOpt.Value;

    public async Task<User> SyncAsync(string? email, string? fullName, CancellationToken ct)
    {
        email = (email ?? "").Trim().ToLowerInvariant();
        if (email.Length == 0 || !A.IsAllowedDomain(email)) { log.LogInformation("Sign-in refused: {Email} is not an allowed company address.", email); throw ApiException.Forbidden("Please sign in with your Amararaja company account."); }
        var name = Text.Clean(string.IsNullOrWhiteSpace(fullName) ? email[..email.IndexOf('@')] : fullName, 120);

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user is null)
        {
            var admin = A.Sso.IsBootstrapAdmin(email);
            if (!A.Sso.AutoProvision && !admin) { log.LogInformation("Sign-in refused: {Email} has no portal access.", email); throw ApiException.Forbidden(NoAccess); }
            var role = admin ? UserRole.Admin : Enum.TryParse<UserRole>(A.Sso.DefaultRole, true, out var r) ? r : UserRole.User;
            user = new User { Email = email, FullName = name, Role = role, IsActive = true };
            db.Users.Add(user);
            audit.Add("UserCreated", "User", user.Id, $"User {email} created on first sign-in with role {role}");
        }
        else
        {
            if (!user.IsActive) { log.LogInformation("Sign-in refused: {Email} is disabled.", email); throw ApiException.Forbidden(NoAccess); }
            if (!string.IsNullOrWhiteSpace(fullName) && user.FullName != name) user.FullName = name;
        }
        user.LastLoginAtUtc = DateTime.UtcNow;
        audit.Add("Login", "User", user.Id, $"{user.Email} signed in", actorId: user.Id, actorEmail: user.Email);
        await db.SaveChangesAsync(ct);
        return user;
    }
}