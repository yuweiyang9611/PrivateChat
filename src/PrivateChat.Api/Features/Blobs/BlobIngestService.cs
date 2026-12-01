using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Blobs;

namespace PrivateChat.Api.Features.Blobs;

/// <summary>
/// 上传完成后的入库：校验 / 计算 SHA-256，按内容去重，移入 Blob 存储，写 blobs 行，入队派生任务。
/// </summary>
public sealed class BlobIngestService(AppDbContext db, IBlobStore store, MediaQueue media, ILogger<BlobIngestService> logger)
{
    public sealed record IngestResult(Blob Blob, bool Created);

    /// <param name="tempPath">已落盘的完整文件（tus 临时区）。成功后文件会被移走或删除。</param>
    /// <param name="expectedSha256">客户端声明的哈希，可空；不一致则拒绝。</param>
    public async Task<IngestResult> IngestFileAsync(string tempPath, string? mime, string? expectedSha256, Guid userId, CancellationToken ct)
    {
        string sha;
        long size;
        await using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            size = fs.Length;
            sha = await Sha256HexAsync(fs, ct);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) && !sha.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tempPath);
            throw ApiException.BadRequest("文件内容与声明的 SHA-256 不一致，请重新上传");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BlobAccessService.LockContentAsync(db, sha, ct);
        var existing = await db.Blobs.FirstOrDefaultAsync(b => b.Sha256 == sha, ct);
        if (existing is not null)
        {
            // 别人先传过同样的内容：这个人完整上传过一遍，同样算持有
            await BlobAccessService.ClaimAsync(db, existing.Id, userId, ct);
            await tx.CommitAsync(ct);
            File.Delete(tempPath);
            return new IngestResult(existing, false);
        }

        var key = store.KeyFor(sha);
        await store.MoveInAsync(key, tempPath, ct);

        var blob = new Blob
        {
            Sha256 = sha,
            Size = size,
            Mime = MimeRules.Normalize(mime),
            StorageKey = key,
            CreatedBy = userId,
        };
        db.Blobs.Add(blob);
        var variants = DerivedPlan.For(blob.Mime);
        db.DerivedBlobs.AddRange(variants.Select(v => new DerivedBlob { BlobId = blob.Id, Variant = v }));
        await db.SaveChangesAsync(ct);
        await BlobAccessService.ClaimAsync(db, blob.Id, userId, ct);
        await tx.CommitAsync(ct);
        if (variants.Count > 0 || DerivedPlan.NeedsProbe(blob.Mime)) media.Enqueue(blob.Id);
        logger.LogInformation("Blob 入库 {BlobId} {Mime} {Size}B by {UserId}", blob.Id, blob.Mime, blob.Size, userId);
        return new IngestResult(blob, true);
    }

    public static async Task<string> Sha256HexAsync(Stream stream, CancellationToken ct)
    {
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }
}
