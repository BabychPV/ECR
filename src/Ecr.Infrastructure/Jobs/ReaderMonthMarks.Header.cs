// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.Header.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The header of a document changed. It belongs to every month, and any formula or methodology of any sheet may read it, so every sheet is
/// marked: a mark in vain goes with the calculation that the change queues. Which formulas hold an old number is worked out from their graph by
/// <c>OldNumbersRead</c>.
/// </summary>
public sealed partial class ReaderMonthMarks : IDocumentMonthMarks
{
    private sealed record SheetOfInstance(int PeriodKey, int SheetDefId, bool OfYear);

    /// <inheritdoc />
    /// <remarks>
    /// One read (a seek per month) and the statements of <see cref="OutOfDateMarks"/> for all months together. A year layout may keep the
    /// tables of a sheet in the first month only: there a sheet of the year counts in each of its months.
    /// </remarks>
    public async Task OnHeaderChangedAsync(long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return;
        }

        var asked = periodKeys.Select(p => p / 100).Distinct().SelectMany(y => Enumerable.Range(1, 12).Select(m => (y * 100) + m))
            .Union(periodKeys).Order();
        var sheets = await db.Database
            .SqlQuery<SheetOfInstance>(
                $"""
                SELECT DISTINCT i.PeriodKey AS PeriodKey, t.SheetDefId AS SheetDefId,
                       CAST(IIF(v.Layout = {(byte)TemplateLayout.YearWithMonthColumns}, 1, 0) AS bit) AS OfYear
                  FROM OPENJSON({JsonSerializer.Serialize(asked)}) WITH (p int '$') AS k
                  JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = k.p
                  JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                 WHERE i.DocumentId = {documentId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var marks = periodKeys
            .SelectMany(p => sheets
                .Where(s => s.PeriodKey == p || (s.OfYear && s.PeriodKey / 100 == p / 100))
                .Select(s => new OutOfDateMarks.SheetMonth(documentId, p, s.SheetDefId)))
            .Distinct()
            .ToList();
        if (marks.Count > 0)
        {
            await OutOfDateMarks.MarkAsync(db, clock, projectId, marks, CellChangeOrigins.HeaderChanged, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Only the renamed sheet is marked: which formulas of other sheets hold a number made from the old name is worked out by <c>OldNumbersRead</c>. A run asked
    /// for this one sheet is made a run of the document (<c>RecalculationJob.OtherSheetIsMarkedAsync</c>), so the mark goes together with its readers' old numbers.
    /// </remarks>
    public async Task OnSheetNameChangedAsync(
        long documentId, int projectId, IReadOnlyCollection<(int PeriodKey, int SheetDefId)> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        if (sheets.Count > 0)
        {
            await OutOfDateMarks
                .MarkAsync(
                    db, clock, projectId, [.. sheets.Distinct().Select(s => new OutOfDateMarks.SheetMonth(documentId, s.PeriodKey, s.SheetDefId))],
                    CellChangeOrigins.SheetNameChanged, ct)
                .ConfigureAwait(false);
        }
    }
}
