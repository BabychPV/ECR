// tests/Ecr.Api.Tests/ProjectUnarchiveApiTests.TypedNumbers.cs
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ProjectUnarchiveApiTests
{
    /// <summary>
    /// A cell was connected to its source while the year lay in the archive. The nights brought the year back, but their step that marks the typed numbers
    /// failed. The year is hot now, so pressing again opens the project without a night: the typed number has to get its mark there (in the job that opens
    /// it), or the next load writes over it. The number of the source gets none, and neither does the other project of the year: it is still closed, and gets its marks when it is opened.
    /// </summary>
    /// <param name="ended">How the last return of the year ended: given up, to be repeated next night, or done after a failure.</param>
    /// <param name="marked">A mark is set. After a return that was done the numbers have them already, and one a person took away stays away.</param>
    /// <remarks>Mutations: leave the marks out when the project is opened at once; do not look how the return ended; mark all projects of the year.</remarks>
    [Theory]
    [InlineData("Failed", true)]
    [InlineData("Pending", true)]
    [InlineData("Done", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "F190")]
    public async Task Opening_a_project_after_a_failed_return_of_its_year_marks_the_typed_numbers(string ended, bool marked)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await ArchivedDocumentAsync(builder);
        var other = await ArchivedDocumentAsync(builder);
        var userName = await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View");
        int author;
        await using (var db = builder.CreateContext())
        {
            author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await TypedAndCollectedAsync(db, doc, author);
            await TypedAndCollectedAsync(db, other, author);
            await db.Database.ExecuteSqlAsync($"""
                INSERT itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, Status, CreatedAt, Attempts, Error)
                VALUES (2026, N'Restore', {doc.ProjectId}, {author}, N'test', {(ended == "Done" ? "Failed" : ended)}, SYSUTCDATETIME(), 3, N'TimeoutException');
                """);
            if (ended == "Done")
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, Status, CreatedAt)
                    VALUES (2026, N'Restore', {doc.ProjectId}, {author}, N'test', N'Done', SYSUTCDATETIME());
                    """);
            }
        }

        // The year is not in the archive any more, whatever other tests have there.
        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<int>>([]));
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddScoped(_ => archived)));
        using var client = await SignInAsync(app, baseApp, userName);
        try
        {
            if (marked)
            {
                _ = await PressAsync(baseApp, client, doc.ProjectId);
                await WaitActiveAsync(baseApp, doc.ProjectId);
            }
            else
            {
                using var response = await client.PostAsJsonAsync(Url(doc.ProjectId), Press);
                Assert.Equal("Active", (await JsonAsync(baseApp, response)).GetProperty("state").GetString());
            }

            await using var db = builder.CreateContext();
            int[] columns = [doc.ColumnDefIds[1], other.ColumnDefIds[1]];
            var marks = await db.CellFormulaOverrides.AsNoTracking().Where(o => columns.Contains(o.ColumnDefId))
                .Select(o => new { o.TableRowId, o.ColumnDefId, o.SourceKind, o.SetByUserId }).ToListAsync();
            List<(long, int, CellOverrideSourceKind, int)> expected = marked ? [(doc.RowIds[0], doc.ColumnDefIds[1], CellOverrideSourceKind.Pi, author)] : [];
            Assert.Equal(expected, marks.ConvertAll(o => (o.TableRowId, o.ColumnDefId, o.SourceKind, o.SetByUserId)));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = {doc.ProjectId}");
        }
    }

    /// <summary>
    /// Two people press at once, and both have seen the project in the archive before either opened it. When there are marks to set, a job opens it, and both
    /// are told that it is on its way: the numbers get one mark. When there are none, one opens it and the other is told that it is not in the archive.
    /// </summary>
    /// <param name="unfinished">The return of the year has left its marks undone, so the opening is a job.</param>
    /// <remarks>Mutations: do not read the state again under the lock; let a job that finds the project open mark it again.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    [Trait("Finding", "F190")]
    public async Task Of_two_people_who_open_the_project_at_once_neither_opens_it_twice(bool unfinished)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await ArchivedDocumentAsync(builder);
        string[] people =
        [
            await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View"),
            await ArrangeUserAsync([doc.ProjectId], "Project.Unarchive", "Project.Manage", "Document.View"),
        ];
        await using (var db = builder.CreateContext())
        {
            var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await TypedAndCollectedAsync(db, doc, author);
            if (unfinished)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, Status, CreatedAt, Attempts, Error)
                    VALUES (2026, N'Restore', {doc.ProjectId}, {author}, N'test', N'Failed', SYSUTCDATETIME(), 3, N'TimeoutException');
                    """);
            }
        }

        // Asked after the state was read and before the transaction: neither goes on until both are here.
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var here = 0;
        async Task<IReadOnlyList<int>> NothingArchivedAsync()
        {
            if (Interlocked.Increment(ref here) >= 2)
            {
                both.TrySetResult();
            }

            await both.Task.WaitAsync(TimeSpan.FromSeconds(60));
            return [];
        }

        var archived = Substitute.For<IArchivedYearCheck>();
        archived.ArchivedPeriodKeysAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ => NothingArchivedAsync());
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddScoped(_ => archived)));
        using var first = await SignInAsync(app, baseApp, people[0]);
        using var second = await SignInAsync(app, baseApp, people[1]);
        try
        {
            if (unfinished)
            {
                var jobs = await Task.WhenAll(PressAsync(baseApp, first, doc.ProjectId), PressAsync(baseApp, second, doc.ProjectId));
                await WaitActiveAsync(baseApp, doc.ProjectId);
                await WaitEndAsync(baseApp, jobs[0]);
                await WaitEndAsync(baseApp, jobs[1]);
                await using var after = builder.CreateContext();
                Assert.Equal(1, await after.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == doc.ColumnDefIds[1]));
                return;
            }

            var answers = await Task.WhenAll(first.PostAsJsonAsync(Url(doc.ProjectId), Press), second.PostAsJsonAsync(Url(doc.ProjectId), Press));
            var opened = Array.FindAll(answers, a => a.IsSuccessStatusCode);
            var refused = Array.FindAll(answers, a => !a.IsSuccessStatusCode);
            Assert.True(
                opened.Length == 1 && refused.Length == 1, $"{answers[0].StatusCode}, {answers[1].StatusCode}\n{baseApp.ErrorsText}");
            using var answer = opened[0];
            Assert.Equal("Active", (await JsonAsync(baseApp, answer)).GetProperty("state").GetString());
            await AssertProblemAsync(
                baseApp, Task.FromResult(refused[0]), System.Net.HttpStatusCode.Conflict, "err.ECR-PRD-0409.unarchiveNotArchived");

            await using var db = builder.CreateContext();
            Assert.Equal(0, await db.CellFormulaOverrides.CountAsync(o => o.ColumnDefId == doc.ColumnDefIds[1]));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = {doc.ProjectId}");
        }
    }

    private static async Task<TestDocument> ArchivedDocumentAsync(TestDocumentBuilder builder)
    {
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 2);
        await using var db = builder.CreateContext();
        var project = await db.Projects.Include(p => p.Periods).FirstAsync(p => p.Id == doc.ProjectId);
        var now = DateTime.UtcNow;
        project.Activate(now);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, now);
        }

        project.Archive(now);
        await db.SaveChangesAsync();
        return doc;
    }

    /// <summary>Two cells of the second column: a person typed into the first one, the source wrote the second. Both have a source, and no mark.</summary>
    private static async Task TypedAndCollectedAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, TestDocument doc, int author)
    {
        var column = doc.ColumnDefIds[1];
        var tag = $"{Guid.NewGuid():N}"[..8];
        var source = new DataSource(
            EcrCode.Create($"RYM{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Returned year" }), ExternalTransport.PiWebApi,
            "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"Rym{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        for (var n = 0; n < 2; n++)
        {
            var row = doc.RowIds[n];
            var rowKey = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == doc.PeriodKey.Value && r.Id == row).Select(r => r.RowKeyValue).SingleAsync();
            var map = EntityFieldMap.ToColumn(entity.Id, $"Tag_{tag}_{n}", column);
            db.EntityFieldMaps.Add(map);
            await db.SaveChangesAsync();
            db.CellSourceBindings.Add(CellSourceBinding.Create(
                map.Id, doc.TableDefId, column, rowKey, AggregationKind.TimeWeightedAvg, isStep: false, CellWindowSpec.CalendarMonth,
                allowManualOverride: true, author, DateTime.UtcNow));
            db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, row, column), doc.TableDefId, new CellValueData { ValueNumeric = 5m }));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow}, {doc.PeriodKey.Value}, {doc.DocumentId}, {row}, {rowKey}, {column}, NULL, N'5', {author},
                        {(n == 0 ? "UserEdit" : "Integration")}, 0, 0)
                """);
        }
    }
}
