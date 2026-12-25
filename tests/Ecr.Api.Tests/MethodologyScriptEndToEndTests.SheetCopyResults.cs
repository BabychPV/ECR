using System.Globalization;
using System.Net;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Results of a sheet copy (<see cref="SheetCopyMethodologyResultTests"/>).</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>A copy of a sheet is added, filled, calculated and deleted.</summary>
    internal async Task SheetCopyResultsAsync()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            (await db.SheetDefs.SingleAsync(x => x.Id == s.Document.SheetDefId).ConfigureAwait(true)).SetCopyable(true);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "D").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);

        // The copy gets its table when the document is opened, and then a number of its own.
        var owner = await SignInAsync(app, ["Document.View", "Document.Create"], s, GrantLevel.Write).ConfigureAwait(true);
        var document = $"/api/v1/documents/{s.Document.DocumentId}";
        var copyId = (await JsonAsync(
                await owner.PostAsync(new Uri($"{document}/sheets/{s.Document.SheetDefId}/copies", UriKind.Relative), content: null).ConfigureAwait(true),
                HttpStatusCode.Created).ConfigureAwait(true))
            .GetProperty("sheetCopyId").GetInt64();
        await JsonAsync(
            await owner.GetAsync(new Uri($"{document}/tables?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        long copyTable;
        await using (var db = s.Builder.CreateContext())
        {
            copyTable = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == s.Document.DocumentId && i.SheetCopyId == copyId && i.TableDefId == s.Document.TableDefId)
                .Select(i => i.Id).SingleAsync().ConfigureAwait(true);
        }

        var copy = s with { Document = s.Document with { TableInstanceId = copyTable } };
        await PatchCellAsync(app, owner, copy, 0, 7m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);

        // The number of the copy is stored, the month is calculated after it, and only the original (10 * 2) has a result.
        Assert.Equal(7m, await SliceValueAsync(owner, copy, 0, s.ValueColumn).ConfigureAwait(true));
        Assert.Equal(("20", 0), await ReportedAsync(s).ConfigureAwait(true));

        using (var deleted = await owner.DeleteAsync(new Uri($"{document}/sheet-copies/{copyId}", UriKind.Relative)).ConfigureAwait(true))
        {
            Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, $"{(int)deleted.StatusCode}: {app.ErrorsText}");
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(("20", 0), await ReportedAsync(s).ConfigureAwait(true));
    }

    /// <summary>Numbers of the month in the view that reports read, and how many results of any run belong to another table than the original.</summary>
    private static async Task<(string Shown, int OfOtherTables)> ReportedAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        var shown = await db.Database.SqlQuery<decimal>(
                $"SELECT CAST(Value AS decimal(18, 4)) AS Value FROM rpt.v_CalculationResult WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {s.PeriodKey}")
            .ToListAsync().ConfigureAwait(false);
        var others = await db.Database.SqlQuery<int>(
                $"""
                 SELECT COUNT(*) AS Value FROM calc.CalculationResult
                  WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {s.PeriodKey} AND TableInstanceId <> {s.Document.TableInstanceId}
                 """)
            .SingleAsync().ConfigureAwait(false);
        return (string.Join(", ", shown.Order().Select(v => v.ToString("0.####", CultureInfo.InvariantCulture))), others);
    }
}
