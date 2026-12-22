using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-binding-change-marks-months: which run lifts the mark of a changed binding (the scope of the run), and the list query narrowed to
/// known documents.
/// </summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const string OtherSheet = "sheet:-1";
    private const string ThisSheet = "sheet:this";

    /// <summary>
    /// The binding is changed at hour 2; every run is written as "scope@hour" and replaces the one before. A run of another sheet does not
    /// vouch for this sheet, however complete it looks; the run before it that did calculate the sheet does.
    /// </summary>
    [Theory]
    [InlineData("doc@1 sheet:-1@3", true)]
    [InlineData("sheet:-1@3", true)]
    [InlineData("doc@1 sheet:-1@3 sheet:-1@4", true)]
    [InlineData("doc@3", false)]
    [InlineData("sheet:this@3", false)]
    [InlineData("doc@3 sheet:-1@4", false)]
    [InlineData("sheet:this@3 sheet:-1@4 sheet:-1@5", false)]
    [InlineData("none@3", false)]
    [InlineData("none@3 sheet:-1@4", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Binding_change_marks_until_a_run_that_calculated_the_sheet(string runs, bool stale)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(2));
            foreach (var run in runs.Split(' '))
            {
                var (scope, hour) = (run.Split('@')[0], int.Parse(run.Split('@')[1], System.Globalization.CultureInfo.InvariantCulture));
                await ReleaseMonthRunsAsync(db, chain);
                await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddHours(hour));
                await ScopeOfCurrentRunAsync(db, chain, scope, inputsAsOf: null);
            }

            await AssertEveryReaderAsync(db, chain, stale);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>A run of another sheet that names the moment of the numbers it took over: that moment decides.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Binding_change_is_compared_with_the_moment_of_the_numbers_taken_over(int takenOverFromHour, bool stale)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(2));
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddHours(4));
            await ScopeOfCurrentRunAsync(db, chain, OtherSheet, Now.AddHours(takenOverFromHour));

            await AssertEveryReaderAsync(db, chain, stale);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// The list query (it fixes its join order with a hash join) narrowed to one and to two known documents: SQL Server must still find a
    /// plan (error 8622), and the rows are the same. Both as a filter on the query itself and as the subquery of the document list.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task StaleResults_list_query_narrowed_to_known_documents_has_a_plan(int documents)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(1));
            var fresh = await AddDocumentAsync(db, chain, $"NARROW-{Guid.NewGuid():N}"[..20]);
            long[] ids = documents == 1 ? [chain.DocumentId] : [chain.DocumentId, fresh];
            var one = ids[0];

            Assert.Equal(
                [chain.DocumentId],
                await StaleResultsQuery.Documents(db, YearMonth).Where(r => ids.Contains(r.DocumentId)).Select(r => r.DocumentId).ToListAsync());
            var stale = StaleResultsQuery.Documents(db, YearMonth).Select(r => r.DocumentId);
            var narrowed = documents == 1 ? db.Documents.Where(d => d.Id == one) : db.Documents.Where(d => ids.Contains(d.Id));
            Assert.Equal([chain.DocumentId], await narrowed.Where(d => stale.Contains(d.Id)).Select(d => d.Id).ToListAsync());

            // With literals in the text the optimizer sees the value itself, not a parameter.
            Assert.Equal(
                [chain.DocumentId],
                await StaleResultsQuery.Documents(db, YearMonth).Where(r => EF.Constant(ids).Contains(r.DocumentId)).Select(r => r.DocumentId)
                    .ToListAsync());

            // The document list itself when the map of the month is over its limit: the subquery goes into the page query.
            var page = await new DocumentStore(db) { StaleMapMaxDocuments = 0 }.ListAsync(
                chain.ProjectId, new PeriodKeyFilter(YearMonth), new DocumentListFilter(null, null, ResultsStale: true),
                new CursorRequest(Limit: documents), visibleProjectIds: null, CancellationToken.None);
            Assert.Equal([chain.DocumentId], page.Items.Select(d => d.Id));
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>Records what the current run of the month calculated; "none" - a run from before the scope was recorded.</summary>
    private static Task<int> ScopeOfCurrentRunAsync(EcrDbContext db, TestDocument chain, string scope, DateTime? inputsAsOf)
    {
        var recorded = scope == ThisSheet ? $"sheet:{chain.SheetDefId}" : scope;
        var profile = scope == "none" ? "{}" : $$"""{"inputsScope":"{{recorded}}"}""";
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE calc.CalculationRun SET ModulesProfileJson = {profile}, InputsAsOfUtc = {inputsAsOf}
             WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {YearMonth} AND Status = N'Current';
            """);
    }
}
