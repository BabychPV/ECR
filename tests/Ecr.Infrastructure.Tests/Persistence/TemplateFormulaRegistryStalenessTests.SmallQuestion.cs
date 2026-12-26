using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The small question "is no formula behind in any of the months" and the full state of the same months: whatever makes a number of a formula old there
/// must be seen here too. A yes lets a submission pass without another look, so a reason it does not know is an old number without a word.
/// </summary>
/// <remarks>
/// Mutation proof: take <c>SheetNameChanged</c> out of the origins that <c>StaleFormulaRegistries.NothingBehind</c> asks - its row is red.
/// ⚠ A new reason that <c>OldNumbersRead</c> takes from the state of a month gets a row here.
/// </remarks>
public sealed partial class TemplateFormulaRegistryStalenessTests
{
    private const int SecondMonth = 202602;

    /// <summary>Why a number of a formula may be old, as <see cref="CalculationFreshness"/> tells it.</summary>
    public enum OldBecause
    {
        /// <summary>A registry changed after the run of the month.</summary>
        RegistryAfterRun,

        /// <summary>A registry changed, and the month has only a mark of it, no run.</summary>
        MarkWithoutRun,

        /// <summary>A registry changed, and only one sheet has been calculated since.</summary>
        RegistryBeforeRunOfOneSheet,

        /// <summary>A job of the formulas was lost.</summary>
        LostJob,

        /// <summary>The header of the document changed.</summary>
        Header,

        /// <summary>The name of a sheet changed.</summary>
        SheetName,
    }

    /// <summary>
    /// The second month has one reason, the first one is up to date: the full state names that reason of the second month alone, and the small question does
    /// not say that nothing is behind. About the first month alone it does.
    /// </summary>
    /// <param name="because">The reason.</param>
    [Theory]
    [InlineData(OldBecause.RegistryAfterRun)]
    [InlineData(OldBecause.MarkWithoutRun)]
    [InlineData(OldBecause.RegistryBeforeRunOfOneSheet)]
    [InlineData(OldBecause.LostJob)]
    [InlineData(OldBecause.Header)]
    [InlineData(OldBecause.SheetName)]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public async Task Every_reason_in_the_second_month_is_seen_by_the_small_question(OldBecause because)
    {
        var (registry, document, calculated) = await TwoMonthsAsync();
        var first = document.PeriodKey.Value;
        var changed = calculated.AddMinutes(10);
        await RunOfMonthAsync(document, first, calculated.AddMinutes(30));
        switch (because)
        {
            case OldBecause.RegistryAfterRun:
                await RunOfMonthAsync(document, SecondMonth, calculated);
                await ChangedAtAsync(registry.Id, changed);
                break;
            case OldBecause.MarkWithoutRun:
                await MarkAsync(document, CellChangeOrigins.RegistryChanged, changed, registry.Code);
                break;
            case OldBecause.RegistryBeforeRunOfOneSheet:
                await RunOfMonthAsync(document, SecondMonth, calculated.AddMinutes(20), ofSheet: document.SheetDefId, fullAsOf: calculated);
                await ChangedAtAsync(registry.Id, changed);
                break;
            default:
                await RunOfMonthAsync(document, SecondMonth, calculated);
                await MarkAsync(
                    document,
                    because switch
                    {
                        OldBecause.LostJob => CellChangeOrigins.FormulasNotWorkedOut,
                        OldBecause.Header => CellChangeOrigins.HeaderChanged,
                        _ => CellChangeOrigins.SheetNameChanged,
                    },
                    changed);
                break;
        }

        await using var db = _builder.CreateContext();
        var store = new MethodologyStore(db);
        var months = await store.GetCalculationFreshnessManyAsync(document.DocumentId, [first, SecondMonth], null, CancellationToken.None);
        Assert.Empty(ReasonsOf(months[first]));
        Assert.Equal([because], ReasonsOf(months[SecondMonth]));

        Assert.False(await store.NoFormulaIsBehindAsync(document.DocumentId, [first, SecondMonth], CancellationToken.None));
        Assert.True(await store.NoFormulaIsBehindAsync(document.DocumentId, [first], CancellationToken.None));
    }

    /// <summary>
    /// Both months are calculated after the registry and after a mark, and a row was added later: the full state names no reason, and the small question says
    /// that nothing is behind. Otherwise a no to everything would pass the test above.
    /// </summary>
    [Fact]
    [Trait("Requirement", "perf-validation-of-a-year")]
    public async Task Nothing_is_behind_in_two_months_calculated_after_every_change()
    {
        var (registry, document, calculated) = await TwoMonthsAsync();
        var first = document.PeriodKey.Value;
        await ChangedAtAsync(registry.Id, calculated.AddMinutes(-20));
        await MarkAsync(document, CellChangeOrigins.SheetNameChanged, calculated.AddMinutes(-10));
        await RunOfMonthAsync(document, first, calculated);
        await RunOfMonthAsync(document, SecondMonth, calculated);
        await MarkAsync(document, "UserEdit", calculated.AddMinutes(10));

        await using var db = _builder.CreateContext();
        var store = new MethodologyStore(db);
        var months = await store.GetCalculationFreshnessManyAsync(document.DocumentId, [first, SecondMonth], null, CancellationToken.None);
        Assert.Empty(ReasonsOf(months[first]));
        Assert.Empty(ReasonsOf(months[SecondMonth]));
        Assert.True(await store.NoFormulaIsBehindAsync(document.DocumentId, [first, SecondMonth], CancellationToken.None));
    }

    private static List<OldBecause> ReasonsOf(CalculationFreshness month)
    {
        var reasons = new List<OldBecause>();
        if (month.FormulaRegistries.Count > 0)
        {
            reasons.Add(month.RunStartedAt is null ? OldBecause.MarkWithoutRun : OldBecause.RegistryAfterRun);
        }

        if (month.RegistriesBeforeSheetRun.Count > 0)
        {
            reasons.Add(OldBecause.RegistryBeforeRunOfOneSheet);
        }

        if (month.LostFormulaTables.Count > 0)
        {
            reasons.Add(OldBecause.LostJob);
        }

        if (month.HeaderChangedAt is not null)
        {
            reasons.Add(OldBecause.Header);
        }

        if (month.RenamedSheetTables.Count > 0)
        {
            reasons.Add(OldBecause.SheetName);
        }

        return reasons;
    }

    /// <summary>A document with its table in two months and a formula that reads a registry which never changed; no run yet.</summary>
    /// <returns>Also a moment an hour ago, in whole seconds: what follows is written relative to it.</returns>
    private async Task<(RegistryDef Registry, TestDocument Document, DateTime Calculated)> TwoMonthsAsync()
    {
        var registry = await RegistryAsync();
        await ChangedAtAsync(registry.Id, null);
        var document = await _builder.BuildAsync();
        await _builder.AddPeriodInstanceAsync(document, new PeriodKey(SecondMonth));
        await AddFormulaAsync(document, registry);
        var hourAgo = DateTime.UtcNow.AddHours(-1);
        return (registry, document, hourAgo.AddTicks(-(hourAgo.Ticks % TimeSpan.TicksPerSecond)));
    }

    private async Task ChangedAtAsync(int registryId, DateTime? at)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = {at} WHERE Id = {registryId}");
    }

    /// <summary>A current run of the document in one month; <paramref name="ofSheet"/> - of this sheet only.</summary>
    private async Task RunOfMonthAsync(TestDocument document, int periodKey, DateTime startedAt, int? ofSheet = null, DateTime? fullAsOf = null)
    {
        await using var db = _builder.CreateContext();
        var run = new CalculationRun(document.ProjectId, periodKey, null, startedAt, document.DocumentId);
        run.Complete("Succeeded", startedAt, ofSheet is { } sheet ? $$"""{"modules":[],"inputsScope":"sheet:{{sheet}}"}""" : null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        var since = fullAsOf ?? startedAt;
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET FullAsOfUtc = {since} WHERE Id = {run.Id}");
    }

    /// <summary>An entry of the row journal in the second month.</summary>
    private async Task MarkAsync(TestDocument document, string origin, DateTime at, string? correlation = null)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                                       ChangedByUserId, Origin, CorrelationId)
            VALUES ({at}, {document.DocumentId}, {SecondMonth}, 0, {document.TableDefId}, 0, N'', 1, 1, {origin}, {correlation})
            """);
    }
}
