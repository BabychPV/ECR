// tests/Ecr.Api.Tests/ApprovedMarkForecastTests.OtherRules.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Ecr.Api.Tests.DocumentVersionMigrationTests;

namespace Ecr.Api.Tests;

/// <content>A version without approval, and a number of the year that stays because one month of the year is closed.</content>
public sealed partial class ApprovedMarkForecastTests
{
    /// <summary>
    /// The version after the move has no approval, so the approvals of the months that move mean nothing any more and none of them is named. Those of other
    /// templates do, so the list is asked for all the same.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_asks_about_other_documents_when_the_new_version_has_no_approval()
    {
        using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
        {
            Migrate = false,
            OpenPeriods = [March, April],
            BeforeMigrateAsync = async world =>
            {
                await AddCalculationAsync(world, otherFormula: true, mainApproved: 0, readerApproved: April).ConfigureAwait(false);
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)WorkflowMode.None} WHERE Id = {world.TargetVersionId}").ConfigureAwait(false);
            },
        }).ConfigureAwait(true);

        var own = await CheckAsync(w).ConfigureAwait(true);
        Assert.Equal(0, own.TryGetProperty("approvedMarkMonths", out var months) && months.ValueKind == System.Text.Json.JsonValueKind.Number ? months.GetInt32() : 0);

        var asked = new OtherDocumentForecast(new ApprovedMonthToMark(w.DocumentId, w.S.Doc.SheetCode, April));
        using var app = new EcrApiFactory(sql) { ExtraServices = services => services.AddSingleton<IApprovedMarkForecast>(asked) };
        using var client = await SignedInAsync(app, w.S.UserName).ConfigureAwait(true);
        var others = await CheckAsync(w, client).ConfigureAwait(true);

        Assert.True(asked.Question?.TargetHasNoApproval);
        Assert.Equal(1, others.GetProperty("approvedMarkMonths").GetInt32());
    }

    /// <summary>
    /// The formula of a total of the year is taken away. The number goes and the approved April that reads it is marked; with one month of the year closed the
    /// number stays, and so does April.
    /// </summary>
    [Theory]
    [InlineData(false, "SHR|209904")]
    [InlineData(true, "")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F268")]
    public async Task The_check_knows_that_a_closed_month_keeps_the_number_of_the_year(bool closed, string expected)
    {
        FromMonthWorld? built = null;
        try
        {
            using var w = await _move.ArrangeFromMonthAsync(new FromMonthOptions
            {
                Migrate = false,
                FromPeriodKey = January,
                OpenPeriods = YearMonths,
                BeforeMigrateAsync = async world =>
                {
                    built = world;
                    await AddYearTotalAsync(world, approveMain: false, readerOfApril: true).ConfigureAwait(false);
                    await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

                    // The reader fills a column of April: a number of no month would belong to no approval.
                    foreach (var version in new[] { world.SourceVersionId, world.TargetVersionId })
                    {
                        await InDraftAsync(db, version, async () => await db.Database.ExecuteSqlAsync(
                            $"""
                             UPDATE c SET IsMonthColumn = 1, MonthNumber = 4
                               FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS t ON t.Id = c.TableDefId JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                              WHERE s.TemplateVersionId = {version} AND t.Code = N'TSR' AND c.Code = N'BSR'
                             """).ConfigureAwait(false)).ConfigureAwait(false);
                    }

                    await InDraftAsync(db, world.TargetVersionId, async () => await db.Database.ExecuteSqlAsync(
                        $"""
                         DELETE d FROM cfg.FormulaDependency AS d JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId WHERE f.TableDefId = {world.S.TargetTableDefId};
                         DELETE FROM cfg.FormulaDef WHERE TableDefId = {world.S.TargetTableDefId};
                         """).ConfigureAwait(false)).ConfigureAwait(false);
                    if (closed)
                    {
                        var month = await db.Periods.SingleAsync(p => p.ProjectId == world.S.Doc.ProjectId && p.PeriodKeyValue == March).ConfigureAwait(false);
                        month.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }
                },
            }).ConfigureAwait(true);
            Assert.Empty(await MarkedAsync(w).ConfigureAwait(true));

            var named = await NamedAsync(w).ConfigureAwait(true);
            await MigrateFromMonthAsync(w).ConfigureAwait(true);

            var marked = await MarkedAsync(w).ConfigureAwait(true);
            Assert.Equal(expected, string.Join(';', named.Select(m => $"{m.Sheet}|{m.PeriodKey}")));
            Assert.True(named.Select(m => m.PeriodKey).SequenceEqual(marked), await WhyAsync(w).ConfigureAwait(true));
        }
        finally
        {
            if (built is not null)
            {
                await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
                await YearLayoutCleanup.ResetAsync(db, [built.SourceVersionId, built.TargetVersionId]).ConfigureAwait(true);
            }
        }
    }

    /// <summary>Knows one month of a document of another template.</summary>
    private sealed class OtherDocumentForecast(ApprovedMonthToMark month) : IApprovedMarkForecast
    {
        public ApprovedMarkQuestion? Question { get; private set; }

        public Task<IReadOnlyList<ApprovedMonthToMark>> FindAsync(ApprovedMarkQuestion move, CancellationToken ct)
        {
            Question = move;
            return Task.FromResult<IReadOnlyList<ApprovedMonthToMark>>([month]);
        }

        public Task<bool> CalculationOwedAsync(ApprovedMarkQuestion move, CancellationToken ct) => Task.FromResult(false);
    }
}
