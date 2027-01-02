// src/Ecr.Infrastructure/Persistence/GasCompositionWriter.cs
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.GasComposition;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IGasCompositionWriter"/> on <c>gas.*</c>; the history is kept by the database.</summary>
public sealed class GasCompositionWriter(EcrDbContext db, IClock clock) : IGasCompositionWriter
{
    /// <inheritdoc />
    public async Task<(long Id, int StreamId)> AddStreamAsync(GasStreamFields fields, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fields);

        // Whoever writes the composition holds the lock of the registry: two new streams don't get one number. A deleted one keeps its number.
        var number = (await db.GasStreams.MaxAsync(s => (int?)s.StreamId, ct).ConfigureAwait(false) ?? 0) + 1;
        var code = FlertCompositionMapping.StreamCode(number);
        var entry = await AddEntryAsync(FlertCompositionSchema.StreamRole, code, fields.Name, ValidityWindow.Always, userId, ct).ConfigureAwait(false);
        var stream = new GasStream(entry, number, code, fields.Name, fields.IsOnshore);
        Set(stream, fields, userId);
        db.GasStreams.Add(stream);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (stream.Id, number);
    }

    /// <inheritdoc />
    public async Task UpdateStreamAsync(long id, GasStreamFields fields, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Set(await db.GasStreams.SingleAsync(s => s.Id == id, ct).ConfigureAwait(false), fields, userId);
        await ChangeEntriesAsync([id], e => e.Rename(Display(fields.Name)), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteStreamAsync(long id, int userId, CancellationToken ct)
    {
        var versions = await db.GasCompositionVersions
            .Where(v => !v.IsDeleted && db.GasCases.Any(c => c.Id == v.CaseId && c.StreamId == id)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var version in versions)
        {
            Delete(version, userId);
        }

        foreach (var own in await db.GasCases.Where(c => c.StreamId == id && !c.IsDeleted).ToListAsync(ct).ConfigureAwait(false))
        {
            Delete(own, userId);
        }

        var stream = await db.GasStreams.SingleAsync(s => s.Id == id, ct).ConfigureAwait(false);
        stream.IsDeleted = true;
        stream.ChangedByUserId = userId;
        await ChangeEntriesAsync([id, .. versions.Select(v => v.Id)], e => e.SoftDelete(userId, clock.UtcNow), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> AddVersionAsync(
        long streamId, string caseName, string code, string? ruleParse, GasVersionContent content, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var owner = await db.GasCases.FirstOrDefaultAsync(c => c.StreamId == streamId && c.Name == caseName && !c.IsDeleted, ct).ConfigureAwait(false);
        if (owner is null)
        {
            owner = new GasCase(streamId, caseName) { ChangedByUserId = userId };
            db.GasCases.Add(owner);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var entry = await AddEntryAsync(FlertCompositionSchema.CaseRole, code, owner.Name, content.Window, userId, ct).ConfigureAwait(false);
        var version = new GasCompositionVersion(entry, owner.Id, code, content.Window.FromInclusive, content.Window.ToExclusive) { RuleParse = ruleParse };
        Set(version, content, userId);
        db.GasCompositionVersions.Add(version);
        db.GasCompositionValues.AddRange(content.Shares.Select(s => new GasCompositionValue(version.Id, s.Key, s.Value)));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return version.Id;
    }

    /// <inheritdoc />
    public async Task UpdateVersionAsync(long id, GasVersionContent content, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var version = await db.GasCompositionVersions.SingleAsync(v => v.Id == id, ct).ConfigureAwait(false);
        Set(version, content, userId);
        await ChangeEntriesAsync([id], e => e.SetValidity(version.ValidFrom, version.ValidTo), ct).ConfigureAwait(false);

        var stored = await db.GasCompositionValues.Where(s => s.VersionId == id).ToDictionaryAsync(s => s.ComponentEntryId, ct).ConfigureAwait(false);
        db.GasCompositionValues.RemoveRange(stored.Values.Where(s => !content.Shares.ContainsKey(s.ComponentEntryId)));
        foreach (var (component, share) in content.Shares)
        {
            if (stored.TryGetValue(component, out var value))
            {
                value.MolPct = share;
            }
            else
            {
                db.GasCompositionValues.Add(new GasCompositionValue(id, component, share));
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetWindowsAsync(IReadOnlyList<GasVersionAdjustment> adjustments, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(adjustments);
        if (adjustments.Count == 0)
        {
            return;
        }

        var windows = adjustments.ToDictionary(a => a.Id, a => a.Window);
        var ids = windows.Keys.ToList();
        foreach (var version in await db.GasCompositionVersions.Where(v => ids.Contains(v.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            (version.ValidFrom, version.ValidTo) = (windows[version.Id].FromInclusive, windows[version.Id].ToExclusive);
            version.Touch(userId);
        }

        await ChangeEntriesAsync(ids, e => e.SetValidity(windows[e.Id].FromInclusive, windows[e.Id].ToExclusive), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteVersionAsync(long id, int userId, CancellationToken ct)
    {
        var version = await db.GasCompositionVersions.SingleAsync(v => v.Id == id, ct).ConfigureAwait(false);
        Delete(version, userId);
        await ChangeEntriesAsync([id], e => e.SoftDelete(userId, clock.UtcNow), ct).ConfigureAwait(false);

        // A case without versions can't be seen, and it would keep its name from the others.
        if (!await db.GasCompositionVersions.AnyAsync(v => v.CaseId == version.CaseId && v.Id != id && !v.IsDeleted, ct).ConfigureAwait(false))
        {
            Delete(await db.GasCases.SingleAsync(c => c.Id == version.CaseId, ct).ConfigureAwait(false), userId);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RenameCaseAsync(long versionId, string name, int userId, CancellationToken ct)
    {
        var own = await db.GasCases.SingleAsync(c => db.GasCompositionVersions.Any(v => v.Id == versionId && v.CaseId == c.Id), ct).ConfigureAwait(false);
        own.Name = name;
        own.ChangedByUserId = userId;
        var versions = await db.GasCompositionVersions.Where(v => v.CaseId == own.Id).Select(v => v.Id).ToListAsync(ct).ConfigureAwait(false);
        await ChangeEntriesAsync(versions, e => e.Rename(Display(name)), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The entry others refer to: code, name and days, no values.</summary>
    private async Task<long> AddEntryAsync(string role, string code, string name, ValidityWindow window, int userId, CancellationToken ct)
    {
        var registryId = await db.RegistryDefs.Where(d => d.SystemRole == role).Select(d => d.Id).SingleAsync(ct).ConfigureAwait(false);
        var entry = new RegistryEntry(registryId, EcrCode.Create(code), Display(name), userId, clock.UtcNow);
        entry.SetValidity(window.FromInclusive, window.ToExclusive);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return entry.Id;
    }

    private async Task ChangeEntriesAsync(IReadOnlyCollection<long> ids, Action<RegistryEntry> change, CancellationToken ct)
    {
        foreach (var entry in await db.RegistryEntries.Where(e => ids.Contains(e.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            change(entry);
        }
    }

    private static LocalizedText Display(string name) => new(new Dictionary<string, string> { ["en"] = name });

    private static void Set(GasStream stream, GasStreamFields fields, int userId)
    {
        stream.Name = fields.Name;
        stream.Number = fields.Number;
        stream.IsOnshore = fields.IsOnshore;
        stream.IsSour = fields.IsSour;
        stream.IsHmb = fields.IsHmb;
        stream.HmbDoc = fields.HmbDoc;
        stream.StreamGroup = fields.Group;
        stream.IsHidden = fields.Hidden;
        stream.ChangedByUserId = userId;
    }

    private static void Set(GasCompositionVersion version, GasVersionContent content, int userId)
    {
        (version.ValidFrom, version.ValidTo) = (content.Window.FromInclusive, content.Window.ToExclusive);
        version.TemperatureC = content.Values.TemperatureC;
        version.DensityOp = content.Values.DensityOp;
        version.MwHysys = content.Values.MwHysys;
        version.Z = content.Values.Z;
        version.NoComposition = content.NoComposition;
        version.Touch(userId);
    }

    private static void Delete(GasCompositionVersion version, int userId)
    {
        version.IsDeleted = true;
        version.Touch(userId);
    }

    private static void Delete(GasCase own, int userId)
    {
        own.IsDeleted = true;
        own.ChangedByUserId = userId;
    }
}
