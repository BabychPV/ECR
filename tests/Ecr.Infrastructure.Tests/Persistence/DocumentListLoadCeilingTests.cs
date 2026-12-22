// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListLoadCeilingTests.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-doc-list-load, AC-P: a page of 50 documents costs the same whatever else the database holds. The version of a
/// period is computed once per (project, template) pair, not once per row, and the approver is not searched among all users.
/// </summary>
/// <remarks>
/// Costs are counted by the server (logical reads of the session, executions of the version functions), not timed.
/// Mutations: put <c>PeriodSheetRule.StateOf</c> back into the sheet state query (function calls: hundreds instead of a
/// few), or look the approver up as <c>Users.Where(u => u.Id == (event ?? state))</c> (reads grow with the number of users).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-doc-list-load")]
public sealed class DocumentListLoadCeilingTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Documents = 50;
    private const int SheetsPerVersion = 10;
    private const int Period = 202603;

    /// <summary>Commands of a list page with a period on origin/main 13ccdb8a4, measured by this test.</summary>
    private const int CommandsBefore = 9;

    [Fact]
    public async Task Page_costs_the_same_with_more_versions_more_sheets_of_other_documents_and_more_users()
    {
        var w = await ArrangeAsync();
        await AddOtherSheetsAsync(w, 5);
        var small = await MeasureAsync(w.ProjectId);

        await AddVersionsAsync(w, 18);
        var versions = await MeasureAsync(w.ProjectId);

        await AddOtherSheetsAsync(w, 45);
        var both = await MeasureAsync(w.ProjectId);

        await AddUsersAsync(w, 300);
        var users = await MeasureAsync(w.ProjectId);

        output.WriteLine($"2 versions, 5 sheets: {small}");
        output.WriteLine($"20 versions, 5 sheets: {versions}");
        output.WriteLine($"20 versions, 50 sheets: {both}");
        output.WriteLine($"the same and 300 more users: {users}");
        var numbers = $"small {small}; more versions {versions}; more sheets {both}; more users {users}";

        Assert.True(small.Commands == versions.Commands && small.Commands == both.Commands && small.Commands == users.Commands, numbers);
        Assert.True(small.Commands <= CommandsBefore + 1, numbers);
        Assert.True(both.FunctionCalls <= 20, numbers);
        Assert.True(versions.Reads <= small.Reads * 1.1, numbers);
        Assert.True(both.Reads <= small.Reads * 1.1, numbers);
        Assert.True(users.Reads <= small.Reads * 1.1, numbers);
    }

    private async Task<Cost> MeasureAsync(int projectId)
    {
        var counter = new CommandCounter();
        await using var db = sql.CreateContext(counter);

        // One open connection: the session counters are not reset between the commands of a page.
        await db.Database.OpenConnectionAsync();
        Cost best = new(int.MaxValue, long.MaxValue, long.MaxValue);
        for (var run = 0; run < 4; run++)
        {
            db.ChangeTracker.Clear();
            var (readsBefore, callsBefore) = await CountersAsync(db);
            counter.Count = 0;
            var page = await new DocumentStore(db).ListAsync(
                null, new PeriodKeyFilter(Period), default, new CursorRequest(Documents), [projectId], CancellationToken.None);
            var commands = counter.Count;
            var (readsAfter, callsAfter) = await CountersAsync(db);

            Assert.Equal(Documents, page.Items.Count);
            Assert.All(page.Items, i => Assert.Equal(SheetsPerVersion, i.Sheets!.Count));

            // The first runs also pay for compiling the plans and creating statistics.
            var cost = new Cost(commands, readsAfter - readsBefore, callsAfter - callsBefore);
            best = cost.Reads < best.Reads ? cost : best;
        }

        return best;
    }

    private static async Task<(long Reads, long Calls)> CountersAsync(EcrDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT s.logical_reads FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID),
                   (SELECT ISNULL(SUM(f.execution_count), 0) FROM sys.dm_exec_function_stats f
                    WHERE f.database_id = DB_ID()
                      AND f.object_id IN (OBJECT_ID(N'doc.fn_TemplateVersionOf'), OBJECT_ID(N'doc.fn_VersionOf')));
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
    }

    private async Task<World> ArrangeAsync()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (template, v1) = await DocumentListLoadWorld.TemplateAsync(db, "LOAD" + tag);
        var v2 = new TemplateVersion(template.Id, "2", 1, DocumentListLoadWorld.Now, v1.Id);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        var sheets = AddSheets(db, v1, tag, SheetsPerVersion);
        AddSheets(db, v2, tag, SheetsPerVersion);
        var otherSheets = AddSheets(db, v1, "OTHER" + tag, 50);
        await db.SaveChangesAsync();

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = DocumentListLoadWorld.Project(db, "LP" + tag, v2.Id, policyId);
        var other = DocumentListLoadWorld.Project(db, "LQ" + tag, v2.Id, policyId);
        await db.SaveChangesAsync();
        db.ProjectTemplates.Add(new ProjectTemplate(project.Id, template.Id, v2.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(project.Id, template.Id, 202601, v1.Id),
            new ProjectTemplateVersion(project.Id, template.Id, 202607, v2.Id));

        for (var i = 0; i < Documents; i++)
        {
            var document = new Document(project.Id, $"L{i:D2}{tag}", 1, DocumentListLoadWorld.Now, template.Id);
            foreach (var sheet in sheets)
            {
                document.IncludeSheet(sheet.Id);
            }

            db.Documents.Add(document);
        }

        var foreign = new Document(other.Id, "LX" + tag, 1, DocumentListLoadWorld.Now, template.Id);
        db.Documents.Add(foreign);
        await db.SaveChangesAsync();
        return new World(tag, template.Id, v2.Id, project.Id, foreign.Id, [.. otherSheets.Select(s => s.Id)]);
    }

    private async Task AddVersionsAsync(World w, int count)
    {
        await using var db = sql.CreateContext();
        for (var i = 0; i < count; i++)
        {
            var version = new TemplateVersion(
                w.TemplateId, (i + 3).ToString(CultureInfo.InvariantCulture), 1, DocumentListLoadWorld.Now, w.LastVersionId);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            AddSheets(db, version, w.Tag, SheetsPerVersion);
            db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(w.ProjectId, w.TemplateId, 202701 + i, version.Id));
            await db.SaveChangesAsync();
        }
    }

    private async Task AddOtherSheetsAsync(World w, int count)
    {
        await using var db = sql.CreateContext();
        var taken = await db.DocumentSheets.CountAsync(s => s.DocumentId == w.OtherDocumentId);
        db.DocumentSheets.AddRange(w.OtherSheetIds.Skip(taken).Take(count).Select(id => new DocumentSheet(w.OtherDocumentId, id)));
        await db.SaveChangesAsync();
    }

    private async Task AddUsersAsync(World w, int count)
    {
        await using var db = sql.CreateContext();
        for (var i = 0; i < count; i++)
        {
            var user = new User($"load{i:D3}{w.Tag}".ToLowerInvariant(), $"Load {i}", AuthProvider.Local);
            user.SetPassword("not-a-real-hash");
            db.Users.Add(user);
        }

        await db.SaveChangesAsync();
    }

    private static List<SheetDef> AddSheets(EcrDbContext db, TemplateVersion version, string prefix, int count)
        => [.. Enumerable.Range(1, count).Select(i => DocumentListLoadWorld.Sheet(db, version, $"S{i:D2}{prefix}", i))];

    private sealed record World(
        string Tag, int TemplateId, int LastVersionId, int ProjectId, long OtherDocumentId, int[] OtherSheetIds);

    private sealed record Cost(int Commands, long Reads, long FunctionCalls);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
