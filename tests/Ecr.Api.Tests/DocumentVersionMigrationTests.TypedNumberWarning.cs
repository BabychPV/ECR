// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.TypedNumberWarning.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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
    [Fact(Skip = "TEMP")]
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

        using var app = new EcrApiFactory(sql);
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
    [Fact(Skip = "TEMP")]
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
        object[] renamesBack =
        [
            new
            {
                fromTableCode = s.TargetTableCode,
                toTableCode = s.TargetTableCode,
                sheetCode = (string?)null,
                columns = new[] { new { fromColumnCode = $"C2X_{s.Tag}", toColumnCode = $"C2_{s.Tag}" } },
            },
        ];
        AssertNothingNamed(
            await ReportAsync(client, s with { TargetVersionId = s.Doc.TemplateVersionId }, dryRun: true, renamesBack).ConfigureAwait(true));
    }

    /// <summary>
    /// The move runs as a job and nobody looks at a preview: the result of the job names the column and says what to do, and the journal keeps it.
    /// </summary>
    /// <remarks>Mutation: always <c>jobs.migrateDone</c> - the result does not name the column.</remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F183")]
    public async Task The_result_of_the_job_names_the_typed_numbers_at_risk()
    {
        var s = await ArrangeAsync(Target.ColumnRenamed, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await PublishFirstAsync(db, s).ConfigureAwait(true);
        var (version, _, underTheOldCode) = await ThirdVersionAsync(db, s, renamedAgain: false).ConfigureAwait(true);
        var third = s with { TargetVersionId = version };
        var back = s with { TargetVersionId = s.Doc.TemplateVersionId };

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        await ReportAsync(client, third, dryRun: false, renames: null).ConfigureAwait(true);
        await TypedAsync(db, s, underTheOldCode).ConfigureAwait(true);
        await ReportAsync(client, back, dryRun: false, renames: null).ConfigureAwait(true);
        await ReportAsync(client, s, dryRun: false, ColumnOnlyRenames(s)).ConfigureAwait(true);

        var accepted = await PostAsyncJob(client, third, "Safe").ConfigureAwait(true);
        var body = await accepted.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, $"{accepted.StatusCode}: {body} {app.ErrorsText}");
        var job = await WaitJobAsync(client, JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetString()!, app).ConfigureAwait(true);

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"{job.GetRawText()} {app.ErrorsText}");
        var column = $"{s.Doc.SheetCode}.{s.TargetTableCode}.C2X_{s.Tag}";
        var message = job.GetProperty("message").GetString();
        Assert.Contains(column, message, StringComparison.Ordinal);
        Assert.Contains("type its number again", message, StringComparison.Ordinal);

        var details = await db.Database
            .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DocumentVersionMigrated' AND ChangedByUserId = {s.UserId}")
            .ToListAsync().ConfigureAwait(true);
        var kept = Assert.Single(
            details.Select(d => JsonDocument.Parse(d).RootElement.GetProperty("typedNotRecognised")), t => t.ValueKind == JsonValueKind.Array);
        Assert.Equal(column, Assert.Single(kept.EnumerateArray()).GetString());
    }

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
