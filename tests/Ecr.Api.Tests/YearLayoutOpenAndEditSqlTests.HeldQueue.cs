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
    }

    [Theory]
    [InlineData(Change.Cell, HeldEnqueue.End.Queued)]
    [InlineData(Change.Cell, HeldEnqueue.End.Failed)]
    [InlineData(Change.Cell, HeldEnqueue.End.Cancelled)]
    [InlineData(Change.Import, HeldEnqueue.End.Queued)]
    [InlineData(Change.Import, HeldEnqueue.End.Failed)]
    [InlineData(Change.NewRow, HeldEnqueue.End.Queued)]
    [InlineData(Change.NewRow, HeldEnqueue.End.Failed)]
    [InlineData(Change.DeletedRow, HeldEnqueue.End.Queued)]
    [InlineData(Change.DeletedRow, HeldEnqueue.End.Failed)]
    [InlineData(Change.Header, HeldEnqueue.End.Queued)]
    [InlineData(Change.Header, HeldEnqueue.End.Failed)]
    [InlineData(Change.Header, HeldEnqueue.End.Cancelled)]
    [InlineData(Change.SheetName, HeldEnqueue.End.Queued)]
    [InlineData(Change.SheetName, HeldEnqueue.End.Failed)]
    [Trait("Requirement", "fx-memory-queue-pending")]
    public async Task Change_holds_the_month_until_its_recalculation_is_over(Change change, HeldEnqueue.End end)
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
                var roleId = await (
                        from user in db.Users
                        where user.UserName == s.UserName
                        join assignment in db.RoleAssignments on user.Id equals assignment.UserId
                        select assignment.RoleId)
                    .SingleAsync().ConfigureAwait(false);
                db.RolePermissions.Add(new RolePermission(roleId, "Document.Create"));
                break;
            default:
                break;
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The request of the change; what it needs to know is read before.</summary>
    private static async Task<Func<CancellationToken, Task<HttpResponseMessage>>> RequestAsync(
        EcrApiFactory app, HttpClient client, Scenario s, Change change)
    {
        var document = $"/api/v1/documents/{s.Doc.DocumentId}";
        switch (change)
        {
            case Change.Cell:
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
