// src/Ecr.Infrastructure/Persistence/GasCompositionSnapshot.cs
using Ecr.Application.Registries;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.GasComposition;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The gas composition as the registries of its roles (E05): a calculation script goes on naming a stream, a case and a share as before, while the rows
/// come from <c>gas.*</c>. One source for a moment: before the move the history of the registries, from the move on the tables of the composition.
/// </summary>
internal sealed class GasCompositionSnapshot(EcrDbContext db)
{
    /// <summary>First id of a share in a snapshot: out of the range of every other entry. It isn't stored anywhere.</summary>
    private const long FirstShareId = 2 * GasStream.FirstOwnId;

    private static readonly string[] Roles = [FlertCompositionSchema.StreamRole, FlertCompositionSchema.CaseRole, FlertCompositionSchema.CompositionRole];

    /// <summary>The registries whose entries come from <c>gas.*</c> at this moment; empty - none of them is read or the moment is before the move.</summary>
    /// <param name="registries">Registries of the snapshot.</param>
    /// <param name="asOfUtc">Moment; <c>null</c> - now.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<RegistryDef>> OwnedAsync(IReadOnlyList<RegistryDef> registries, DateTime? asOfUtc, CancellationToken ct)
    {
        List<RegistryDef> owned = [.. registries.Where(r => r.SystemRole is { } role && Roles.Contains(role))];
        if (owned.Count == 0)
        {
            return [];
        }

        var since = await db.GasStreams.TemporalAll().MinAsync(s => (DateTime?)EF.Property<DateTime>(s, RegistryEntryConfiguration.PeriodStart), ct).ConfigureAwait(false);
        return since is { } moved && (asOfUtc is null || asOfUtc >= moved) ? owned : [];
    }

    /// <summary>Entries and values of these registries.</summary>
    /// <param name="owned">What <see cref="OwnedAsync"/> gave.</param>
    /// <param name="asOfUtc">Moment; <c>null</c> - now.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<(List<RegistryEntry> Entries, List<RegistrySnapshotValue> Values)> ReadAsync(
        IReadOnlyList<RegistryDef> owned, DateTime? asOfUtc, CancellationToken ct)
    {
        var target = new Target(owned);
        if (target.Of(FlertCompositionSchema.StreamRole) is { } streams)
        {
            foreach (var s in await At(db.GasStreams, asOfUtc).OrderBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false))
            {
                streams.Add(s.Id, s.Code, s.Name, null, null, s.IsDeleted)
                    .Number(FlertCompositionSchema.StreamLegacyId, s.StreamId)
                    .Text(FlertCompositionSchema.StreamNumber, s.Number)
                    .Text(FlertCompositionSchema.StreamName, s.Name)
                    .Flag(FlertCompositionSchema.StreamIsOnshore, s.IsOnshore)
                    .Flag(FlertCompositionSchema.StreamIsSour, s.IsSour)
                    .Flag(FlertCompositionSchema.StreamIsHmb, s.IsHmb)
                    .Text(FlertCompositionSchema.StreamHmbDoc, s.HmbDoc)
                    .Number(FlertCompositionSchema.StreamGroup, s.StreamGroup)
                    .Flag(FlertCompositionSchema.StreamExcludeInList, s.IsHidden);
            }
        }

        if (target.Of(FlertCompositionSchema.CaseRole) is { } cases)
        {
            var versions = await At(db.GasCompositionVersions, asOfUtc)
                .Join(At(db.GasCases, asOfUtc), v => v.CaseId, c => c.Id, (v, c) => new { Version = v, c.StreamId, c.Name })
                .OrderBy(x => x.Version.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var (v, streamId, name) in versions.Select(x => (x.Version, x.StreamId, x.Name)))
            {
                cases.Add(v.Id, v.Code, name, v.ValidFrom, v.ValidTo, v.IsDeleted)
                    .Reference(FlertCompositionSchema.CaseStream, streamId)
                    .Text(FlertCompositionSchema.CaseName, name)
                    .Number(FlertCompositionSchema.CaseTemperature, v.TemperatureC)
                    .Number(FlertCompositionSchema.CaseDensityOp, v.DensityOp)
                    .Number(FlertCompositionSchema.CaseMwHysys, v.MwHysys)
                    .Number(FlertCompositionSchema.CaseZ, v.Z)
                    .Text(FlertCompositionSchema.CaseRuleParse, v.RuleParse)
                    .Number(FlertCompositionSchema.CaseLegacyTypeId, v.LegacyTypeId)
                    .Number(FlertCompositionSchema.CaseLegacyCompositionId, v.LegacyCompositionId)
                    .Flag(FlertCompositionSchema.CaseNoComposition, v.NoComposition)
                    .Text(FlertCompositionSchema.CaseFlertAliases, v.SourceAliases);
            }
        }

        if (target.Of(FlertCompositionSchema.CompositionRole) is { } shares)
        {
            // A share of a deleted version is hidden with it: it isn't read.
            var rows = await At(db.GasCompositionValues, asOfUtc)
                .Join(At(db.GasCompositionVersions, asOfUtc).Where(v => !v.IsDeleted), s => s.VersionId, v => v.Id, (s, v) => new { Share = s, v.Code })
                .Join(db.RegistryEntries.AsNoTracking(), x => x.Share.ComponentEntryId, e => e.Id, (x, e) => new { x.Share, x.Code, Component = e.Code })
                .OrderBy(x => x.Share.VersionId).ThenBy(x => x.Share.ComponentEntryId)
                .ToListAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < rows.Count; i++)
            {
                var code = $"{rows[i].Code}_{rows[i].Component}";
                shares.Add(FirstShareId + i, code, code, null, null, deleted: false)
                    .Reference(FlertCompositionSchema.RowCase, rows[i].Share.VersionId)
                    .Reference(FlertCompositionSchema.RowComponent, rows[i].Share.ComponentEntryId)
                    .Number(FlertCompositionSchema.RowMolPct, rows[i].Share.MolPct);
            }
        }

        return (target.Entries, target.Values);
    }

    private static IQueryable<T> At<T>(DbSet<T> set, DateTime? asOfUtc)
        where T : class
        => (asOfUtc is { } asOf ? set.TemporalAsOf(asOf) : set).AsNoTracking();

    /// <summary>What is being filled: entries and values, with the fields that a registry really has.</summary>
    private sealed class Target(IReadOnlyList<RegistryDef> owned)
    {
        public List<RegistryEntry> Entries { get; } = [];

        public List<RegistrySnapshotValue> Values { get; } = [];

        public Registry? Of(string role) => owned.FirstOrDefault(r => r.SystemRole == role) is { } def ? new Registry(this, def) : null;
    }

    private sealed class Registry(Target target, RegistryDef def)
    {
        private readonly Dictionary<string, int> _fields = def.Fields.ToDictionary(f => f.Code, f => f.Id, StringComparer.Ordinal);
        private long _entry;

        public Registry Add(long id, string code, string display, DateOnly? from, DateOnly? to, bool deleted)
        {
            var entry = RegistryEntry.ForSnapshot(id, def.Id, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = display }), 0);
            entry.SetValidity(from, to);
            if (deleted)
            {
                entry.SoftDelete();
            }

            target.Entries.Add(entry);
            _entry = id;
            return this;
        }

        public Registry Number(string field, decimal? value) => Put(field, value, null, null, null);

        public Registry Text(string field, string? value) => Put(field, null, value, null, null);

        public Registry Flag(string field, bool value) => Put(field, null, null, value, null);

        public Registry Reference(string field, long value) => Put(field, null, null, null, value);

        private Registry Put(string field, decimal? number, string? text, bool? flag, long? reference)
        {
            if (_fields.TryGetValue(field, out var id))
            {
                target.Values.Add(new RegistrySnapshotValue(_entry, id, number, text, null, flag, reference, null, null));
            }

            return this;
        }
    }
}
