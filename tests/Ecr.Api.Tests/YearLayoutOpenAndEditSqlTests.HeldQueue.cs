using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-memory-queue-pending: with the queue in memory the job is queued after the commit of the change. Until then, and also when it cannot
/// be queued, the month may not be approved with the old numbers.
/// </summary>
public sealed partial class YearLayoutOpenAndEditSqlTests
{
    /// <summary>What a person changes.</summary>
    public enum Change
    {
        /// <summary>A cell.</summary>
        Cell,

        /// <summary>A workbook is applied.</summary>
        Import,

        /// <summary>A new row; a column has a default value, so the totals change.</summary>
        NewRow,

        /// <summary>A row is deleted.</summary>
        DeletedRow,

        /// <summary>A field of the header.</summary>
        Header,

        /// <summary>The name of a sheet whose formula shows it.</summary>
        SheetName,

        /// <summary>A cell of a closed month outside the window of the project, by an administrator of everything (AC-45).</summary>
        CellOfClosedMonth,
    }

    [Theory]
    [InlineData(Change.Cell, HeldEnqueueEnd.Queued)]
    [InlineData(Change.Cell, HeldEnqueueEnd.Failed)]
    [InlineData(Change.Cell, HeldEnqueueEnd.Cancelled)]
    [InlineData(Change.Import, HeldEnqueueEnd.Queued)]
    [InlineData(Change.Import, HeldEnqueueEnd.Failed)]
    [InlineData(Change.NewRow, HeldEnqueueEnd.Queued)]
    [InlineData(Change.NewRow, HeldEnqueueEnd.Failed)]
    [InlineData(Change.DeletedRow, HeldEnqueueEnd.Queued)]
    [InlineData(Change.DeletedRow, HeldEnqueueEnd.Failed)]
    [InlineData(Change.Header, HeldEnqueueEnd.Queued)]
    [InlineData(Change.Header, HeldEnqueueEnd.Failed)]
    [InlineData(Change.Header, HeldEnqueueEnd.Cancelled)]
    [InlineData(Change.SheetName, HeldEnqueueEnd.Queued)]
    [InlineData(Change.SheetName, HeldEnqueueEnd.Failed)]
    [InlineData(Change.CellOfClosedMonth, HeldEnqueueEnd.Queued)]
    [InlineData(Change.CellOfClosedMonth, HeldEnqueueEnd.Failed)]
    [Trait("Requirement", "fx-memory-queue-pending")]
    public async Task Change_holds_the_month_until_its_recalculation_is_over(Change change, HeldEnqueueEnd end)
    {
        var s = await ArrangeImportAsync(Shape.Year).ConfigureAwait(true);
        try
        {
            await PrepareAsync(s, change).ConfigureAwait(true);
            var gate = new HeldEnqueue.Gate();
            using var app = new EcrApiFactory(sql) { ExtraServices = services => HeldEnqueue.Register(services, gate) };
            using var client = await SignInAsync(app, s).ConfigureAwait(true);
            var request = await RequestAsync(app, client, s, change).ConfigureAwait(true);

            await HeldEnqueue.AssertHoldsAsync(app, gate, end, $"doc{s.Doc.DocumentId}-", (s.Doc.DocumentId, Nov), request).ConfigureAwait(true);

            // A recalculation that is queued and then refuses the closed month calculates nothing.
            await using var db = s.Builder.CreateContext();
            var states = await db.JobProgresses.AsNoTracking().Where(j => j.DocumentId == s.Doc.DocumentId)
                .Select(j => $"{j.JobId} {j.State} {j.Error}").ToListAsync().ConfigureAwait(true);
            Assert.True(states.TrueForAll(j => !j.Contains(" Failed", StringComparison.Ordinal)), string.Join('\n', states));
        }
        finally
        {
            await CleanUpAsync(s).ConfigureAwait(true);
        }
    }

    private static async Task PrepareAsync(Scenario s, Change change)
    {
        await using var db = s.Builder.CreateContext();
        switch (change)
        {
            case Change.NewRow:
                var shared = s.Ids["Shared"];
                await db.ColumnDefs.Where(c => c.Id == shared)
                    .ExecuteUpdateAsync(c => c.SetProperty(x => x.DefaultValue, "1")).ConfigureAwait(false);
                break;
            case Change.Header:
                db.HeaderFieldDefs.Add(new HeaderFieldDef(
                    s.Doc.TemplateVersionId, EcrCode.Create("NOTE"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Note" }), 1, CellDataType.String));
                break;
            case Change.SheetName:
                (await db.SheetDefs.SingleAsync(x => x.Id == s.Doc.SheetDefId).ConfigureAwait(false)).SetCopyable(true);
                var formula = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "SHEETNAME()", ExpressionDialect.Template);
                formula.AssignColumn(s.Ids["F11"]);
                db.FormulaDefs.Add(formula);
                db.RolePermissions.Add(new RolePermission(await RoleAsync().ConfigureAwait(false), "Document.Create"));
                break;
            case Change.CellOfClosedMonth:
                // The project is a draft: it has no window, so nobody but this administrator may recalculate a closed month.
                Assert.Equal(ProjectStatus.Draft, await db.Projects.Where(p => p.Id == s.Doc.ProjectId).Select(p => p.Status).SingleAsync().ConfigureAwait(false));
                (await db.Periods.SingleAsync(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == Nov).ConfigureAwait(false))
                    .AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
                db.RolePermissions.Add(
                    new RolePermission(await RoleAsync().ConfigureAwait(false), Ecr.Application.Security.AccessProfile.AdministerAllPermission));
                break;
            default:
                break;
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        Task<int> RoleAsync()
            => (from user in db.Users
                where user.UserName == s.UserName
                join assignment in db.RoleAssignments on user.Id equals assignment.UserId
                select assignment.RoleId).SingleAsync();
    }

    /// <summary>The request of the change; what it needs to know is read before.</summary>
    private static async Task<Func<CancellationToken, Task<HttpResponseMessage>>> RequestAsync(
        EcrApiFactory app, HttpClient client, Scenario s, Change change)
    {
        var document = $"/api/v1/documents/{s.Doc.DocumentId}";
        switch (change)
        {
            case Change.Cell:
            case Change.CellOfClosedMonth:
                var row = (await OpenAsync(client, s, Nov).ConfigureAwait(false))[s.RowKey];
                var instance = await InstanceAsync(s, Nov).ConfigureAwait(false);
                return ct => client.PatchAsJsonAsync(
                    new Uri($"{document}/cells", UriKind.Relative),
                    new
                    {
                        tableInstanceId = instance,
                        periodKey = Nov,
                        origin = "UserEdit",
                        rows = new[]
                        {
                            new
                            {
                                rowKey = s.RowKey,
                                baseVersion = row.GetProperty("rowVersion").GetString(),
                                cells = new[]
                                {
                                    new { columnCode = s.Codes["M11"], value = "50", expected = new { value = Seen(row, s.Codes["M11"]) } },
                                },
                            },
                        },
                    },
                    ct);
            case Change.Import:
                using (var book = await ExportAsync(app, s, Nov).ConfigureAwait(false))
                {
                    BookCell(book, s, "M11").Value = 60;
                    var preview = await PreviewAsync(client, app, s, book).ConfigureAwait(false);
                    return ct => client.PostAsJsonAsync(
                        new Uri($"{document}/import/apply", UriKind.Relative),
                        new { previewToken = preview.GetProperty("previewToken").GetString() }, ct);
                }

            case Change.NewRow:
                var target = await InstanceAsync(s, Nov).ConfigureAwait(false);
                return ct => client.PostAsJsonAsync(
                    new Uri($"{document}/rows", UriKind.Relative), new { tableInstanceId = target, rowKey = "ADDED" }, ct);
            case Change.DeletedRow:
                var from = await InstanceAsync(s, Nov).ConfigureAwait(false);
                return ct => client.DeleteAsync(new Uri($"{document}/tables/{from}/rows/{s.RowKey}", UriKind.Relative), ct);
            case Change.Header:
                var header = JsonDocument.Parse(
                    await client.GetStringAsync(new Uri($"{document}/header", UriKind.Relative)).ConfigureAwait(false)).RootElement;
                return ct => client.PatchAsJsonAsync(
                    new Uri($"{document}/header", UriKind.Relative),
                    new
                    {
                        fields = new[] { new { code = "NOTE", value = (object)"new", isEmpty = false } },
                        baseVersion = header.GetProperty("version").GetString(),
                    },
                    ct);
            case Change.SheetName:
                return ct => client.PutAsJsonAsync(
                    new Uri($"{document}/sheets/{s.Doc.SheetDefId}/name", UriKind.Relative),
                    new { nameL10n = new Dictionary<string, string> { ["en"] = "New name", ["ru"] = "New name", ["kz"] = "New name" } }, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }
}
