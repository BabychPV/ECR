using System.Globalization;
using System.Net;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Results of a sheet copy that is deleted (<see cref="DeletedSheetCopyResultTests"/>).</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>A copy of a sheet is added, filled, calculated and deleted.</summary>
    /// <param name="recalculated">The month is recalculated after the deletion.</param>
    internal async Task DeletedSheetCopyAsync(bool recalculated)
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
        var tables = await JsonAsync(
            await owner.GetAsync(new Uri($"{document}/tables?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        var copyTable = tables.EnumerateArray()
            .Single(t => t.GetProperty("tableInstanceId").GetInt64() != s.Document.TableInstanceId)
            .GetProperty("tableInstanceId").GetInt64();
        await PatchCellAsync(app, owner, s with { Document = s.Document with { TableInstanceId = copyTable } }, 0, 7m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["14", "20"], await ReportedAsync(s).ConfigureAwait(true));

        using (var deleted = await owner.DeleteAsync(new Uri($"{document}/sheet-copies/{copyId}", UriKind.Relative)).ConfigureAwait(true))
        {
            Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, $"{(int)deleted.StatusCode}: {app.ErrorsText}");
        }

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        if (recalculated)
        {
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
            Assert.Equal(["20"], await ReportedAsync(s).ConfigureAwait(true));
            return;
        }

        // Either the numbers of the deleted copy are gone, or the results of the month say that they are old.
        var reported = await ReportedAsync(s).ConfigureAwait(true);
        var shown = await ShownAsync(u.Worker, s).ConfigureAwait(true);
        Assert.True(
            (reported.Count == 1 && reported[0] == "20") || shown.TrueForAll(r => r.EndsWith("Stale = True", StringComparison.Ordinal)),
            $"The copy is deleted, the report view gives {string.Join(", ", reported)}; the results panel: {string.Join("; ", shown)}");
    }

    /// <summary>Numbers of the month in the view that reports read.</summary>
    private static async Task<List<string>> ReportedAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        var values = await db.Database.SqlQuery<decimal>(
            $"SELECT CAST(Value AS decimal(18, 4)) AS Value FROM rpt.v_CalculationResult WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {s.PeriodKey}")
            .ToListAsync().ConfigureAwait(false);
        return [.. values.Order().Select(v => v.ToString("0.####", CultureInfo.InvariantCulture))];
    }
}
