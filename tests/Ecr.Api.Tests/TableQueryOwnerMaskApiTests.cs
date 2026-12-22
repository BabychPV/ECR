using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging R3 (AC-D): a cell the page masks takes no part in a server query. Q-17 month routing on: month
/// column M11 of an October document is owned by November; a reader whose role scope is October only gets M11 masked on
/// the page, so for him <c>POST …/query</c> and <c>distinct</c> see M11 as blank - no match, no sort, one blank value -
/// exactly the client engine over his own slice. A reader scoped October..November sees the values. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryOwnerMaskApiTests(SqlServerFixture sql)
{
    private const string Password = "Table-Query-Owner-Mask!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const int Oct = 202610;
    private const int Rows = 6;
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Masked_owner_month_cells_take_no_part_in_filter_sort_distinct_or_counts()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var m11 = s.Codes["M11"];
        var m10 = s.Codes["M10"];
        var table = $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}";
        var queries = new[]
        {
            new TableViewQuery([new QueryFilter(m11, "notEmpty")], []),
            new TableViewQuery([new QueryFilter(m11, "ge", "0")], []),
            new TableViewQuery([], [new QuerySort(m11, "desc"), new QuerySort(m10, "asc")]),
            new TableViewQuery([new QueryFilter(m11, "empty")], [new QuerySort(m10, "desc")]),
        };

        Environment.SetEnvironmentVariable(FlagVariable, "true");
        try
        {
            var reads = new ConcurrentQueue<string>();
            using var app = new EcrApiFactory(sql) { ExtraServices = services => CallRecorder.Record<ITableQueryCellReader>(services, reads) };
            var m11Id = s.Doc.MonthColumnDefIds[10].ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var (user, masked) in new[] { (s.OctoberOnly, true), (s.OctoberNovember, false) })
            {
                using var client = app.CreateClient();
                using (var login = await client.PostAsJsonAsync(
                           new Uri("/api/v1/login/local", UriKind.Relative), new { userName = user, password = Password }).ConfigureAwait(true))
                {
                    Assert.True(login.IsSuccessStatusCode, $"{user}: {login.StatusCode}: {app.ErrorsText}");
                }

                var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
                Assert.Equal(masked, rows.All(r => !r.Cells.ContainsKey(m11)));

                reads.Clear();
                foreach (var query in queries)
                {
                    var expected = TableQueryEngine.Apply(columns, rows, query, "en");
                    var actual = await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
                    Assert.Equal(expected.Order, actual.RowKeys);
                    Assert.Equal(expected.Matched, actual.Matched);
                }

                var notEmpty = await TableQueryApiTests.QueryAsync(client, table, queries[0]).ConfigureAwait(true);
                Assert.Equal(masked ? 0 : Rows, notEmpty.Matched);
                // Masked: M11 is blank in every row, so sorting by it first changes nothing - the order is M10's alone.
                var sorted = await TableQueryApiTests.QueryAsync(client, table, queries[2]).ConfigureAwait(true);
                var byM10 = await TableQueryApiTests.QueryAsync(client, table, new TableViewQuery([], [new QuerySort(m10, "asc")])).ConfigureAwait(true);
                Assert.Equal(masked, sorted.RowKeys.SequenceEqual(byM10.RowKeys));

                using var distinct = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{m11}/distinct").ConfigureAwait(true);
                var values = distinct.RootElement.GetProperty("values").EnumerateArray()
                    .Select(v => (v.GetProperty("value").GetString()!, v.GetProperty("count").GetInt32())).ToList();
                Assert.Equal(TableQueryEngine.Distinct(rows, columns.Single(c => c.Code == m11)).Select(d => (d.Value, d.Count)), values);
                if (masked)
                {
                    Assert.Equal([(string.Empty, Rows)], values);
                }
                else
                {
                    Assert.Equal(Rows, values.Count);
                }

                // The cell reader knows no rights: a masked column must never be asked for, stored or from its owner.
                var asked = reads.SelectMany(r => r[(r.IndexOf('(', StringComparison.Ordinal) + 1)..^1].Split(',')).ToHashSet();
                Assert.Equal(!masked, asked.Contains(m11Id));
                Assert.Equal(!masked, reads.Any(r => r.StartsWith(nameof(ITableQueryCellReader.OverlayOwnersAsync), StringComparison.Ordinal)));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private sealed record Scenario(TestDocument Doc, Dictionary<string, string> Codes, string OctoberOnly, string OctoberNovember);

    /// <summary>October document of a months-in-columns table (6 rows), calendar 1..12 open; M10 filled in October, M11 in November.</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Oct, columnCount: 2, rowCount: Rows, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Oct
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Oct).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var codes = new Dictionary<string, string>();
        var ids = new Dictionary<string, int>();
        await using (var db = builder.CreateContext())
        {
            var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
                .ToDictionaryAsync(c => c.Id).ConfigureAwait(false);
            for (var m = 10; m <= 11; m++)
            {
                ids[$"M{m}"] = doc.MonthColumnDefIds[m - 1];
                codes[$"M{m}"] = columns[doc.MonthColumnDefIds[m - 1]].Code;
            }
        }

        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202611)).ConfigureAwait(false);
        await using (var db = builder.CreateContext())
        {
            for (var i = 0; i < Rows; i++)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Oct), doc.RowIds[i], ids["M10"]), doc.TableDefId,
                    new CellValueData { ValueNumeric = 10 + ((i * 7) % Rows) }));
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(202611), november.RowIds[i], ids["M11"]), doc.TableDefId,
                    new CellValueData { ValueNumeric = 100 + i }));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new Scenario(doc, codes, await UserAsync(builder, doc, Oct, Oct).ConfigureAwait(false),
            await UserAsync(builder, doc, Oct, 202611).ConfigureAwait(false));
    }

    private static async Task<string> UserAsync(TestDocumentBuilder builder, TestDocument doc, int from, int to)
    {
        var userName = $"tqm_{Guid.NewGuid():N}"[..20];
        await using var db = builder.CreateContext();
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"TQM{Guid.NewGuid():N}"[..14].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Table query owner mask" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }
}
