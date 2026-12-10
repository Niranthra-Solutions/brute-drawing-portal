using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DrawingPortal.Api.Common;
using DrawingPortal.Api.Data;
using DrawingPortal.Api.Domain;
using DrawingPortal.Api.Options;
using DrawingPortal.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DrawingPortal.Api.Controllers;

[ApiController, AllowAnonymous, Route("scim/v2")]
public sealed class ScimController(AppDbContext db, IAuditService audit, IOptions<AuthOptions> authOpt, IConfiguration cfg) : ControllerBase
{
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User", EnterpriseSchema = "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User";
    private AuthOptions A => authOpt.Value;
    private string Token => cfg["Auth:Scim:BearerToken"] is { Length: > 0 } t ? t : cfg["SCIM_BEARER_TOKEN"] ?? "";

    private bool Authorized()
    {
        var token = Token;
        var header = Request.Headers.Authorization.ToString();
        if (token.Length == 0 || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var given = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(token);
        return given.Length == expected.Length && CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private ContentResult Scim(object body, int status = 200) =>
        new() { Content = JsonSerializer.Serialize(body), ContentType = "application/scim+json", StatusCode = status };

    private ContentResult Error(int status, string detail, string? scimType = null) =>
        Scim(new Dictionary<string, object?> { ["schemas"] = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" }, ["detail"] = detail, ["status"] = status.ToString(), ["scimType"] = scimType }, status);

    private string BaseUrl => (string.IsNullOrWhiteSpace(cfg["Portal:PublicBaseUrl"]) ? $"{Request.Scheme}://{Request.Host}" : cfg["Portal:PublicBaseUrl"]!.TrimEnd('/')) + "/scim/v2";

    private object Resource(User u)
    {
        var r = new Dictionary<string, object?>
        {
            ["schemas"] = u.Department is null ? new[] { UserSchema } : new[] { UserSchema, EnterpriseSchema },
            ["id"] = u.Id, ["userName"] = u.Email, ["displayName"] = u.FullName, ["name"] = new { formatted = u.FullName },
            ["emails"] = new[] { new { value = u.Email, type = "work", primary = true } }, ["active"] = u.IsActive,
            ["meta"] = new { resourceType = "User", created = u.CreatedAtUtc, location = $"{BaseUrl}/Users/{u.Id}" },
        };
        if (u.Department is not null) r[EnterpriseSchema] = new { department = u.Department };
        return r;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false,
        JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : null,
        _ => null,
    };

    private static string? FullNameOf(JsonElement body)
    {
        var display = Str(body, "displayName");
        if (!string.IsNullOrWhiteSpace(display)) return display;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("name", out var n))
        {
            var joined = $"{Str(n, "givenName")} {Str(n, "familyName")}".Trim();
            if (joined.Length > 0) return joined;
            return Str(n, "formatted");
        }
        return null;
    }

    private static string? DepartmentOf(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(EnterpriseSchema, out var ext) ? Str(ext, "department") : null;

    private string NormalizeEmail(string? e) => (e ?? "").Trim().ToLowerInvariant();

    private async Task<bool> WouldRemoveLastAdminAsync(User u, CancellationToken ct) =>
        u.Role == UserRole.Admin && u.IsActive && !await db.Users.AnyAsync(x => x.Id != u.Id && x.Role == UserRole.Admin && x.IsActive, ct);

    [HttpGet("ServiceProviderConfig")]
    public IActionResult Config() => !Authorized() ? Error(401, "Unauthorized") : Scim(new
    {
        schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig" },
        patch = new { supported = true }, bulk = new { supported = false, maxOperations = 0, maxPayloadSize = 0 },
        filter = new { supported = true, maxResults = 100 }, changePassword = new { supported = false }, sort = new { supported = false }, etag = new { supported = false },
        authenticationSchemes = new[] { new { type = "oauthbearertoken", name = "Bearer token", description = "Authorization: Bearer <SCIM_BEARER_TOKEN>" } },
    });

    [HttpGet("Users")]
    public async Task<IActionResult> List([FromQuery] string? filter, [FromQuery] int startIndex = 1, [FromQuery] int count = 100, CancellationToken ct = default)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var q = db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var m = System.Text.RegularExpressions.Regex.Match(filter, "^\\s*(userName|emails\\.value|externalId)\\s+eq\\s+\"(?<v>[^\"]*)\"\\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            if (!m.Success) return Error(400, "Only 'userName eq \"value\"' filters are supported.", "invalidFilter");
            var v = NormalizeEmail(m.Groups["v"].Value);
            q = q.Where(u => u.Email == v);
        }
        startIndex = Math.Max(1, startIndex); count = Math.Clamp(count, 0, 100);
        var total = await q.CountAsync(ct);
        var page = await q.OrderBy(u => u.Email).Skip(startIndex - 1).Take(count).ToListAsync(ct);
        return Scim(new { schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" }, totalResults = total, startIndex, itemsPerPage = page.Count, Resources = page.Select(Resource).ToList() });
    }

    [HttpGet("Users/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return u is null ? Error(404, "User not found.") : Scim(Resource(u));
    }

    [HttpPost("Users")]
    public async Task<IActionResult> Create([FromBody] JsonElement body, CancellationToken ct)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var email = NormalizeEmail(Str(body, "userName"));
        if (email.Length == 0 || !email.Contains('@')) return Error(400, "userName must be an e-mail address.", "invalidValue");
        if (!A.IsAllowedDomain(email)) return Error(400, "Only company addresses are allowed.", "invalidValue");
        if (await db.Users.AnyAsync(u => u.Email == email, ct)) return Error(409, "A user with this userName already exists.", "uniqueness");
        var role = A.Sso.IsBootstrapAdmin(email) ? UserRole.Admin : Enum.TryParse<UserRole>(A.Sso.DefaultRole, true, out var r) ? r : UserRole.User;
        var u = new User
        {
            Email = email, Role = role, IsActive = body.TryGetProperty("active", out var act) ? Bool(act) ?? true : true,
            FullName = Text.Clean(FullNameOf(body) ?? email[..email.IndexOf('@')], 120), Department = Text.NullIfEmpty(Text.Clean(DepartmentOf(body), 120)),
        };
        db.Users.Add(u);
        audit.Add("UserCreated", "User", u.Id, $"User {email} created by directory sync with role {role}");
        await db.SaveChangesAsync(ct);
        Response.Headers.Location = $"{BaseUrl}/Users/{u.Id}";
        return Scim(Resource(u), 201);
    }

    [HttpPut("Users/{id}")]
    public async Task<IActionResult> Replace(string id, [FromBody] JsonElement body, CancellationToken ct)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Error(404, "User not found.");
        var err = await ApplyAsync(u, "userName", Str(body, "userName"), ct) ?? (FullNameOf(body) is { } n ? await ApplyAsync(u, "displayName", n, ct) : null)
            ?? (body.TryGetProperty("active", out var a) && Bool(a) is { } active ? await ApplyAsync(u, "active", active.ToString(), ct) : null)
            ?? await ApplyAsync(u, "department", DepartmentOf(body), ct);
        if (err is not null) return err;
        audit.Add("UserUpdated", "User", u.Id, $"User {u.Email} updated by directory sync");
        await db.SaveChangesAsync(ct);
        return Scim(Resource(u));
    }

    [HttpPatch("Users/{id}")]
    public async Task<IActionResult> Patch(string id, [FromBody] JsonElement body, CancellationToken ct)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Error(404, "User not found.");
        if (!body.TryGetProperty("Operations", out var ops) || ops.ValueKind != JsonValueKind.Array) return Error(400, "Operations are required.", "invalidSyntax");
        foreach (var op in ops.EnumerateArray())
        {
            var kind = (Str(op, "op") ?? "").ToLowerInvariant();
            if (kind is not ("add" or "replace" or "remove")) return Error(400, $"Unsupported op '{kind}'.", "invalidSyntax");
            var path = Str(op, "path");
            op.TryGetProperty("value", out var value);
            var pairs = new List<(string Path, string? Value)>();
            if (path is not null) pairs.Add((path, kind == "remove" ? null : Flat(value)));
            else if (value.ValueKind == JsonValueKind.Object) foreach (var p in value.EnumerateObject()) pairs.AddRange(Expand(p.Name, p.Value));
            foreach (var (pth, val) in pairs)
            {
                var err = await ApplyAsync(u, pth, val, ct);
                if (err is not null) return err;
            }
        }
        audit.Add("UserUpdated", "User", u.Id, $"User {u.Email} updated by directory sync");
        await db.SaveChangesAsync(ct);
        return Scim(Resource(u));
    }

    [HttpDelete("Users/{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (!Authorized()) return Error(401, "Unauthorized");
        var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Error(404, "User not found.");
        if (await WouldRemoveLastAdminAsync(u, ct)) return Error(409, "The last active Admin cannot be removed.");
        u.IsActive = false;
        audit.Add("UserUpdated", "User", u.Id, $"User {u.Email} disabled by directory sync");
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private static string? Flat(JsonElement v) => v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.True => "True", JsonValueKind.False => "False", JsonValueKind.Number => v.ToString(), _ => null };

    private static IEnumerable<(string Path, string? Value)> Expand(string name, JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Object) foreach (var p in v.EnumerateObject()) yield return ($"{name}.{p.Name}", Flat(p.Value));
        else yield return (name, Flat(v));
    }

    private async Task<IActionResult?> ApplyAsync(User u, string path, string? value, CancellationToken ct)
    {
        path = path.Trim();
        if (path.StartsWith(EnterpriseSchema + ":", StringComparison.OrdinalIgnoreCase)) path = path[(EnterpriseSchema.Length + 1)..];
        switch (path.ToLowerInvariant())
        {
            case "active":
                if (!bool.TryParse(value, out var active)) return Error(400, "active must be true or false.", "invalidValue");
                if (!active && await WouldRemoveLastAdminAsync(u, ct)) return Error(409, "The last active Admin cannot be disabled.");
                u.IsActive = active;
                break;
            case "displayname":
                if (!string.IsNullOrWhiteSpace(value)) u.FullName = Text.Clean(value, 120);
                break;
            case "username":
                var email = NormalizeEmail(value);
                if (email == u.Email) break;
                if (email.Length == 0 || !email.Contains('@') || !A.IsAllowedDomain(email)) return Error(400, "userName must be a company e-mail address.", "invalidValue");
                if (await db.Users.AnyAsync(x => x.Email == email && x.Id != u.Id, ct)) return Error(409, "A user with this userName already exists.", "uniqueness");
                u.Email = email;
                break;
            case "department":
                u.Department = Text.NullIfEmpty(Text.Clean(value, 120));
                break;
        }
        return null;
    }
}