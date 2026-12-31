// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.ShownVersion.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F381: permits of a row and of the header and the division of a month are addressed by the codes of columns and fields, like cells. From a page
/// of another version of the template they are refused as a whole; with the version the data is on they are taken.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    private static readonly decimal?[] NoPartsYet = [null, null];
    private static readonly decimal[] TwoParts = [5m, 9m];

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    [InlineData("add to a row")]
    [InlineData("undo of a row")]
    [InlineData("add to the header")]
    [InlineData("undo of the header")]
    [InlineData("divide a month")]
    public async Task A_permit_change_from_a_page_of_another_version_is_refused_and_writes_nothing(string change)
    {
        var ofHeader = change.EndsWith("header", StringComparison.Ordinal);
        var s = await ArrangeAsync(rowBase: ofHeader ? null : "year").ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        if (!change.StartsWith("add", StringComparison.Ordinal))
        {
            // A client that says nothing about its version is served as before.
            using var added = await SendAsync("add to " + (ofHeader ? "the header" : "a row"), null).ConfigureAwait(true);
            Assert.True(added.StatusCode == HttpStatusCode.OK, $"{added.StatusCode}: {app.ErrorsText}");
        }

        var own = s.Document!.TemplateVersionId;
        var before = await StateAsync().ConfigureAwait(true);

        using var refused = await SendAsync(change, own + 100_000).ConfigureAwait(true);
        var body = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{refused.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(DocumentStructure.StructureChangedKey, JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Equal(before, await StateAsync().ConfigureAwait(true));

        using var taken = await SendAsync(change, own).ConfigureAwait(true);
        Assert.True(taken.StatusCode == HttpStatusCode.OK, $"{taken.StatusCode}: {await taken.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.NotEqual(before, await StateAsync().ConfigureAwait(true));

        async Task<(int Segments, int Parts, decimal? Number)> StateAsync()
            => (await SegmentCountAsync(s).ConfigureAwait(false), await PartCountAsync(s).ConfigureAwait(false), await CellAsync(s).ConfigureAwait(false));

        async Task<HttpResponseMessage> SendAsync(string what, int? templateVersionId) => what switch
        {
            "add to a row" => await PostAsync("rows", new
            {
                tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode, registryEntryId = s.MidJanId,
                validFrom = "2026-01-15", templateVersionId,
            }).ConfigureAwait(false),
            "undo of a row" => await PostAsync(
                "rows/undo", new { tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode, templateVersionId }).ConfigureAwait(false),
            "add to the header" => await PostAsync(
                "header", new { fieldCode = HeaderCode, registryEntryId = s.MidJanId, validFrom = "2026-01-15", periodKey = 202601, templateVersionId }).ConfigureAwait(false),
            "undo of the header" => await PostAsync("header/undo", new { fieldCode = HeaderCode, templateVersionId }).ConfigureAwait(false),
            _ => await client.PutAsJsonAsync(new Uri($"{Base(s)}/splits", UriKind.Relative), new
            {
                periodKey = 202601,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.DataColumnCode,
                        baseVersion = await RowVersionAsync(s).ConfigureAwait(false), parts = TwoParts, expectedParts = NoPartsYet,
                        templateVersionId,
                    },
                },
            }).ConfigureAwait(false),
        };

        Task<HttpResponseMessage> PostAsync(string path, object request)
            => client.PostAsJsonAsync(new Uri($"{Base(s)}/{path}", UriKind.Relative), request);
    }
}
