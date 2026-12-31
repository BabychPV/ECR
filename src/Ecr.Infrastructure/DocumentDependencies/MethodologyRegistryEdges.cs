// src/Ecr.Infrastructure/DocumentDependencies/MethodologyRegistryEdges.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.DocumentDependencies;

/// <summary>
/// B179 L1: the <see cref="IMethodologyRegistryEdges"/> adapter — the only place of the graph that reads methodology tables
/// (read-only; does not change schemas, publications or the methodology UI — design §8).
/// </summary>
public sealed class MethodologyRegistryEdges(EcrDbContext db) : IMethodologyRegistryEdges
{
    /// <inheritdoc />
    public async Task<string> RevisionAsync(CancellationToken ct)
    {
        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), MaxId = g.Max(v => v.Id), Last = g.Max(v => v.PublishedAt) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // A binding has no timestamp: composition and activity are taken by checksum (deletion, a new one, disabling).
        var bindings = await db.CalculationBindings.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Sum = g.Sum(b => (long)b.Id * (b.IsActive ? 1 : 2)) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // Switching the engine of a published version (Formulas ↔ Script, script-migration) does NOT touch its status or
        // PublishedAt, but rewrites the registry edges and methodology dependencies: the revision sees them separately — without this the
        // graph would keep the old edges until the entry lifetime ceiling.
        var engines = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Status == TemplateVersionStatus.Published)
            .GroupBy(_ => 1)
            .Select(g => new { Sum = g.Sum(v => (long)v.Id * ((int)v.Engine + 1)) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var uses = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind == RegistryUse.MethodologyVersionSource)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), MaxId = g.Max(u => u.Id), Sum = g.Sum(u => (long)u.Id) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var dependencies = await db.MethodologyDependencies.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), MaxId = g.Max(d => d.Id), Sum = g.Sum(d => (long)d.Id) })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"mv{versions?.Count}:{versions?.MaxId}:{versions?.Last?.Ticks}:{engines?.Sum}|cb{bindings?.Count}:{bindings?.Sum}"
            + $"|mu{uses?.Count}:{uses?.MaxId}:{uses?.Sum}|md{dependencies?.Count}:{dependencies?.MaxId}:{dependencies?.Sum}");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyResultReadRow>> ListResultReadsAsync(CancellationToken ct)
        => await (
                from dependency in db.MethodologyDependencies.AsNoTracking()
                join reader in db.Methodologies.AsNoTracking() on dependency.FromMethodologyId equals reader.Id
                join source in db.Methodologies.AsNoTracking() on dependency.ToMethodologyId equals source.Id
                orderby dependency.Id
                select new MethodologyResultReadRow(reader.Id, reader.Code, source.Id, source.Code))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// F429: the text of a script goes to the client once per version, not once per registry it reads (40 MB for 6 MB of scripts). The texts are
    /// found by the versions of the first statement, so a version that changes in between is read as the first statement saw it or without
    /// its text, and then its scope is every month.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyRegistryReadRow>> ListReadsAsync(CancellationToken ct)
    {
        var rows = await (
                from use in db.RegistryUses.AsNoTracking().Named()
                where use.SourceKind == RegistryUse.MethodologyVersionSource
                join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
                where version.Status == TemplateVersionStatus.Published
                join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                orderby methodology.Id, version.Id, use.Id
                select new
                {
                    IsScript = version.Engine == MethodologyEngine.Script,
                    Row = new MethodologyRegistryReadRow(
                        methodology.Id,
                        methodology.Code,
                        version.Id,
                        use.RegistryDefId,
                        use.FormulaCode ?? string.Empty,
                        db.MethodologyFormulas
                            .Where(f => f.MethodologyVersionId == version.Id && f.Code == use.FormulaCode)
                            .Select(f => f.Expression)
                            .FirstOrDefault())
                    {
                        NumericMode = version.NumericMode,
                        IsLibrary = methodology.Kind == MethodologyKind.Library,
                        IsModuleLevel = version.Level == CalculationLevel.Module,
                    },
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var scripts = rows.Where(r => r.IsScript).Select(r => r.Row.MethodologyVersionId).Distinct().ToList();
        if (scripts.Count == 0)
        {
            return [.. rows.Select(r => r.Row)];
        }

        var texts = (await IdPortions.ReadAsync(
                scripts,
                portion => db.MethodologyVersions
                    .AsNoTracking()
                    .Where(v => portion.Contains(v.Id))
                    .Select(v => new { v.Id, v.ScriptText }),
                ct)
            .ConfigureAwait(false))
            .ToDictionary(v => v.Id, v => v.ScriptText);
        return
        [
            .. rows.Select(r => r.IsScript
                ? r.Row with { ScriptText = texts.GetValueOrDefault(r.Row.MethodologyVersionId) }
                : r.Row),
        ];
    }

    /// <summary>
    /// Collation of the text marker <c>DOCVALUE</c>: <c>UPPER(text)</c> in binary — case-insensitive regardless of the database collation.
    /// </summary>
    /// <remarks>
    /// ⚠ b25: a linguistic <c>LIKE '%…%'</c> (<c>CI_AS</c>) — 35 µs per formula (105 thousand formulas of the live copy: 3.6 s CPU), binary over
    /// <c>UPPER</c> — 2.5 µs (0.27 s). The function name is ASCII only, so the answer is the same.
    /// </remarks>
    internal const string BinaryCollation = "Latin1_General_BIN2";

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyRegistryReadRow>> ListSourceDocumentCandidatesAsync(CancellationToken ct)
    {
        var formulas = await (
                from formula in db.MethodologyFormulas.AsNoTracking()
                where EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(formula.Expression), BinaryCollation), "%DOCVALUE%")
                join version in db.MethodologyVersions.AsNoTracking() on formula.MethodologyVersionId equals version.Id
                where version.Status == TemplateVersionStatus.Published && version.Engine != MethodologyEngine.Script
                join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                orderby methodology.Id, version.Id, formula.Code
                select new MethodologyRegistryReadRow(
                    methodology.Id, methodology.Code, version.Id, 0, formula.Code, formula.Expression))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var scripts = await (
                from version in db.MethodologyVersions.AsNoTracking()
                where version.Status == TemplateVersionStatus.Published && version.Engine == MethodologyEngine.Script
                      && version.ScriptText != null
                      && EF.Functions.Like(EF.Functions.Collate(EcrDbContext.SqlUpper(version.ScriptText), BinaryCollation), "%DOCVALUE%")
                join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                orderby methodology.Id, version.Id
                select new MethodologyRegistryReadRow(methodology.Id, methodology.Code, version.Id, 0, string.Empty, null)
                {
                    ScriptText = version.ScriptText,
                    NumericMode = version.NumericMode,
                    IsLibrary = methodology.Kind == MethodologyKind.Library,
                    IsModuleLevel = version.Level == CalculationLevel.Module,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. formulas, .. scripts];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MethodologyBindingRow>> ListBindingsAsync(CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join methodology in db.Methodologies.AsNoTracking() on binding.MethodologyId equals methodology.Id
                orderby binding.Id
                select new MethodologyBindingRow(
                    binding.Id, methodology.Id, methodology.Code, binding.TableDefId, binding.ColumnDefId, binding.OutputCode))
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
