// src/Ecr.Infrastructure/Persistence/ChangedInputStore.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="IChangedInputStore"/>
/// <remarks>
/// The journal is read from the calculation on, by the index of the document and month; the column of every such edit is looked up, as the
/// freshness of a sheet does. A mark <see cref="CellChangeOrigins.ReadByOtherMonth"/> says that another month changed, not which value, and
/// may be written long after the edit. So the edits of the other months are asked for by <see cref="MethodologyReaders"/>, the rule that wrote
/// the mark: only a change of a column these methodologies read is named.
/// The journal keeps the ids of the version an entry was written on. After a move they are looked up among the ids of today
/// (<see cref="ColumnPathMapper"/>), by one more command, two with renames, and only when there is such an entry.
/// </remarks>
public sealed class ChangedInputStore(EcrDbContext db) : IChangedInputStore
{
    private static readonly string OwnMonthSql = $$"""
        WITH Entries AS (
            SELECT cd.TableDefId, c.ChangedAt, c.ChangedByUserId, c.Origin
              FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
              JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
             WHERE c.DocumentId = {0} AND c.PeriodKey = {1} AND c.ChangedAt > {2} AND c.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})
            UNION ALL
            SELECT rc.TableDefId, rc.ChangedAt, rc.ChangedByUserId, rc.Origin
              FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
             WHERE rc.DocumentId = {0} AND rc.PeriodKey = {1} AND rc.ChangedAt > {2} AND rc.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})),
        Ranked AS (
            SELECT e.TableDefId, e.ChangedAt, e.ChangedByUserId, e.Origin,
                   ROW_NUMBER() OVER (PARTITION BY e.TableDefId, CASE WHEN e.Origin = N'{{CellChangeOrigins.ReadByOtherMonth}}' THEN 1 ELSE 0 END
                                      ORDER BY e.ChangedAt DESC, e.ChangedByUserId) AS N
              FROM Entries AS e)
        SELECT r.TableDefId, r.ChangedAt, r.ChangedByUserId AS ByUserId, u.DisplayName AS ByName, r.Origin AS Cause
          FROM Ranked AS r
          LEFT JOIN sec.[User] AS u ON u.Id = r.ChangedByUserId
         WHERE r.N = 1
        """;

    private static readonly string OtherMonthsSql = $$"""
        SELECT x.PeriodKey, x.ColumnDefId, x.FirstAt, x.ChangedAt, x.ChangedByUserId AS ByUserId, u.DisplayName AS ByName
          FROM (SELECT c.PeriodKey, c.ColumnDefId, c.ChangedAt, c.ChangedByUserId,
                       MIN(c.ChangedAt) OVER (PARTITION BY c.PeriodKey, c.ColumnDefId) AS FirstAt,
                       ROW_NUMBER() OVER (PARTITION BY c.PeriodKey, c.ColumnDefId ORDER BY c.ChangedAt DESC, c.ChangedByUserId) AS N
                  FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(m)
                  JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                    ON c.DocumentId = {0} AND c.PeriodKey = {1} / 100 * 100 + k.m AND c.ChangedAt > {2}
                 WHERE c.PeriodKey <> {1} AND c.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})) AS x
          LEFT JOIN sec.[User] AS u ON u.Id = x.ChangedByUserId
         WHERE x.N = 1
        """;

    /// <remarks>
    /// ⛔ The versions of the results come first, each once: the order of the joins is as written (<see cref="StaleFormulaRegistries.ChangedReaders"/>), and
    /// joined to the results the uses of a version would be read again for every result.
    /// </remarks>
    private static readonly string RegistriesSql = $$"""
        SELECT rd.Id AS Id, rd.DataChangedAt AS ChangedAt
          FROM (SELECT u.RegistryDefId AS Id
                 FROM (SELECT DISTINCT cr.MethodologyVersionId AS VersionId, run.AsOf AS AsOf
                         FROM doc.Document AS d
                        CROSS APPLY (SELECT TOP (1) cur.Id, COALESCE(cur.InputsAsOfUtc, cur.StartedAt) AS AsOf
                                       FROM calc.CalculationRun AS cur WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                                      WHERE cur.ProjectId = d.ProjectId AND cur.PeriodKey = {1} AND cur.Status = N'Current'
                                        AND (cur.DocumentId IS NULL OR cur.DocumentId = d.Id)
                                        AND EXISTS (SELECT 1 FROM calc.CalculationResult AS has WITH (FORCESEEK, INDEX (IX_CalculationResult_DocRun))
                                                     WHERE has.PeriodKey = {1} AND has.DocumentId = d.Id AND has.CalculationRunId = cur.Id)
                                      ORDER BY cur.Id DESC) AS run
                         JOIN calc.CalculationResult AS cr WITH (FORCESEEK, INDEX (IX_CalculationResult_DocRun))
                           ON cr.PeriodKey = {1} AND cr.DocumentId = d.Id AND cr.CalculationRunId = run.Id
                         JOIN calc.MethodologyVersion AS mv ON mv.Id = cr.MethodologyVersionId
                         JOIN doc.TableInstance AS ti ON ti.PeriodKey = cr.PeriodKey AND ti.Id = cr.TableInstanceId AND ti.SheetCopyId IS NULL
                        WHERE d.Id = {0}
                          AND mv.MethodologyId IN (SELECT CAST(j.value AS int) FROM OPENJSON({2}) AS j)
                          AND ti.TableDefId IN (SELECT CAST(j.value AS int) FROM OPENJSON({3}) AS j)) AS calculated
                 JOIN cfg.RegistryUse AS u ON u.SourceKind = 1 AND u.SourceId = calculated.VersionId
                 JOIN cfg.RegistryDef AS changed ON changed.Id = u.RegistryDefId AND changed.DataChangedAt > calculated.AsOf
                UNION ALL
                {{StaleFormulaRegistries.OfTables("{0}", "{1}", "{4}")}}) AS found
          JOIN cfg.RegistryDef AS rd ON rd.Id = found.Id
         GROUP BY rd.Id, rd.DataChangedAt
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangedInput>> LastBySheetAsync(
        long documentId, int periodKey, DateTime since, IReadOnlyCollection<int>? tableDefIds, IReadOnlyCollection<int> methodologyIds,
        TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        ArgumentNullException.ThrowIfNull(snapshot);
        var sheetOf = snapshot.Sheets.SelectMany(s => s.Tables.Select(t => (TableId: t.Id, SheetId: s.Id))).ToDictionary(t => t.TableId, t => t.SheetId);
        var tables = await db.Database
            .SqlQuery<OwnTable>(FormattableStringFactory.Create(OwnMonthSql, documentId, periodKey, since))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var own = await OfTodayAsync(tables).ConfigureAwait(false);
        var marks = own.FindAll(o => o.Cause == CellChangeOrigins.ReadByOtherMonth);
        var found = own.Except(marks)
            .Select(o => new ChangedInput(o.SheetDefId, periodKey, DateTime.SpecifyKind(o.ChangedAt, DateTimeKind.Utc), Person(o.ByUserId), o.ByName, o.Cause)).ToList();
        if (marks.Count > 0)
        {
            found.AddRange(await OfOtherMonthsAsync(documentId, periodKey, since, marks, methodologyIds, snapshot, sheetOf, ct).ConfigureAwait(false));
        }

        return [.. found.OrderByDescending(f => f.ChangedAt).ThenBy(f => f.SheetDefId).ThenBy(f => f.PeriodKey)];

        // The last entry of each sheet, and the last mark of another month. A table that is not there today is no input of today.
        async Task<List<OwnMonth>> OfTodayAsync(List<OwnTable> entries)
        {
            var former = entries.Select(e => e.TableDefId).Where(id => !sheetOf.ContainsKey(id)).Distinct().ToList();
            var today = former.Count == 0
                ? new Dictionary<int, int>()
                : IdsOfToday(await new ColumnPathMapper(db).TableLineageAsync(former, documentId, ct).ConfigureAwait(false), sheetOf.ContainsKey);
            var wanted = tableDefIds?.ToHashSet();
            return
            [
                .. entries
                    .Select(e => (Entry: e, TableId: today.GetValueOrDefault(e.TableDefId, e.TableDefId)))
                    .Where(e => sheetOf.ContainsKey(e.TableId) && wanted?.Contains(e.TableId) != false)
                    .GroupBy(e => (SheetId: sheetOf[e.TableId], IsMark: e.Entry.Cause == CellChangeOrigins.ReadByOtherMonth))
                    .Select(g => (g.Key.SheetId, Last: g.Select(e => e.Entry).OrderByDescending(e => e.ChangedAt).ThenBy(e => e.ByUserId).First()))
                    .Select(g => new OwnMonth(g.SheetId, g.Last.ChangedAt, g.Last.ByUserId, g.Last.ByName, g.Last.Cause)),
            ];
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangedRegistry>> RegistriesAsync(
        long documentId, int periodKey, IReadOnlyCollection<int> methodologyIds, IReadOnlyCollection<int> resultTableDefIds,
        IReadOnlyCollection<int> formulaTableDefIds, CancellationToken ct)
    {
        var changed = await db.Database
            .SqlQuery<RegistryRow>(FormattableStringFactory.Create(
                RegistriesSql, documentId, periodKey, JsonSerializer.Serialize(methodologyIds), JsonSerializer.Serialize(resultTableDefIds),
                JsonSerializer.Serialize(formulaTableDefIds)))
            .ToDictionaryAsync(r => r.Id, r => DateTime.SpecifyKind(r.ChangedAt, DateTimeKind.Utc), ct)
            .ConfigureAwait(false);
        if (changed.Count == 0)
        {
            return [];
        }

        var ids = changed.Keys.ToList();
        var names = await db.RegistryDefs.AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new { r.Id, r.Code, r.NameL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. names.Select(r => new ChangedRegistry(r.Code, r.NameL10n, changed[r.Id])).OrderBy(r => r.Code, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangedRegistry>> RegistriesOfFormulasAsync(
        IReadOnlyCollection<string> codes, IReadOnlyCollection<int> formulaDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(formulaDefIds);
        if (codes.Count == 0 || formulaDefIds.Count == 0)
        {
            return [];
        }

        var changed = codes.ToList();
        var formulas = formulaDefIds.ToList();
        var found = await db.RegistryDefs.AsNoTracking()
            .Where(r => changed.Contains(r.Code) && r.DataChangedAt != null
                        && db.RegistryUses.Any(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.RegistryDefId == r.Id && formulas.Contains(u.SourceId)))
            .Select(r => new { r.Code, r.NameL10n, r.DataChangedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.Select(r => new ChangedRegistry(r.Code, r.NameL10n, DateTime.SpecifyKind(r.DataChangedAt!.Value, DateTimeKind.Utc))).OrderBy(r => r.Code, StringComparer.Ordinal)];
    }

    /// <summary>What changed in the other months, for the marks that say so.</summary>
    private async Task<List<ChangedInput>> OfOtherMonthsAsync(
        long documentId, int periodKey, DateTime since, List<OwnMonth> marks, IReadOnlyCollection<int> methodologyIds,
        TemplateVersionSnapshot snapshot, Dictionary<int, int> sheetOf, CancellationToken ct)
    {
        var edits = await db.Database
            .SqlQuery<OtherMonth>(FormattableStringFactory.Create(OtherMonthsSql, documentId, periodKey, since))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var former = edits.Select(e => e.ColumnDefId).Where(id => !snapshot.ColumnsById.ContainsKey(id)).Distinct().ToList();
        if (former.Count > 0)
        {
            var today = IdsOfToday(await new ColumnPathMapper(db).LineageAsync(former, documentId, ct).ConfigureAwait(false), snapshot.ColumnsById.ContainsKey);
            edits = [.. edits.Select(e => e with { ColumnDefId = today.GetValueOrDefault(e.ColumnDefId, e.ColumnDefId) })];
        }

        var readers = await MethodologyReaders.LoadAsync(db, documentId, periodKey / 100, ct).ConfigureAwait(false);
        var names = edits.Select(e => e.ColumnDefId).Distinct()
            .Select(id => (Id: id, Names: NamesOf(id)))
            .Where(c => c.Names is not null)
            .ToDictionary(c => c.Id, c => c.Names!);
        var rowsSince = await AddedOrDeletedRows.ReadAsync(db, readers, names.Values, documentId, periodKey / 100, rows: null, ct).ConfigureAwait(false);
        var read = names
            .Where(c => readers.Of(c.Value).Overlaps(methodologyIds) || readers.OfTablesIn(c.Value, periodKey % 100, rowsSince).Overlaps(methodologyIds))
            .Select(c => c.Key)
            .ToHashSet();
        var found = edits
            .Where(e => read.Contains(e.ColumnDefId))
            .GroupBy(e => (Sheet: sheetOf[snapshot.ColumnsById[e.ColumnDefId].TableDefId], e.PeriodKey))
            .Select(g => (g.Key, Last: g.OrderByDescending(e => e.ChangedAt).ThenBy(e => e.ByUserId).First()))
            .Select(g => new ChangedInput(
                g.Key.Sheet, g.Key.PeriodKey, DateTime.SpecifyKind(g.Last.ChangedAt, DateTimeKind.Utc), Person(g.Last.ByUserId), g.Last.ByName, CellChangeOrigins.ReadByOtherMonth))
            .ToList();

        // A later edit does not explain the mark, only one that was there when it was written.
        var newest = marks.MaxBy(m => m.ChangedAt)!;
        if (!edits.Exists(e => e.FirstAt <= newest.ChangedAt && read.Contains(e.ColumnDefId)))
        {
            found.Add(new ChangedInput(newest.SheetDefId, null, DateTime.SpecifyKind(newest.ChangedAt, DateTimeKind.Utc), null, null, CellChangeOrigins.ReadByOtherMonth));
        }

        return found;

        ChangedNames? NamesOf(int columnDefId)
        {
            if (!snapshot.ColumnsById.TryGetValue(columnDefId, out var column) || !sheetOf.ContainsKey(column.TableDefId))
            {
                return null;
            }

            var ofColumn = new ChangedNames();
            if (column.IsMonthColumn)
            {
                ofColumn.AddMonth(snapshot, column, byTable: false);
            }
            else
            {
                ofColumn.AddCode(snapshot, column);
            }

            return ofColumn;
        }
    }

    /// <summary>A former id → the id of today, where there is exactly one; the others are left out.</summary>
    private static Dictionary<int, int> IdsOfToday(IReadOnlyDictionary<int, IReadOnlyList<int>> lineage, Func<int, bool> isOfToday)
        => lineage
            .Select(l => (Former: l.Key, Today: l.Value.Where(isOfToday).Take(2).ToList()))
            .Where(l => l.Today.Count == 1)
            .ToDictionary(l => l.Former, l => l.Today[0]);

    private static int? Person(int? userId) => userId is 0 ? null : userId;

    private sealed record OwnTable(int TableDefId, DateTime ChangedAt, int? ByUserId, string? ByName, string Cause);

    private sealed record OwnMonth(int SheetDefId, DateTime ChangedAt, int? ByUserId, string? ByName, string Cause);

    private sealed record OtherMonth(int PeriodKey, int ColumnDefId, DateTime FirstAt, DateTime ChangedAt, int? ByUserId, string? ByName);

    private sealed record RegistryRow(int Id, DateTime ChangedAt);
}
