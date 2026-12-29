// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberWarning.cs
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F183: no number a person typed is lost without a word. Where the kept renames cannot say after a move which column a number was typed into, the next
/// load of the source may replace it. The preview names these columns before anything is written.
/// </summary>
/// <remarks>Real moves over HTTP. Mutation: do not read the journal in the plan of the move - the preview says only that everything is moved.</remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private const string TypedKind = "TypedNotRecognised";
    private const string TypedWarning = "typedNumbersNotRecognised";

    /// <summary>
    /// Version 1 has C2, version 2 has C2X, version 3 has both. The number is typed into C2 of version 3; the project goes to version 1, renames C2 to
    /// C2X on the way to version 2, and comes back to version 3. There the number stands in C2X, but its entry names C2 of the same version.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task The_preview_names_the_column_whose_typed_number_the_next_load_may_replace()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var (version, _, underTheOldCode) = await ThirdVersionAsync(db, s, renamedAgain: false).ConfigureAwait(true);
        var third = s with { TargetVersionId = version };
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };

        // No record of the path: with one the return is known (F187).
        using var app = new EcrApiFactory(sql) { ExtraServices = new PathlessAuditWriter.Server(isOld: true).Install };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, third, dryRun: false, renames: null).ConfigureAwait(true);
        await TypedAsync(db, s, underTheOldCode).ConfigureAwait(true);
        AssertNothingNamed(await ReportAsync(client, back, dryRun: true, renames: null).ConfigureAwait(true));
        await ReportAsync(client, back, dryRun: false, renames: null).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);

        foreach (var dryRun in new[] { true, false })
        {
            var report = await ReportAsync(client, third, dryRun, renames: null).ConfigureAwait(true);

            var warning = Assert.Single(report.GetProperty("warnings").EnumerateArray());
            Assert.Equal(TypedWarning, warning.GetProperty("code").GetString());
            Assert.Equal("documents.migrateWarnTypedNotRecognised", warning.GetProperty("messageKey").GetString());
            var named = report.GetProperty("items")[0];
            Assert.Equal(TypedKind, named.GetProperty("kind").GetString());
            Assert.Equal($"{s.Doc.SheetCode}.{s.TargetTableCode}.C2X_{s.Tag}", named.GetProperty("path").GetString());
            Assert.Equal(1, named.GetProperty("values").GetInt64());
            Assert.True(report.GetProperty("canApply").GetBoolean());
        }
    }

    /// <summary>A plain rename, and the way back with the rename: the pairs say which column it is, so nobody is alarmed.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_rename_and_its_return_name_no_typed_number()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        await TypedAsync(db, s, s.Doc.ColumnDefIds[1]).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        AssertNothingNamed(await ReportAsync(client, s, dryRun: true, ColumnOnlyRenames(s)).ConfigureAwait(true));
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);

        await TypedAsync(db, s, s.TargetColumns["C2"]).ConfigureAwait(true);
        AssertNothingNamed(
            await ReportAsync(client, s with { TargetVersionId = s.Doc.TemplateVersionId }, dryRun: true, RenameOf(s, $"C2X_{s.Tag}", $"C2_{s.Tag}"))
                .ConfigureAwait(true));
    }

    /// <summary>
    /// The move runs as a job and nobody looks at a preview: the result of the job names the column and says what to do, and the journal keeps it.
    /// A column this move renames is named with its new code too: the old one is gone. The journal is read before the documents are locked.
    /// </summary>
    /// <remarks>Mutations: always <c>jobs.migrateDone</c> - the result does not name the column; count in the plan under the lock.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task The_result_of_the_job_names_the_typed_numbers_at_risk(bool renamedAgain)
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var (version, _, underTheOldCode) = await ThirdVersionAsync(db, s, renamedAgain).ConfigureAwait(true);
        var third = s with { TargetVersionId = version };
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };

        var watch = new TypedCountWatch();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(watch));
                new PathlessAuditWriter.Server(isOld: true).Install(services);
            },
        };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, third, dryRun: false, renames: null).ConfigureAwait(true);
        await TypedAsync(db, s, underTheOldCode).ConfigureAwait(true);
        await ReportAsync(client, back, dryRun: false, renames: null).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);
        // B09: the warning about typed numbers does not take the place of what the move did with the mappings of the sources.
        var mapping = await AddMappingAsync(s.TargetColumns["C1"]).ConfigureAwait(true);

        watch.InTransaction.Clear();
        var accepted = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/migrate-version", UriKind.Relative),
            new
            {
                targetVersionId = version,
                mode = "Safe",
                dryRun = false,
                async = true,
                tableRenames = renamedAgain ? RenameOf(s, $"C2X_{s.Tag}", $"C2Y_{s.Tag}") : null,
            }).ConfigureAwait(true);
        var body = await accepted.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, $"{accepted.StatusCode}: {body} {app.ErrorsText}");
        var job = await WaitJobAsync(client, JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetString()!, app).ConfigureAwait(true);

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"{job.GetRawText()} {app.ErrorsText}");
        var table = $"{s.Doc.SheetCode}.{s.TargetTableCode}";
        var column = renamedAgain ? $"{table}.C2X_{s.Tag} \u2192 {table}.C2Y_{s.Tag}" : $"{table}.C2X_{s.Tag}";
        var message = job.GetProperty("message").GetString();
        Assert.Contains(column, message, StringComparison.Ordinal);
        Assert.Contains("type its number again", message, StringComparison.Ordinal);
        Assert.Contains("Source mappings moved to the new version: 1; paused mappings left on the old version: 0.", message, StringComparison.Ordinal);
        Assert.NotEqual(s.TargetColumns["C1"], await MappingColumnAsync(mapping).ConfigureAwait(true));

        var details = await db.Database
            .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DocumentVersionMigrated' AND ChangedByUserId = {s.UserId}")
            .ToListAsync().ConfigureAwait(true);

        // Every move keeps its own entry, and the rename before this one names the column too: the number was typed under the old code on version 3.
        var kept = Assert.Single(
            details.Select(d => JsonDocument.Parse(d).RootElement),
            d => d.GetProperty("fromVersionId").GetInt32() == s.TargetVersionId && d.GetProperty("toVersionId").GetInt32() == version);
        Assert.Equal(column, Assert.Single(kept.GetProperty("typedNotRecognised").EnumerateArray()).GetString());
        Assert.False(Assert.Single(watch.InTransaction));
    }

    /// <summary>
    /// The move to the year layout was interrupted: the number typed in March stands in the column of March already, the other months still in F. The
    /// move keeps the column of each month (F188), so neither attempt names the column.
    /// </summary>
    /// <remarks>Mutation: call every entry of a column that goes to months doubtful - both attempts name F.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task A_move_to_the_year_layout_names_no_typed_number_also_when_it_is_resumed()
    {
        const int March = 209903;
        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        try
        {
            var row = y.Row1ByPeriod[March];
            await using var db = y.Builder.CreateContext();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow.AddHours(-2)}, {March}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {y.SourceF}, N'20', N'30', {y.UserId}, {Person}, 0, 0)
                """).ConfigureAwait(true);

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            await AssertNotNamedAsync().ConfigureAwait(true);

            var moved = await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.CellValue SET ColumnDefId = {y.TargetFMonths[3]}, TableDefId = {y.TargetTableDefId}
                 WHERE PeriodKey = {March} AND TableRowId = {row} AND ColumnDefId = {y.SourceF}
                """).ConfigureAwait(true);
            Assert.Equal(1, moved);
            await AssertNotNamedAsync().ConfigureAwait(true);

            async Task AssertNotNamedAsync()
            {
                using var response = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
                Assert.DoesNotContain(
                    JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == TypedKind);
            }
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The new version connects a cell with a typed number to PI. The move marks the number as manual (F190), but not in a submitted or approved month:
    /// there the preview names its column. A cell that is connected on the present version already, and one with the mark of a manual value, are not
    /// named: the move changes nothing for them. A binding whose mapping is switched off loads nothing, so it counts as none on either side.
    /// </summary>
    /// <param name="state">The month: 0 - in work, 1 - submitted, 2 - approved.</param>
    /// <param name="before">The binding of the present version: <c>null</c> - none, else whether its mapping is on.</param>
    /// <param name="after">Whether the mapping of the new version is on.</param>
    /// <param name="manual">The cell has the mark of a manual value.</param>
    /// <param name="named">The preview names the column.</param>
    /// <param name="approval">The new version has submission and approval; without it an old state holds nothing, and the move marks the number.</param>
    /// <remarks>Mutations: do not read the bindings of the new version - the preview says only that the number is moved; ask only the binding, not its mapping.</remarks>
    [Theory]
    [InlineData(0, null, true, false, false)]
    [InlineData(1, null, true, false, true)]
    [InlineData(2, null, true, false, true)]
    [InlineData(2, true, true, false, false)]
    [InlineData(2, null, true, true, false)]
    [InlineData(2, false, true, false, true)]
    [InlineData(2, null, false, false, false)]
    [InlineData(2, null, true, false, false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task The_preview_names_the_column_that_the_new_version_connects_to_a_source_in_a_submitted_month(
        int state, bool? before, bool after, bool manual, bool named, bool approval = true)
    {
        const int September = 209909;
        var y = await ArrangeYearAsync(targetMonths: 12).ConfigureAwait(true);
        try
        {
            var row = y.Row1ByPeriod[September];
            var column = y.Doc.MonthColumnDefIds[8];
            await using var db = y.Builder.CreateContext();
            db.CellSourceBindings.Add(Bound(await AddMappingAsync(y.TargetM9, after).ConfigureAwait(true), y.TargetTableDefId, y.TargetM9));
            if (before is { } on)
            {
                db.CellSourceBindings.Add(Bound(await AddMappingAsync(column, on).ConfigureAwait(true), y.Doc.TableDefId, column));
            }

            if (state > 0)
            {
                db.ApprovalStates.Add(StateOf(y, y.Doc.SheetDefId, September, approved: state == 2));
            }

            if (!approval)
            {
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE v SET v.WorkflowMode = {(byte)WorkflowMode.None}
                      FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
                     WHERE t.Id = {y.TargetTableDefId}
                    """).ConfigureAwait(true);
            }

            if (manual)
            {
                var instance = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == September && r.Id == row).Select(r => r.TableInstanceId)
                    .SingleAsync().ConfigureAwait(true);
                db.CellFormulaOverrides.Add(new CellFormulaOverride(
                    new CellAddress(new PeriodKey(September), row, column), instance, "manual", y.UserId, DateTime.UtcNow));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
                VALUES ({DateTime.UtcNow.AddHours(-2)}, {September}, {y.Doc.DocumentId}, {row}, {y.Row1Key}, {column}, NULL, N'9', {y.UserId}, {Person}, 0, 0)
                """).ConfigureAwait(true);
            var code = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == column).Select(c => c.Code).SingleAsync().ConfigureAwait(true);

            using var app = CreateYearApp();
            using var client = await SignedInAsync(app, y.UserName).ConfigureAwait(true);
            using var response = await PostYearAsync(client, y, dryRun: true).ConfigureAwait(true);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
            var paths = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
                .Where(i => i.GetProperty("kind").GetString() == TypedKind).Select(i => i.GetProperty("path").GetString()).ToList();
            Assert.True(paths.Contains($"{y.TablePath}.{code}") == named, body);

            CellSourceBinding Bound(int mapId, int table, int target) => CellSourceBinding.Create(
                mapId, table, target, y.Row1Key, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth, allowManualOverride: true, y.UserId,
                DateTime.UtcNow);
        }
        finally
        {
            await CleanupYearAsync(y).ConfigureAwait(true);
        }
    }

    /// <summary>Whether the typed numbers were counted inside a transaction, by command.</summary>
    private sealed class TypedCountWatch : DbCommandInterceptor
    {
        public System.Collections.Concurrent.ConcurrentQueue<bool> InTransaction { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // On Windows the lines of the command end with CRLF, those of the text in the store as its file was checked out.
            if (command.CommandText.ReplaceLineEndings("\n").Contains(
                    DocumentVersionMigrationStore.TypedNumbersInDoubtSql.ReplaceLineEndings("\n"), StringComparison.Ordinal))
            {
                InTransaction.Enqueue(command.Transaction is not null);
            }

            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    private static object[] RenameOf(Scenario s, string from, string to) =>
    [
        new
        {
            fromTableCode = s.TargetTableCode,
            toTableCode = s.TargetTableCode,
            sheetCode = (string?)null,
            columns = new[] { new { fromColumnCode = from, toColumnCode = to } },
        },
    ];

    private static void AssertNothingNamed(JsonElement report)
    {
        Assert.Equal(JsonValueKind.Null, report.GetProperty("warnings").ValueKind);
        Assert.DoesNotContain(report.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == TypedKind);
    }

    private static async Task<JsonElement> ReportAsync(HttpClient client, Scenario to, bool dryRun, object[]? renames)
    {
        var response = await PostWithRenamesAsync(client, to, dryRun, renames).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    /// <summary>A person has typed the 42 of the first row into this column.</summary>
    private static async Task TypedAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s, int column)
    {
        var row = s.Doc.RowIds[0];
        var period = s.Doc.PeriodKey.Value;
        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.PeriodKeyValue == period && r.Id == row).Select(r => r.RowKeyValue)
            .SingleAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow)
            VALUES ({DateTime.UtcNow.AddHours(-3)}, {period}, {s.Doc.DocumentId}, {row}, {rowKey}, {column}, N'41', N'42', {s.UserId}, {Person}, 0, 0)
            """).ConfigureAwait(false);
    }

    /// <summary>The project can come back only to a published version.</summary>
    private static async Task PublishFirstAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s)
    {
        var first = await db.TemplateVersions.SingleAsync(v => v.Id == s.Doc.TemplateVersionId).ConfigureAwait(false);
        if (first.Status == TemplateVersionStatus.Draft)
        {
            first.Publish(1, new DateTime(2026, 1, 17, 9, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
    }
}
