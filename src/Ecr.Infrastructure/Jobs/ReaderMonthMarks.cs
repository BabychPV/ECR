// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-common-column-freshness: a value of one month that other months read got a new value, so the results of those months are out of date.
/// </summary>
/// <remarks>
/// <para>
/// In a year layout a common column is kept, and journalled, under the first month of the year. "The results are out of date" compares a
/// month with its OWN journal, so November was submitted with the number of a methodology calculated from the old value whenever no
/// automatic recalculation followed (the setting is off, the document is over the row limit, the job failed).
/// </para>
/// <para>
/// The fact is written once, at the edit, as a mark of <see cref="OutOfDateMarks"/>. The list, the card, "Check" and the submission read
/// the marks already, so none of them has a rule of its own and none of them reads more. Which months read the value is decided by
/// <see cref="MethodologyReaders"/>, the rule of the automatic recalculation.
/// </para>
/// <para>
/// Two places call it. <see cref="AuditWriter"/>: a person or an import wrote a common column, in the transaction of the edit.
/// <see cref="EditAutoRecalculation"/>, after the formulas and whatever the setting says: a formula wrote a common column or a cell of
/// another month, and month columns that a script reads for another month (looked for there, not in every edit of a month).
/// </para>
/// </remarks>
public sealed class ReaderMonthMarks(
    EcrDbContext db, IClock clock, ITemplateLayoutRegistry? layouts = null, IScriptRuntimeStore? scripts = null,
    // Remembers the columns that no other month reads: an edit of a month then asks nothing. Without it every edit asks.
    IMemoryCache? memory = null, CacheLifetimes? lifetimes = null)
{
    private sealed record WrittenColumn(int Id, string Code, string TableCode, bool IsCommon, bool Frozen);

    private sealed record CurrentMonth(int ProjectId, int PeriodKey, DateTime StartedAt);

    private sealed record MarkedSheet(int PeriodKey, int SheetDefId);

    /// <summary>Marks the months that read the common columns just written; call it in the transaction of the edit.</summary>
    /// <param name="edited">Written cells: document, month they are kept under, column.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task OnInputsWrittenAsync(
        IEnumerable<(long DocumentId, int PeriodKey, int ColumnDefId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        if (layouts is not { HasAny: true })
        {
            return;
        }

        foreach (var page in edited.Distinct().ToLookup(e => (e.DocumentId, e.PeriodKey), e => e.ColumnDefId))
        {
            var common = await CommonColumnsAsync(page, ct).ConfigureAwait(false);
            if (common.Count == 0)
            {
                continue;
            }

            var changed = new ChangedNames();
            changed.Codes.UnionWith(common.Select(c => c.Code));
            changed.Tables.UnionWith(common.Select(c => c.TableCode));
            var year = page.Key.PeriodKey / 100;
            var readers = await MethodologyReaders.LoadAsync(db, page.Key.DocumentId, year, ct).ConfigureAwait(false);
            await MarkYearAsync(page.Key.DocumentId, year, readers, changed, new HashSet<int> { page.Key.PeriodKey }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The common columns of year versions among the written ones; the others are remembered and not asked for again.</summary>
    /// <remarks>
    /// The structure of a published version doesn't change. A draft is remembered no longer than its snapshot
    /// (<see cref="MetadataCache"/>).
    /// </remarks>
    private async Task<List<WrittenColumn>> CommonColumnsAsync(IEnumerable<int> columnIds, CancellationToken ct)
    {
        var ask = columnIds.Where(id => memory?.TryGetValue(NotCommonKey(id), out _) != true).ToList();
        if (ask.Count == 0)
        {
            return [];
        }

        var written = await db.Database
            .SqlQuery<WrittenColumn>(
                $"""
                SELECT c.Id AS Id, c.Code AS Code, t.Code AS TableCode,
                       CAST(IIF(c.IsMonthColumn = 0 AND v.Layout = {(byte)TemplateLayout.YearWithMonthColumns}, 1, 0) AS bit) AS IsCommon,
                       CAST(IIF(v.Status = {(byte)TemplateVersionStatus.Draft}, 0, 1) AS bit) AS Frozen
                  FROM OPENJSON({JsonSerializer.Serialize(ask)}) AS j
                  JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
                  JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var kept = lifetimes ?? CacheLifetimes.Default;
        foreach (var column in written.Where(c => !c.IsCommon))
        {
            var lifetime = column.Frozen ? kept.Metadata : kept.Revision;
            if (lifetime > TimeSpan.Zero)
            {
                memory?.Set(NotCommonKey(column.Id), true, lifetime);
            }
        }

        return written.FindAll(c => c.IsCommon);
    }

    private static string NotCommonKey(int columnId) => $"reader-months:not-common:{columnId}";

    /// <summary>Marks the calculated months of the year, except <paramref name="except"/>, on the sheets whose methodologies read the change.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="readers">What the methodologies of the document read.</param>
    /// <param name="changed">Changed columns.</param>
    /// <param name="except">Months whose own journal holds the edit.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task MarkYearAsync(
        long documentId, int year, MethodologyReaders readers, ChangedNames changed, IReadOnlySet<int> except, CancellationToken ct)
        => MarkAsync(documentId, (year * 100) + 1, (year * 100) + 99, readers, changed, except, ct);

    /// <summary>Marks one month: a formula wrote a column there that the methodologies of the month read.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="readers">What the methodologies of the document read.</param>
    /// <param name="changed">Changed columns.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task MarkMonthAsync(
        long documentId, int periodKey, MethodologyReaders readers, ChangedNames changed, CancellationToken ct)
        => MarkAsync(documentId, periodKey, periodKey, readers, changed, new HashSet<int>(), ct);

    private async Task MarkAsync(
        long documentId, int from, int to, MethodologyReaders readers, ChangedNames changed, IReadOnlySet<int> except, CancellationToken ct)
    {
        HashSet<int> methodologies = readers.Of(changed);
        if (methodologies.Count == 0)
        {
            return;
        }

        // A methodology that reads the RESULTS of one of these is calculated from the old value too, maybe on another sheet.
        if (scripts is not null)
        {
            methodologies = (await scripts.GetReaderClosureAsync([.. methodologies], ct).ConfigureAwait(false)).ToHashSet();
        }

        var months = (await CurrentMonthsAsync(documentId, from, to, ct).ConfigureAwait(false))
            .Where(m => !except.Contains(m.PeriodKey)).ToList();
        if (months.Count == 0)
        {
            return;
        }

        var tables = readers.TablesOf(methodologies);
        var sheets = await db.TableDefs.AsNoTracking().Where(t => tables.Contains(t.Id)).Select(t => t.SheetDefId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var marked = await AlreadyMarkedAsync(documentId, months, ct).ConfigureAwait(false);
        var missing = months.SelectMany(m => sheets.Select(s => new MarkedSheet(m.PeriodKey, s))).Where(m => !marked.Contains(m))
            .Select(m => new OutOfDateMarks.SheetMonth(documentId, m.PeriodKey, m.SheetDefId)).ToList();
        if (missing.Count > 0)
        {
            await OutOfDateMarks
                .MarkAsync(db, clock, months[0].ProjectId, missing, CellChangeOrigins.ReadByOtherMonth, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The months that have a current run, with the start of the newest one: a month never calculated has nothing to be out of date.</summary>
    private async Task<List<CurrentMonth>> CurrentMonthsAsync(long documentId, int from, int to, CancellationToken ct)
        => [.. (await db.Database
            .SqlQuery<CurrentMonth>(
                $"""
                SELECT d.ProjectId AS ProjectId, r.PeriodKey AS PeriodKey, MAX(r.StartedAt) AS StartedAt
                  FROM doc.Document AS d
                  JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                    ON r.ProjectId = d.ProjectId AND r.PeriodKey BETWEEN {from} AND {to} AND r.Status = N'Current'
                   AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)
                 WHERE d.Id = {documentId}
                 GROUP BY d.ProjectId, r.PeriodKey
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .Select(m => m with { StartedAt = DateTime.SpecifyKind(m.StartedAt, DateTimeKind.Utc) })];

    /// <summary>The sheets that have such a mark since their last run: one says it all, a hundred edits of a column don't write a hundred.</summary>
    /// <remarks>
    /// ⛔ Only while no calculation waits or runs. A run counts from its start, but its row appears later: a mark older than a run that has
    /// started and is not seen yet would be taken for a valid one, and the edit after the start of that run would be lost.
    /// </remarks>
    private async Task<HashSet<MarkedSheet>> AlreadyMarkedAsync(long documentId, List<CurrentMonth> months, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(months.Select(m => new { p = m.PeriodKey, s = m.StartedAt }));
        return (await db.Database
            .SqlQuery<MarkedSheet>(FormattableStringFactory.Create(
                """
                SELECT DISTINCT rc.PeriodKey AS PeriodKey, t.SheetDefId AS SheetDefId
                  FROM OPENJSON({0}) WITH (p int, s datetime2(7)) AS m
                  JOIN aud.RowChange AS rc ON rc.DocumentId = {1} AND rc.PeriodKey = m.p AND rc.ChangedAt > m.s AND rc.Origin = {2}
                  JOIN cfg.TableDef AS t ON t.Id = rc.TableDefId
                 WHERE NOT EXISTS (SELECT 1 FROM itg.JobProgress AS j
                                    WHERE j.State IN ('Queued', 'Running') AND (j.Lane = {3} OR j.Lane IS NULL)
                                      AND (j.DocumentId = {1} OR j.DocumentId IS NULL))
                """,
                json, documentId, CellChangeOrigins.ReadByOtherMonth, JobLanes.Recalc))
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();
    }
}
