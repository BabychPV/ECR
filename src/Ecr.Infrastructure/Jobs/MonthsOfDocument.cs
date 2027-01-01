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
    public static Task<List<MonthOnVersion>> ReadAsync(EcrDbContext db, long documentId, int year, CancellationToken ct)
    {
        var (first, last) = ((year * 100) + 1, (year * 100) + 99);
        return db.Database
            .SqlQuery<MonthOnVersion>($"""
                SELECT DISTINCT p.PeriodKey, s.TemplateVersionId, CAST(IIF(o.PeriodKind = {(byte)PeriodKind.Monthly}, 1, 0) AS bit) AS IsMonth
                  FROM doc.Document AS d
                 INNER LOOP JOIN doc.Project AS o ON o.Id = d.ProjectId
                 INNER LOOP JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {first} AND {last}
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                 INNER JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                 INNER JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 WHERE d.Id = {documentId}
                """)
            .ToListAsync(ct);
    }

    /// <summary>
    /// F441: the months of the year in which the document has no table yet: nobody has opened them. Their formulas read the other months all the same.
    /// </summary>
    /// <remarks>A seek for each month of the calendar, as above. Asked only while a month is missing.</remarks>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<int>> NeverOpenedAsync(EcrDbContext db, long documentId, int year, CancellationToken ct)
    {
        var (first, last) = ((year * 100) + 1, (year * 100) + 99);
        return db.Database
            .SqlQuery<int>($"""
                SELECT p.PeriodKey AS Value
                  FROM doc.Document AS d
                 INNER JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {first} AND {last}
                 WHERE d.Id = {documentId}
                   AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS i WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id)
                """)
            .ToListAsync(ct);
    }
}

/// <summary>A line of <see cref="MonthsOfDocument.ReadAsync"/>.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="TemplateVersionId">Version its tables are of.</param>
/// <param name="IsMonth">The project goes by months; the periods of any other keep all their numbers themselves, whatever the layout (F245).</param>
internal sealed record MonthOnVersion(int PeriodKey, int TemplateVersionId, bool IsMonth);
