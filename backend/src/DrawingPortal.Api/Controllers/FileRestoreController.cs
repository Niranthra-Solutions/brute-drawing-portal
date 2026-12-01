using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DrawingPortal.Api.Common;
using DrawingPortal.Api.Data;
using DrawingPortal.Api.Domain;
using DrawingPortal.Api.Options;
using DrawingPortal.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DrawingPortal.Api.Controllers;

public sealed record MissingFileDto(string Id, string Name, string Kind, IReadOnlyList<string> Drawings);
public sealed record MissingFilesDto(int Count, IReadOnlyList<MissingFileDto> Items);
public sealed record RestoreResultDto(string Name, string Status, int Restored, string? Note);

[Route("api/file-restore"), Authorize(Policies.Admin)]
public sealed class FileRestoreController(AppDbContext db, IOptions<StorageOptions> opt, IWebHostEnvironment env) : ApiBase
{
    private static readonly Regex CopySuffix = new(@"\s*\(\d+\)\s*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private string Root => Path.GetFullPath(Path.IsPathRooted(opt.Value.RootPath) ? opt.Value.RootPath : Path.Combine(env.ContentRootPath, opt.Value.RootPath));

    private string? FullPath(StoredFile f)
    {
        var full = Path.GetFullPath(Path.Combine(Root, f.StoredPath));
        return full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    private static string Key(string name) =>
        (CopySuffix.Replace(Path.GetFileNameWithoutExtension(name), "").Trim() + Path.GetExtension(name)).ToLowerInvariant();

    private async Task<List<StoredFile>> MissingAsync(CancellationToken ct)
    {
        var all = await db.Files.Where(f => f.StoredPath != "").ToListAsync(ct);
        return all.Where(f => FullPath(f) is { } p && !System.IO.File.Exists(p)).ToList();
    }

    [HttpGet]
    public async Task<MissingFilesDto> List(CancellationToken ct)
    {
        var missing = await MissingAsync(ct);
        var ids = missing.Select(f => f.Id).ToList();
        var uses = await db.Revisions.AsNoTracking().Where(r => r.FileId != null && ids.Contains(r.FileId) && r.Drawing != null)
            .Select(r => new { r.FileId, r.Drawing!.DrawingNumber }).ToListAsync(ct);
        var byFile = uses.GroupBy(u => u.FileId!).ToDictionary(g => g.Key, g => g.Select(x => x.DrawingNumber).Distinct().OrderBy(x => x).Take(5).ToList());
        var items = missing.OrderBy(f => f.OriginalName).Take(500)
            .Select(f => new MissingFileDto(f.Id, f.OriginalName, f.Kind.ToString(), byFile.GetValueOrDefault(f.Id) ?? [])).ToList();
        return new MissingFilesDto(missing.Count, items);
    }

    [HttpPost, EnableRateLimiting("bulk-upload"), RequestSizeLimit(220_000_000)]
    public async Task<RestoreResultDto> Restore(IFormFile? file, CancellationToken ct)
    {
        if (file is null) throw ApiException.BadRequest("Choose a file.", "file");
        var name = FileRules.SafeDisplayName(file.FileName);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (!FileRules.Known.TryGetValue(ext, out var rule)) return new(name, "skipped", 0, $"File type '{ext}' is not supported.");

        var key = Key(name);
        var targets = (await MissingAsync(ct)).Where(f => Key(f.OriginalName) == key).ToList();
        if (targets.Count == 0) return new(name, "no-match", 0, "No missing file with this name.");

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        if (bytes.Length == 0) return new(name, "skipped", 0, "File is empty.");
        if (!rule.Magic(bytes, Math.Min(bytes.Length, 2048))) return new(name, "skipped", 0, $"Content does not look like a valid {ext} file.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var differs = false;
        foreach (var f in targets)
        {
            var full = FullPath(f)!;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await System.IO.File.WriteAllBytesAsync(full, bytes, ct);
            if (!string.IsNullOrEmpty(f.Sha256) && f.Sha256 != hash) differs = true;
            f.Sha256 = hash; f.SizeBytes = bytes.Length;
        }
        await db.SaveChangesAsync(ct);
        return new(name, "restored", targets.Count, differs ? "Restored, but the content differs from the original upload." : null);
    }
}