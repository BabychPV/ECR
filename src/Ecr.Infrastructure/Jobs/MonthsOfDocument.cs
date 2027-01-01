// src/Ecr.Infrastructure/Jobs/MonthsOfDocument.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>The months of a year in which a document has tables, each with the template versions they are of.</summary>
internal static class MonthsOfDocument
{
    /// <summary>One command: a seek for each month of the calendar.</summary>
    /// <remarks>The index begins with the month, so a range over the year reads the tables of every document: 4,848 pages among 1,000 documents.</remarks>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<MonthOnVersion>> ReadAsync(EcrDbContext db, long documentId, int year, CancellationToken ct)
        => (await ReadCalendarAsync(db, documentId, year, ct).ConfigureAwait(false)).Months;

    /// <summary>
    /// <see cref="ReadAsync"/>, and the months of the calendar in which the document has no table yet: nobody has opened them (F441). One command too.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(List<MonthOnVersion> Months, List<int> NeverOpened)> ReadCalendarAsync(
        EcrDbContext db, long documentId, int year, CancellationToken ct)
    {
        var (first, last) = ((year * 100) + 1, (year * 100) + 99);
        var rows = await db.Database
            .SqlQuery<MonthOfCalendar>($"""
                SELECT DISTINCT p.PeriodKey, s.TemplateVersionId, CAST(IIF(o.PeriodKind = {(byte)PeriodKind.Monthly}, 1, 0) AS bit) AS IsMonth
                  FROM doc.Document AS d
                 INNER LOOP JOIN doc.Project AS o ON o.Id = d.ProjectId
                 INNER LOOP JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {first} AND {last}
                 LEFT LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                 LEFT JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                 LEFT JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 WHERE d.Id = {documentId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return (
            [.. rows.Where(r => r.TemplateVersionId is not null).Select(r => new MonthOnVersion(r.PeriodKey, r.TemplateVersionId!.Value, r.IsMonth))],
            [.. rows.Where(r => r.TemplateVersionId is null).Select(r => r.PeriodKey)]);
    }

    private sealed record MonthOfCalendar(int PeriodKey, int? TemplateVersionId, bool IsMonth);
}

/// <summary>A line of <see cref="MonthsOfDocument.ReadAsync"/>.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="TemplateVersionId">Version its tables are of.</param>
/// <param name="IsMonth">The project goes by months; the periods of any other keep all their numbers themselves, whatever the layout (F245).</param>
internal sealed record MonthOnVersion(int PeriodKey, int TemplateVersionId, bool IsMonth);
