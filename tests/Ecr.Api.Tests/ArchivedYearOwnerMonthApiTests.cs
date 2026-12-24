// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// archived-year-owner-month: the page of a table and the export of an archived year show the number of the month that owns the column, as
/// they did before the year went to the archive, and not an old copy of the opened month.
/// </summary>
/// <remarks>The year 2056 belongs to this class only: the archive procedures work on whole partitions.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "archived-year-owner-month")]
public sealed partial class ArchivedYearOwnerMonthApiTests(SqlServerFixture sql)
{
    private const string Password = "Archived-Year-Owner-1!";
    private const int January = 205601;
    private const int May = 205605;
    private const int Last = 205612;

    [Fact]
    public async Task The_page_and_the_export_of_an_archived_year_show_the_number_of_the_owner_month()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            May, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(true);
        var january = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(January)).ConfigureAwait(true);
        var userName = await UserAsync(builder, doc).ConfigureAwait(true);
        var archived = false;
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {doc.TemplateVersionId};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({January}, {january.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1111.25, 0, 0),
                   ({May}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 2222.25, 0, 0);
            """).ConfigureAwait(true);
        try
        {
            var before = await ShownAsync(doc, userName).ConfigureAwait(true);
            Assert.Contains("1111.25", before.Page, StringComparison.Ordinal);
            Assert.DoesNotContain("2222.25", before.Page, StringComparison.Ordinal);
            Assert.Contains("1111.25", before.Export, StringComparison.Ordinal);

            await ArchiveAsync(doc).ConfigureAwait(true);
            archived = true;

            Assert.Equal(before, await ShownAsync(doc, userName).ConfigureAwait(true));
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(true);
            }

            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {doc.TemplateVersionId}").ConfigureAwait(true);
        }
    }

    /// <summary>
    /// archived-late-rows: with a table per month the first month holds the rows of the whole year. Approved, its page and its export show the
    /// rows it was approved with, also after the year has gone to the archive.
    /// </summary>
    [Fact]
    public async Task The_approved_first_month_of_an_archived_year_does_not_show_a_later_row()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, January, Last).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            January, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12)
            .ConfigureAwait(true);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(May)).ConfigureAwait(true);
        var userName = await UserAsync(builder, doc).ConfigureAwait(true);
        await ApprovedMonths.ApproveAsync(sql, doc.DocumentId, doc.SheetDefId, new PeriodKey(January)).ConfigureAwait(true);
        await ExecuteAsync($"""
            DECLARE @late bigint = NEXT VALUE FOR doc.TableRowSeq;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
            VALUES ({January}, @late, {doc.TableInstanceId}, N'LATER', 2, 0, SYSUTCDATETIME());
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({January}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1111.25, 0, 0),
                   ({January}, @late, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 3333.25, 0, 0);
            """).ConfigureAwait(true);
        var archived = false;
        try
        {
            var before = await ShownAsync(doc, userName, January, allVersions: true).ConfigureAwait(true);
            Assert.All(new[] { before.Page, before.Export }, x => Assert.Contains("1111.25", x, StringComparison.Ordinal));
            Assert.All(new[] { before.Page, before.Export }, x => Assert.DoesNotContain("3333.25", x, StringComparison.Ordinal));

            await ArchiveAsync(doc).ConfigureAwait(true);
            archived = true;

            Assert.Equal(before, await ShownAsync(doc, userName, January, allVersions: true).ConfigureAwait(true));
        }
        finally
        {
            if (archived)
            {
                await RestoreAsync(doc).ConfigureAwait(true);
            }

            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}").ConfigureAwait(true);
        }
    }

    private Task ArchiveAsync(TestDocument doc, int last = Last)
        => ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT ProjectId FROM doc.Period WHERE PeriodKey BETWEEN {January} AND {Last});
            EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {January}, @ToPeriodKey = {last};
            """);

    private Task RestoreAsync(TestDocument doc)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {January}, @ToPeriodKey = {Last};");

    /// <summary>The cells of the page of the month and its JSON export, from an application that has just started: nothing cached.</summary>
    private async Task<(string Page, string Export)> ShownAsync(TestDocument doc, string userName, int period = May, bool allVersions = false)
    {
        using var app = new EcrApiFactory(sql)
        {
            Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = allVersions ? "true" : "false" },
        };
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        using var response = await client.GetAsync(new Uri(
            string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}"),
            UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
        var page = string.Join('\n', JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("rowKey").GetString() + "=" + r.GetProperty("cells").GetRawText()));

        using var scope = app.Services.CreateScope();
        var export = await scope.ServiceProvider.GetRequiredService<DocumentDataExporter>()
            .ExportAsync(doc.DocumentId, period, "json", includeFormulas: false, hiddenTables: null, hiddenColumns: null, CancellationToken.None)
            .ConfigureAwait(false);
        return (page, Encoding.UTF8.GetString(export));
    }

    private static async Task<string> UserAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        var userName = $"ayo{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"AYO{Guid.NewGuid():N}"[..14]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Archived year reader" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Write));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
