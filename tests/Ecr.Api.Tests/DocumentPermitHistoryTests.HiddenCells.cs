using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The permit history follows the columns the reader sees in the table: a month cell he may not see is not listed, a row whose permit
/// cell he may not see is not listed either, and the answer says that something is missing (<c>hasHidden</c>). A year document:
/// the permit cell is owned by January, the split month is September. Synthetic data only.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    public enum HistoryReader
    {
        /// <summary>The whole year, every column.</summary>
        Full,

        /// <summary>The whole year without the September column.</summary>
        ColumnDenied,

        /// <summary>January only: the permit cell, not September.</summary>
        January,

        /// <summary>September only: the month cell, not the permit cell.</summary>
        September,
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, true, true)]
    [InlineData(HistoryReader.ColumnDenied, true, false)]
    [InlineData(HistoryReader.January, true, false)]
    [InlineData(HistoryReader.September, false, false)]
    public async Task History_lists_only_cells_the_reader_sees_and_says_when_some_are_missing(HistoryReader reader, bool row, bool month)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            using var app = YearApp(sql);
            using (var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await SplitSeptemberAsync(app, writer, s).ConfigureAwait(true);
            }

            using var client = await SignedInAsync(app, await HistoryReaderAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);
            var period = reader == HistoryReader.September ? YearSeptember : YearAnchor;
            var history = await HistoryOfAsync(app, client, s, period).ConfigureAwait(true);
            var text = history.GetRawText();

            Assert.Equal(row ? 1 : 0, history.GetProperty("rows").GetArrayLength());
            Assert.Equal(row, text.Contains("KZ-YL-B", StringComparison.Ordinal));
            Assert.Equal(row, text.Contains("addedBy", StringComparison.Ordinal));
            Assert.Equal(month, text.Contains(s.SepColumnCode, StringComparison.Ordinal));
            Assert.Equal(month, text.Contains("7.25", StringComparison.Ordinal));
            Assert.Equal(month, text.Contains("12.75", StringComparison.Ordinal));
            Assert.Equal(!month, history.TryGetProperty("hasHidden", out var hidden) && hidden.GetBoolean());
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>A month that still needs a split: counted for everyone, named only for a reader of its cell.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, true)]
    [InlineData(HistoryReader.ColumnDenied, false)]
    public async Task A_cell_to_split_is_counted_but_not_named_and_the_answer_to_adding_a_permit_follows_the_same_rule(
        HistoryReader reader, bool month)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            using var app = YearApp(sql);
            using (var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await WriteSeptemberAsync(app, writer, s).ConfigureAwait(true);
            }

            using var client = await SignedInAsync(app, await HistoryReaderAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);
            var added = await AddPermitBAsync(app, client, s).ConfigureAwait(true);
            Assert.Equal(month, added.Contains(s.SepColumnCode, StringComparison.Ordinal));

            var history = await HistoryOfAsync(app, client, s, YearAnchor).ConfigureAwait(true);
            Assert.Equal(1, history.GetProperty("cellsNeedingSplit").GetInt32());
            Assert.Equal(month, history.GetRawText().Contains(s.SepColumnCode, StringComparison.Ordinal));
            Assert.Equal(!month, history.TryGetProperty("hasHidden", out var hidden) && hidden.GetBoolean());
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    private static EcrApiFactory YearApp(SqlServerFixture sql, TimeSpan? templateWindow = null, bool databaseQueue = false)
    {
        // The year layout routes its months by itself, whatever the flag says.
        Environment.SetEnvironmentVariable(RoutingFlag, "false");
        try
        {
            var app = new EcrApiFactory(sql, revisionWindow: templateWindow)
            {
                Settings = databaseQueue ? new Dictionary<string, string> { ["Jobs:Queue:Mode"] = "Database" } : [],
            };
            _ = app.Services;
            return app;
        }
        finally
        {
            Environment.SetEnvironmentVariable(RoutingFlag, null);
        }
    }

    private static async Task<string> SentAsync(EcrApiFactory app, Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return body;
    }

    private static async Task<JsonElement> HistoryOfAsync(EcrApiFactory app, HttpClient client, YearScenario s, int period)
        => JsonDocument.Parse(await SentAsync(app, client.GetAsync(
            new Uri($"{Base(s.DocumentId)}?periodKey={period.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative)))
            .ConfigureAwait(false)).RootElement.Clone();

    private static async Task WriteSeptemberAsync(EcrApiFactory app, HttpClient client, YearScenario s)
    {
        var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(false);
        _ = await SentAsync(app, client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                periodKey = YearAnchor,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[] { new { columnCode = s.SepColumnCode, value = (object)"12", expected = SeenCell.Of(row, s.SepColumnCode) } },
                    },
                },
            })).ConfigureAwait(false);
    }

    private static Task<string> AddPermitBAsync(EcrApiFactory app, HttpClient client, YearScenario s)
        => SentAsync(app, client.PostAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                rowKey = s.RowKey,
                columnCode = s.PermitColumnCode,
                registryEntryId = s.PermitBId,
                validFrom = "2099-09-15",
            }));

    /// <summary>September = 12, permit B from the 15th, the parts 5.5 and 7.25.</summary>
    private static async Task SplitSeptemberAsync(EcrApiFactory app, HttpClient client, YearScenario s)
    {
        await WriteSeptemberAsync(app, client, s).ConfigureAwait(false);
        _ = await AddPermitBAsync(app, client, s).ConfigureAwait(false);
        var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(false);
        _ = await SentAsync(app, client.PutAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
            new
            {
                periodKey = YearAnchor,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.AnchorInstanceId,
                        rowKey = s.RowKey,
                        columnCode = s.SepColumnCode,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        parts = new decimal?[] { 5.5m, 7.25m },
                        expected = SeenCell.Of(row, s.SepColumnCode),
                        expectedParts = new decimal?[] { null, null },
                    },
                },
            })).ConfigureAwait(false);
    }

    private async Task<string> HistoryReaderAsync(YearScenario s, HistoryReader reader, params string[] permissions)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var projectId = await db.Documents.AsNoTracking()
            .Where(d => d.Id == s.DocumentId).Select(d => d.ProjectId).SingleAsync().ConfigureAwait(false);
        var name = $"phr_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"PHR{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Text("Permit history reader"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Registry.View"));
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        if (reader is HistoryReader.January or HistoryReader.September)
        {
            var only = new PeriodKey(reader == HistoryReader.January ? YearAnchor : YearSeptember);
            assignment.SetScope(RoleAssignmentScope.Create([projectId], periodFrom: only, periodTo: only));
        }

        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Write));
        if (reader == HistoryReader.ColumnDenied)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, s.SepColumnId, GrantLevel.Read, isDeny: true));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }
}
