using Ecr.Application.Ports;
using Microsoft.Extensions.Caching.Distributed;

namespace Ecr.Infrastructure.Caching;

/// <summary>
/// Ready export workbooks in the distributed cache.
/// </summary>
/// <remarks>
/// ⚠ The same store as for import diffs, and for the same reason: time passes between
/// building and picking up, and the second request may well land on
/// another application instance.
///
/// ⚠ A 500×60×12 workbook is a few megabytes. Putting it in the cache is acceptable
/// precisely because the lifetime is short: an hour, not a day.
/// </remarks>
public sealed class ExportStore(IDistributedCache cache) : IExportStore
{
    /// <summary>Key prefix — so that workbooks do not mix with the rest of the cache.</summary>
    /// <remarks>
    /// ⛔ S6: <c>v2</c> — the entry header grew an owner. An entry of the old
    /// shape (without an owner) is simply not found under the new prefix —
    /// "rebuild the export", rather than workbook bytes being read as an owner.
    /// Old entries live an hour and disappear on their own.
    /// X-1 (audit 2026-11): <c>v3</c> — the header also carries the file name (UTF-8 length as <c>int</c> + bytes); <c>v2</c> entries
    /// are likewise not found and disappear on their own.
    /// </remarks>
    public const string KeyPrefix = "ecr:export:v3:";

    /// <summary>
    /// Entry header length: <c>documentId</c> as <c>long</c> (Q-180),
    /// owner as <c>int</c> (S6) and file name length as <c>int</c> (X-1; <c>-1</c> — no name) ahead of
    /// the name bytes and the workbook content.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>IDistributedCache</c> stores only opaque bytes — there is no DB
    /// schema here at all (a cache on <c>AddDistributedSqlServerCache</c> is
    /// a single "key → blob" table, whose shape does not change), so `documentId`
    /// and the owner are simply packed AHEAD of the content, not into separate columns.
    /// </remarks>
    private const int HeaderLength = sizeof(long) + sizeof(int) + sizeof(int);

    /// <inheritdoc />
    public Task SaveAsync(
        string exportId, long documentId, int ownerUserId, byte[] content, TimeSpan lifetime, CancellationToken ct,
        string? fileBaseName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportId);
        ArgumentNullException.ThrowIfNull(content);

        var name = fileBaseName is null ? [] : System.Text.Encoding.UTF8.GetBytes(fileBaseName);
        var envelope = new byte[HeaderLength + name.Length + content.Length];
        BitConverter.TryWriteBytes(envelope, documentId);
        BitConverter.TryWriteBytes(envelope.AsSpan(sizeof(long)), ownerUserId);
        BitConverter.TryWriteBytes(envelope.AsSpan(sizeof(long) + sizeof(int)), fileBaseName is null ? -1 : name.Length);
        name.CopyTo(envelope, HeaderLength);
        content.CopyTo(envelope, HeaderLength + name.Length);

        // ⛔ Absolute expiration, not sliding: the workbook must not "extend its life"
        // because it was downloaded several times.
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = lifetime };

        return cache.SetAsync(KeyPrefix + exportId, envelope, options, ct);
    }

    /// <inheritdoc />
    public async Task<ExportedBook?> FindAsync(string exportId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportId);

        var envelope = await cache.GetAsync(KeyPrefix + exportId, ct).ConfigureAwait(false);
        if (envelope is null || envelope.Length < HeaderLength)
        {
            return null;
        }

        var documentId = BitConverter.ToInt64(envelope, 0);
        var ownerUserId = BitConverter.ToInt32(envelope, sizeof(long));
        var nameLength = BitConverter.ToInt32(envelope, sizeof(long) + sizeof(int));
        var nameBytes = Math.Max(nameLength, 0);
        if (envelope.Length < HeaderLength + nameBytes)
        {
            return null;
        }

        var fileBaseName = nameLength < 0 ? null : System.Text.Encoding.UTF8.GetString(envelope, HeaderLength, nameBytes);
        var content = envelope[(HeaderLength + nameBytes)..];

        return new ExportedBook(documentId, ownerUserId, content, fileBaseName);
    }
}
