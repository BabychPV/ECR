// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.GoneInOneMonth.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>F88: whether numbers go with the switch is asked together with the present run of the month, not in a command of its own.</content>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// The present run of March has a number of a methodology that nothing works out any more (an approved sheet had held it). The next
    /// recalculation of March alone names its column as changed; the one before and the one after change nothing.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-D")]
    public async Task A_number_that_goes_with_a_recalculation_of_one_month_is_a_change_of_its_column()
    {
        var (builder, document) = await ArrangeAsync();
        var (column, version) = await SwitchedOffAsync(document);

        var first = await MarchAloneAsync(builder, document, Press);
        var second = await MarchAloneAsync(builder, document, Press.AddMinutes(10));
        Assert.Empty(second.History.ChangedAfter(first.Id)!);
        Assert.Equal(0, second.AskedForGone);

        await WriteOldNumberAsync(document, second.Id, version);

        var third = await MarchAloneAsync(builder, document, Press.AddMinutes(20));
        Assert.Equal(column, Assert.Single(third.History.ChangedAfter(second.Id)!));
        Assert.Equal(1, third.AskedForGone);
        var fourth = await MarchAloneAsync(builder, document, Press.AddMinutes(30));
        Assert.Empty(fourth.History.ChangedAfter(third.Id)!);
        Assert.Equal(0, fourth.AskedForGone);
    }

    /// <summary>
    /// A run of the whole project is current beside the document's own and has such a number. The document shows its own run only, so nothing
    /// goes: no change is recorded and no command of its own asks for it.
    /// </summary>
    [Fact]
    [Trait("Requirement", OnlyChangedReads)]
    [Trait("AC", "AC-P")]
    public async Task A_number_in_a_run_of_the_project_beside_the_own_run_is_no_change_and_costs_no_command()
    {
        var (builder, document) = await ArrangeAsync();
        var (_, version) = await SwitchedOffAsync(document);
        long ofProject;
        await using (var db = Sql.CreateContext())
        {
            var run = new CalculationRun(document.ProjectId, 202603, triggeredByUserId: null, Press);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            ofProject = run.Id;
        }

        await ExecAsync(
            "UPDATE calc.CalculationRun SET Status = 'Current', FinishedAt = StartedAt WHERE Id = CAST(@id AS bigint);",
            ofProject.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await WriteOldNumberAsync(document, ofProject, version);

        await MarchAloneAsync(builder, document, Press.AddMinutes(10));
        var own = await MarchAloneAsync(builder, document, Press.AddMinutes(20));
        Assert.True(own.Id > ofProject);
        var next = await MarchAloneAsync(builder, document, Press.AddMinutes(30));

        Assert.Empty(next.History.ChangedAfter(own.Id)!);
        Assert.Equal(0, next.AskedForGone);
    }

    /// <summary>A methodology whose binding to a column of the table is switched off.</summary>
    private async Task<(int Column, int VersionId)> SwitchedOffAsync(TestDocument document)
    {
        var column = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: null);
        int version;
        await using (var db = Sql.CreateContext())
        {
            var methodology = new Methodology(
                EcrCode.Create($"GONE_{Guid.NewGuid().ToString("N")[..8]}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var ofIt = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Baseline);
            db.MethodologyVersions.Add(ofIt);
            db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, column, methodology.Id, "old", "{}"));
            await db.SaveChangesAsync();
            version = ofIt.Id;
        }

        await ExecAsync(
            "UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE ColumnDefId = CAST(@id AS int);",
            column.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return (column, version);
    }

    /// <summary>A number of March that the methodology had worked out before it was switched off.</summary>
    private async Task WriteOldNumberAsync(TestDocument document, long run, int version)
    {
        await using var db = Sql.CreateContext();
        var instance = await db.TableInstances
            .Where(i => i.DocumentId == document.DocumentId && i.PeriodKeyValue == 202603 && i.TableDefId == document.TableDefId)
            .Select(i => i.Id)
            .SingleAsync();
        await new CalculationResultStore(db, new TestClock(Press)).WriteResultsAsync(
            run,
            [
                new CalculationOutput(
                    document.DocumentId, "R-9", [new CalculationOutputValue(version, null, "old", 5m, _unitId)], [], TableInstanceId: instance),
            ],
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    /// <summary>A job of March alone, as Quartz runs it for a cascade: not a step of a chain.</summary>
    /// <returns>The run, what it changed, and how often it asked by a command of its own which documents lose numbers.</returns>
    private async Task<(long Id, MonthNumbersHistory History, int AskedForGone)> MarchAloneAsync(
        TestDocumentBuilder builder, TestDocument document, DateTime at)
    {
        var askedForGone = 0;
        await using (var db = builder.CreateContext())
        using (new SqlClientCommandCounter(new CommandTally(), command => Count(command.CommandText)))
        {
            await NewJob(builder, db, at, scheduler: null, lease: null, queue: null)
                .ExecuteAsync(new { document.DocumentId, PeriodKey = 202603 }, new Progress(null), CancellationToken.None);
        }

        await using var check = Sql.CreateContext();
        var run = await check.CalculationRuns.AsNoTracking()
            .SingleAsync(r => r.DocumentId == document.DocumentId && r.PeriodKey == 202603 && r.Status == CalculationRun.CurrentStatus);
        return (run.Id, Assert.IsType<MonthNumbersHistory>(MonthNumbersHistory.Read(run.ModulesProfileJson)), askedForGone);

        bool Count(string text)
        {
            if (text.Contains("SELECT DISTINCT r.DocumentId AS Value", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref askedForGone);
            }

            return true;
        }
    }
}
