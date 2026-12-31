// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.KeptNumberMark.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F419: January is returned to work and calculated while March is still approved. The number they share is kept, so January is still behind the registry and
/// says so. It ends by itself once March is returned and everything is calculated.
/// </summary>
public sealed partial class MonthMirrorSharedNumberTests
{
    /// <summary>Where every month has a table of its own, no number is shared: January gets its new one, and nothing is behind.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F419")]
    public Task A_month_with_its_own_table_keeps_no_number_for_an_approved_one()
        => OnSharedNumberAsync(
            [1, 3], total: false, expected: 15, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Empty(await BehindInJanuaryAsync(s).ConfigureAwait(false));
            },
            marks: false, layout: TemplateLayout.PerMonthCopies, setting: true);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F419")]
    [InlineData(TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(TemplateLayout.YearWithMonthColumns, true)]
    public Task A_month_with_a_number_kept_for_an_approved_one_stays_behind_the_registry(TemplateLayout layout, bool setting)
        => OnSharedNumberAsync(
            [1, 3], total: false, expected: 15, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);

                // Twice: the second calculation comes after one that kept the number already.
                for (var time = 1; time <= 2; time++)
                {
                    await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                    Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));
                    var kept = await BehindInJanuaryAsync(s).ConfigureAwait(false);
                    Assert.True(kept is [{ IsKept: true, SheetCopyId: null } table] && table.TableDefId == s.Doc.TableDefId, $"calculation {time}: [{string.Join("; ", kept)}]");
                    Assert.Equal(FormulaError.YearApprovedCode, Assert.Single(await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false)).Code);
                }

                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 3)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Equal(15m, await SharedAsync(client, page).ConfigureAwait(false));
                Assert.Empty(await BehindInJanuaryAsync(s).ConfigureAwait(false));
            },
            marks: false, layout: layout, setting: setting);

    /// <summary>Nobody can renew the number before March is returned, so January may be submitted as it is; submitted and approved, it is behind no more.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F419")]
    public Task A_month_with_a_kept_number_is_submitted_and_its_mark_ends_with_the_approval()
        => OnSharedNumberAsync(
            [1, 3], total: false, expected: 10, registry: true,
            async (s, app, client, page) =>
            {
                await AddEntryAsync(s, app, client).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 1)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Single(await BehindInJanuaryAsync(s).ConfigureAwait(false));

                var (status, text) = (default(HttpStatusCode), string.Empty);
                await UntilAsync(async () =>
                {
                    using var answer = await WorkflowStepAsync(
                        client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, acknowledgeWarnings = true }).ConfigureAwait(false);
                    (status, text) = (answer.StatusCode, await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
                    return !text.Contains("ownRecalculationPending", StringComparison.Ordinal);
                }).ConfigureAwait(false);
                Assert.True(status == HttpStatusCode.NoContent, $"{(int)status}: {text}");
                await using (var db = s.Builder.CreateContext())
                {
                    var january = await db.ApprovalStates
                        .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == s.Doc.SheetDefId && a.PeriodKey == Jan).ConfigureAwait(false);
                    january.Approve(1, DateTime.UtcNow);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                Assert.Empty(await BehindInJanuaryAsync(s).ConfigureAwait(false));
            });

    /// <summary>The tables of January that are behind a registry. The list, the map of the month and the panel say the same.</summary>
    private static async Task<IReadOnlyList<ChangedFormulaRegistry>> BehindInJanuaryAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var document = s.Doc.DocumentId;
        var one = await new MethodologyStore(db).GetCalculationFreshnessAsync(document, Jan, null, CancellationToken.None).ConfigureAwait(false);
        var many = await new MethodologyStore(db).GetCalculationFreshnessManyAsync(document, [Jan], null, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(one.FormulaRegistries, many[Jan].FormulaRegistries);
        var isBehind = one.FormulaRegistries.Count > 0;
        Assert.Equal(isBehind, one.ChangedRegistryCodes.Count > 0);
        Assert.Equal(isBehind, await StaleResultsByIdsQuery.Documents(db, Jan, [document]).AnyAsync().ConfigureAwait(false));
        Assert.Equal(isBehind, await StaleResultsQuery.Documents(db, Jan).AnyAsync(r => r.DocumentId == document).ConfigureAwait(false));
        return one.FormulaRegistries;
    }
}
