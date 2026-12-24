// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.Archive.cs
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A source document whose year lies in the archive: a reader of that year gets the same numbers as before.</summary>
public sealed partial class SourceDocumentReaderTests
{
    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task A_source_document_of_an_archived_year_gives_the_same_numbers()
    {
        var s = await ArrangeAsync();
        var before = await AnswersAsync(s);
        Assert.Contains("0.81", before, StringComparison.Ordinal);

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {PeriodKeyValue});
            EXEC arc.usp_ArchiveYear @ProjectId = {s.ProjectA}, @FromPeriodKey = {PeriodKeyValue}, @ToPeriodKey = {PeriodKeyValue};
            """);
        try
        {
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == s.DocumentA), "the month is still live");
            Assert.Equal(before, await AnswersAsync(s));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {s.ProjectA}, @FromPeriodKey = {PeriodKeyValue}, @ToPeriodKey = {PeriodKeyValue};");
        }
    }

    private async Task<string> AnswersAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        var reader = Reader(db);
        var data = await reader.GetAsync(s.ProjectA, s.TemplateCode, Year, CancellationToken.None);
        var ids = await reader.SourceDocumentIdsAsync(s.ProjectA, s.TemplateCode, Year, CancellationToken.None);
        var changed = await reader.LastChangedAtAsync(s.ProjectA, s.TemplateCode, Year, CancellationToken.None);
        var values = data is null
            ? "no document"
            : string.Join(", ", data.Values.Select(v => FormattableString.Invariant($"{v.Month} {v.Table} {v.Row} {v.Value:0.00}")));
        return FormattableString.Invariant($"values: {values}; documents: {string.Join(",", ids ?? [])}; changed: {(changed is null ? "never" : "known")}");
    }
}
