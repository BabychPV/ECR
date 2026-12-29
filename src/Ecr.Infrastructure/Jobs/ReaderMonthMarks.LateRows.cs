// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LateRows.cs
using System.Text.Json;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <content>A21: a value typed into a row added after the approval of a month is no part of that month (<see cref="Application.Security.LateRowRule"/>).</content>
public sealed partial class ReaderMonthMarks
{
    /// <summary>The writer does not say which row it wrote.</summary>
    private const long UnknownRow = 0;

    /// <param name="Names">What a script calls the column.</param>
    /// <param name="Rows">Rows it was written in; none - not known.</param>
    private sealed record ColumnChange(ChangedNames Names, HashSet<(int PeriodKey, long RowId)> Rows);

    /// <summary>
    /// Marks the months of the year that read one of the columns in a row they have: a row counts only for those who read a column written in it.
    /// </summary>
    /// <remarks>
    /// Columns with the same readers are asked for together, and so are readers of columns written in the same rows: an edit of one row or of a block is
    /// one question, as it was. A further one is asked only for columns with other readers in other rows.
    /// </remarks>
    private async Task MarkYearAsync(
        long documentId, int year, MethodologyReaders readers, List<ColumnChange> changes, IReadOnlySet<int> except, CancellationToken ct)
    {
        var parts = new Dictionary<HashSet<int>, List<ColumnChange>>(HashSet<int>.CreateSetComparer());
        foreach (var change in changes)
        {
            var ofColumn = readers.Of(change.Names);
            if (ofColumn.Count == 0)
            {
                continue;
            }

            if (!parts.TryGetValue(ofColumn, out var same))
            {
                parts[ofColumn] = same = [];
            }

            same.Add(change);
        }

        var questions = new Dictionary<HashSet<(int PeriodKey, long RowId)>, ChangedNames>(HashSet<(int PeriodKey, long RowId)>.CreateSetComparer());
        foreach (var part in parts.Values)
        {
            // One column whose rows are not known: then no month can be left out for the others.
            HashSet<(int PeriodKey, long RowId)> rows = part.Exists(c => c.Rows.Count == 0) ? [] : [.. part.SelectMany(c => c.Rows)];
            if (!questions.TryGetValue(rows, out var names))
            {
                questions[rows] = names = new ChangedNames { UnknownReadsMonths = part[0].Names.UnknownReadsMonths };
            }

            part.ForEach(c => names.Add(c.Names));
        }

        var marked = new HashSet<(int, int)>();
        foreach (var (rows, names) in questions)
        {
            await MarkAsync(documentId, (year * 100) + 1, (year * 100) + 99, readers, names, except, ct, marked, rows).ConfigureAwait(false);
        }

        await MarkByTablesAsync(documentId, year, readers, changes, except, marked, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The months whose scripts take a changed month column from a table they read by name: the text says for which months they take it. Months with the
    /// same readers are one question.
    /// </summary>
    private async Task MarkByTablesAsync(
        long documentId, int year, MethodologyReaders readers, IReadOnlyCollection<ColumnChange> changes, IReadOnlySet<int> except,
        HashSet<(int, int)> marked, CancellationToken ct)
    {
        if (!changes.Any(c => c.Names.HasMonthsOfTables))
        {
            return;
        }

        // One change whose rows are not known: then any added or deleted row may be the one.
        var written = changes.SelectMany(c => c.Rows).ToHashSet();
        var known = changes.All(c => c.Rows.Count > 0) && written.All(r => r.RowId != UnknownRow);
        var since = await AddedOrDeletedRows.ReadAsync(db, readers, [.. changes.Select(c => c.Names)], documentId, year, known ? written : null, ct).ConfigureAwait(false);
        var groups = new Dictionary<HashSet<int>, (HashSet<int> Months, List<ColumnChange> Changes)>(HashSet<int>.CreateSetComparer());
        foreach (var month in Enumerable.Range(1, 12).Where(m => !except.Contains((year * 100) + m)))
        {
            var read = changes.Select(c => (Change: c, Readers: readers.OfTablesIn(c.Names, month, since))).Where(c => c.Readers.Count > 0).ToList();
            if (read.Count == 0)
            {
                continue;
            }

            HashSet<int> all = [.. read.SelectMany(r => r.Readers)];
            if (!groups.TryGetValue(all, out var group))
            {
                groups[all] = group = ([], []);
            }

            group.Months.Add((year * 100) + month);
            group.Changes.AddRange(read.Select(r => r.Change).Where(c => !group.Changes.Contains(c)));
        }

        foreach (var (methodologies, (months, read)) in groups)
        {
            HashSet<(int PeriodKey, long RowId)> rows = read.Exists(c => c.Rows.Count == 0) ? [] : [.. read.SelectMany(c => c.Rows)];
            HashSet<int> others = [.. except, .. Enumerable.Range((year * 100) + 1, 12).Where(m => !months.Contains(m))];
            await MarkMethodologiesAsync(documentId, months.Min(), months.Max(), readers, methodologies, others, marked, rows, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Those of the months that have none of the rows: the sheet of each row is approved there, and the approval is older than the row and than its mirror in
    /// the month. An approval with an unknown mark, a row of the template and a row that is not found leave the month out of the answer.
    /// </summary>
    /// <remarks>Price: one command, and only when a mark is about to be written; the rows and the months are sought by their keys.</remarks>
    private async Task<HashSet<int>> MonthsWithoutAsync(
        long documentId, List<int> months, HashSet<(int PeriodKey, long RowId)> rows, CancellationToken ct)
        => (await db.Database
            .SqlQuery<int>(
                $"""
                SELECT m.PeriodKey AS Value
                  FROM OPENJSON({JsonSerializer.Serialize(months)}) WITH (PeriodKey int '$') AS m
                 WHERE NOT EXISTS (
                       SELECT 1
                         FROM OPENJSON({JsonSerializer.Serialize(rows.Select(r => new { P = r.PeriodKey, R = r.RowId }))}) WITH (P int, R bigint) AS w
                         LEFT JOIN doc.TableRow AS r ON r.PeriodKey = w.P AND r.Id = w.R
                         LEFT JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                         LEFT JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                        WHERE NOT EXISTS (
                              SELECT 1
                                FROM wf.ApprovalState AS a
                                JOIN cfg.SheetDef AS s ON s.Id = a.SheetDefId
                                JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode <> {(byte)WorkflowMode.None}
                               WHERE a.DocumentId = {documentId} AND a.PeriodKey = m.PeriodKey AND a.SheetDefId = t.SheetDefId
                                 AND a.Status = {(byte)DocumentStatus.Approved}
                                 AND (a.SheetCopyId = i.SheetCopyId OR (a.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                                 AND r.RowDefId IS NULL AND r.Id > a.ApprovedRowMark
                                 AND NOT EXISTS (
                                     SELECT 1
                                       FROM doc.TableInstance AS o
                                       JOIN doc.TableRow AS h ON h.PeriodKey = o.PeriodKey AND h.TableInstanceId = o.Id
                                      WHERE o.PeriodKey = m.PeriodKey AND o.DocumentId = {documentId} AND o.TableDefId = i.TableDefId
                                        AND (o.SheetCopyId = i.SheetCopyId OR (o.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                                        AND h.RowKey = r.RowKey AND h.IsDeleted = 0 AND h.Id <= a.ApprovedRowMark)))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .ToHashSet();
}
