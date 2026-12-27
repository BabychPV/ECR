using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-binding-change-marks-months: a binding changed while a project was closed. The months must not show the old numbers as current after
/// the project is opened again (<see cref="UnlockedMonthRecalculation.MarkAsync"/>, what the opening calls), and they are calculated again.
/// </summary>
/// <remarks>
/// The change goes through the handler of the page. Two states: the year is still in its place, and the year was moved to the archive - then
/// the save reaches no month, and nothing but the record of the change is left of it.
/// Mutation: drop the call of <c>FindOlderThanBindingsAsync</c> - the archived year is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-binding-change-marks-months")]
public sealed partial class ClosedProjectBindingChangeTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>A binding of another published methodology is added on the page while the project is closed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Binding_added_while_the_project_was_closed_marks_and_queues_the_month_after_it_opens(bool yearInArchive)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "AB", Now.AddDays(-10));
        var period = f.Document.PeriodKey.Value;
        await using var db = f.Builder.CreateContext();
        await SetStatusAsync(f, ProjectStatus.Archived);
        if (yearInArchive)
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES ({period}, 1, {Now});");
        }

        try
        {
            await SaveBindingAsync(db, f, other);
        }
        finally
        {
            // What the return of the year from the archive does.
            await db.Database.ExecuteSqlAsync($"DELETE FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {period} AND ArchiveRunId = 1;");
        }

        await SetStatusAsync(f, ProjectStatus.Active);
        var queued = await OpenAsync(f);

        var freshness = await FreshnessAsync(f);
        Assert.True(freshness.IsStale, $"not marked, inputsChangedAt={freshness.InputsChangedAt:O}");
        Assert.Equal(1, queued);
    }

    /// <summary>
    /// What stays out when the project opens, by the real rule (<see cref="CalculationTrigger.FilterRecalculableAsync"/>): the approved sheet
    /// keeps its number, also while another sheet of the month is open, and a month whose window is over is opened by a person only.
    /// A month that is closed inside the window is calculated, as after a published methodology.
    /// </summary>
    [Theory]
    [InlineData("approved sheet", 0)]
    [InlineData("closed, window is over", 0)]
    [InlineData("closed, inside the window", 1)]
    public async Task Opening_leaves_an_approved_sheet_and_a_month_outside_the_window_alone(string month, int expected)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "AB", Now.AddDays(-10));
        var period = f.Document.PeriodKey.Value;
        await using var db = f.Builder.CreateContext();
        if (month == "approved sheet")
        {
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, period);
            state.Submit(1, Now.AddMinutes(10));
            state.Approve(1, Now.AddMinutes(20));
            db.ApprovalStates.Add(state);
            await using var transaction = await db.Database.BeginTransactionAsync();
            var held = await new ApprovedContentStore(db).CaptureAsync(f.Document.SheetDefId, CancellationToken.None);
            state.HoldApprovedContent(held.BindingSetId, held.RowMark);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET WindowOffsetDays = 0 WHERE Id = {f.Document.ProjectId};
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {f.Document.ProjectId};
                """);
        }

        // Only an active project has a window.
        await SetStatusAsync(f, ProjectStatus.Active);
        await SaveBindingAsync(db, f, other);

        Assert.Equal(expected, await OpenAsync(f, month == "closed, window is over" ? Now.AddYears(5) : null));
    }

    /// <summary>
    /// The original is approved and a copy of the sheet is in work: a binding changed meanwhile makes the number of the copy an old one, so the month is found.
    /// Also when the project has moved from a later month on, and the sheets of the document name the version of that month.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "B14")]
    public async Task An_approved_original_does_not_hide_its_copy_in_work(bool moved)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "AB", Now.AddDays(-10));
        var (document, sheet, period) = (f.Document.DocumentId, f.Document.SheetDefId, f.Document.PeriodKey.Value);
        await using var db = f.Builder.CreateContext();
        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(document, sheet, period);
        state.Submit(1, Now.AddMinutes(10));
        state.Approve(1, Now.AddMinutes(20));
        db.ApprovalStates.Add(state);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var held = await new ApprovedContentStore(db).CaptureAsync(sheet, CancellationToken.None);
            state.HoldApprovedContent(held.BindingSetId, held.RowMark);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await SaveBindingAsync(db, f, other);
        Assert.Empty(await FoundAsync());

        db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(document, sheet));
        await db.SaveChangesAsync();
        _ = await new DocumentSheetCopyStore(db).AddCopyAsync(document, sheet, CancellationToken.None);
        if (moved)
        {
            var version = await new TemplateVersionStore(db).CloneAsync(
                f.Document.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Now, CancellationToken.None);
            var there = await db.SheetDefs
                .Where(s => s.TemplateVersionId == version && db.SheetDefs.Any(o => o.Id == sheet && o.Code == s.Code)).Select(s => s.Id).SingleAsync();
            Assert.Equal(2, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.DocumentSheet SET SheetDefId = {there} WHERE DocumentId = {document} AND SheetDefId = {sheet}"));
        }

        Assert.Equal([new OutOfDateMarks.SheetMonth(document, period, sheet)], await FoundAsync());

        Task<List<OutOfDateMarks.SheetMonth>> FoundAsync()
            => UnlockedMonthRecalculation.FindOlderThanBindingsAsync(db, new UnlockedMonths(f.Document.ProjectId), CancellationToken.None);
    }

    /// <summary>
    /// fx-closed-months-queued: the project is open, a binding is changed. Every state except Approved is recalculated, also a month closed
    /// for input; an archived project and a month after the window stay out by the real rule of the trigger.
    /// </summary>
    /// <param name="month">State of the month.</param>
    /// <param name="queued">A job is expected.</param>
    /// <param name="merges">The queue keeps one job for the document and year (in the database); otherwise one for each month.</param>
    [Theory]
    [InlineData("open", true, true)]
    [InlineData("closed", true, true)]
    [InlineData("closed", true, false)]
    [InlineData("closed and submitted", true, true)]
    [InlineData("closed and submitted", true, false)]
    [InlineData("closed and approved", false, true)]
    [InlineData("closed, window is over", false, true)]
    [InlineData("closed, window is over", false, false)]
    [InlineData("closed, project archived", false, true)]
    [Trait("Requirement", "fx-closed-months-queued")]
    public async Task Changed_binding_queues_every_month_that_may_be_recalculated(string month, bool queued, bool merges)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "AB", Now.AddDays(-10));
        await using var db = f.Builder.CreateContext();
        await SetStatusAsync(f, month.EndsWith("archived", StringComparison.Ordinal) ? ProjectStatus.Archived : ProjectStatus.Active);
        if (month != "open")
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET WindowOffsetDays = 0 WHERE Id = {f.Document.ProjectId};
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {f.Document.ProjectId};
                """);
        }

        if (month is "closed and submitted" or "closed and approved")
        {
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Document.PeriodKey.Value);
            state.Submit(1, Now.AddMinutes(10));
            if (month == "closed and approved")
            {
                state.Approve(1, Now.AddMinutes(20));
            }

            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.MergesCascadePeriods.Returns(merges);
        var clock = new TestClock(month.EndsWith("over", StringComparison.Ordinal) ? Now.AddYears(5) : Now.AddHours(1));
        var trigger = new CalculationTrigger(
            jobs, new PeriodStore(db, clock), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));
        if (month == "closed and approved")
        {
            // The approved month has a number of this column, so the change itself is refused.
            _ = await Assert.ThrowsAsync<BusinessRuleException>(() => SaveBindingAsync(db, f, other, trigger: trigger));
        }
        else
        {
            await SaveBindingAsync(db, f, other, trigger: trigger);
            Assert.True((await FreshnessAsync(f)).IsStale || month == "closed, project archived", "The month is not marked.");
        }

        var targets = jobs.ReceivedCalls().Where(c => c.GetMethodInfo().Name.StartsWith("Enqueue", StringComparison.Ordinal))
            .Select(c => c.GetArguments()[0] as string).ToList();
        List<string?> expected = [];
        if (queued)
        {
            expected.Add(merges
                ? CalculationTrigger.SourceCascadeTargetOf(f.Document.DocumentId, f.Document.PeriodKey.Value / 100)
                : CalculationTrigger.DependentsTargetOf(f.Document.DocumentId, f.Document.PeriodKey));
        }

        Assert.Equal(expected, targets);
    }

    /// <summary>Control: nothing changed since the last calculation, so opening the project marks and queues nothing.</summary>
    [Fact]
    public async Task Opening_without_a_change_marks_nothing()
    {
        var f = await ArrangeAsync();

        Assert.Equal(0, await OpenAsync(f));
        Assert.False((await FreshnessAsync(f)).IsStale);
    }

    /// <summary>
    /// A methodology cannot give results in a year table with its months in rows: they would be kept under the first month, and an approved month
    /// could not protect those of its rows. The same table without months of rows takes the binding.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "fx-month-rows-two-numbers")]
    public async Task A_table_with_its_months_in_rows_takes_no_methodology(bool months)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "MR", Now.AddDays(-10));
        await using var db = f.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.PerPeriodInstance} WHERE Id = {f.Document.TableDefId};");
        if (months)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RowDef SET MonthNumber = 1 WHERE Id = {f.Document.RowDefIds[0]};");
        }

        var router = Substitute.For<IMonthColumnRouter>();
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var save = () => SaveBindingAsync(db, f, other, new MetadataCache(memory, db), router);

        if (months)
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(save);
            Assert.Equal("err.ECR-TMPL-0422.rowMonthBinding", refused.Details!["messageKey"]);
            Assert.True(refused.Details.ContainsKey("tableName") && refused.Details.ContainsKey("columnName"), "The refusal shows codes only.");
        }
        else
        {
            await save();
        }

        await using var check = f.Builder.CreateContext();
        Assert.Equal(!months, await check.CalculationBindings.AnyAsync(b => b.TableDefId == f.Document.TableDefId && b.MethodologyId == other));
    }

    /// <summary>
    /// E17: the result of a methodology belongs to a month, and a column kept once for the year cannot hold it. A version with such a binding is not
    /// published, so a published one takes none either; its month columns do, and a draft may still change its layout.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [Trait("Finding", "E17")]
    public async Task A_column_kept_once_for_the_year_takes_no_methodology_in_a_published_version(bool published, bool monthColumn, bool taken)
    {
        var f = await ArrangeAsync();
        var other = await PublishedMethodologyAsync(f.Builder, "YC", Now.AddDays(-10));
        await using var db = f.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.MonthsInColumns} WHERE Id = {f.Document.TableDefId};
            UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated}, IsMonthColumn = {monthColumn}, MonthNumber = {(monthColumn ? (int?)1 : null)}
             WHERE Id = {f.Document.ColumnDefIds[1]};
            UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {f.Document.TemplateVersionId};
            """);
        if (published)
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1 WHERE Id = {f.Document.TemplateVersionId}");
        }

        using var memory = new MemoryCache(new MemoryCacheOptions());
        var save = () => SaveBindingAsync(db, f, other, new MetadataCache(memory, db));

        if (taken)
        {
            await save();
        }
        else
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(save);
            Assert.Equal("err.ECR-TMPL-0422.yearLayoutNonMonthBinding", refused.Details!["messageKey"]);
        }

        await using var check = f.Builder.CreateContext();
        Assert.Equal(taken, await check.CalculationBindings.AnyAsync(b => b.TableDefId == f.Document.TableDefId && b.MethodologyId == other));
    }

    /// <summary>
    /// E17: a binding saved on such a column before it was refused can be switched off. An approval that holds its bindings goes on showing its number
    /// and stops nothing; one from before the bindings were held says what to do, and after the sheet is returned to work the binding goes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "E17")]
    public async Task An_earlier_binding_of_a_column_kept_once_for_the_year_can_be_switched_off(bool heldByApproval)
    {
        var f = await ArrangeAsync();
        await using var db = f.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.MonthsInColumns} WHERE Id = {f.Document.TableDefId};
            UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated}, IsMonthColumn = 0, MonthNumber = NULL WHERE Id = {f.Document.ColumnDefIds[0]};
            UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {f.Document.TemplateVersionId};
            """);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1 WHERE Id = {f.Document.TemplateVersionId}");

        var state = new Ecr.Domain.Entities.Workflow.ApprovalState(f.Document.DocumentId, f.Document.SheetDefId, f.Document.PeriodKey.Value);
        state.Submit(1, Now.AddMinutes(10));
        state.Approve(1, Now.AddMinutes(20));
        db.ApprovalStates.Add(state);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            if (heldByApproval)
            {
                var held = await new ApprovedContentStore(db).CaptureAsync(f.Document.SheetDefId, CancellationToken.None);
                state.HoldApprovedContent(held.BindingSetId, held.RowMark);
            }

            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var methodology = await db.CalculationBindings.AsNoTracking().Where(b => b.TableDefId == f.Document.TableDefId).Select(b => b.MethodologyId).SingleAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        async Task SwitchOffAsync()
        {
            await using var own = f.Builder.CreateContext();
            await SaveBindingAsync(own, f, methodology, new MetadataCache(memory, own), columnNo: 0, output: "E_CO2", isActive: false);
        }

        if (!heldByApproval)
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(SwitchOffAsync);
            Assert.Equal("err.ECR-CALC-0422.bindingChangesApproved", refused.Details!["messageKey"]);
            state.Reopen(1, "Binding", Now.AddMinutes(30));
            await db.SaveChangesAsync();
        }

        await SwitchOffAsync();

        await using var check = f.Builder.CreateContext();
        Assert.False(await check.CalculationBindings.Where(b => b.TableDefId == f.Document.TableDefId).Select(b => b.IsActive).SingleAsync());
    }

    private static async Task SaveBindingAsync(
        EcrDbContext db, Fixture f, int methodologyId, IMetadataCache? metadata = null, IMonthColumnRouter? router = null,
        ICalculationTrigger? trigger = null, int columnNo = 1, string output = "E_CH4", bool isActive = true)
    {
        var column = f.Document.ColumnDefIds[columnNo];
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Calculated} WHERE Id = {column} AND DataType <> {(byte)CellDataType.Calculated};");
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(SaveCalculationBindingHandler.Permission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");
        var clock = new TestClock(Now.AddHours(1));
        _ = await new SaveCalculationBindingHandler(
                new CalculationBindingStore(db), new MethodologyDraftStore(db), new MethodologyStore(db), new UnitOfWork(db, clock), access, user,
                new AuditWriter(db), clock, new TemplateVersionStore(db), new Repository<TableDef, int>(db), new Repository<SheetDef, int>(db),
                bindingMonths: new BindingMonthStore(db, clock), recalculation: trigger, metadata: metadata, monthRouter: router)
            .HandleAsync(methodologyId, column, output, "{}", isActive, CancellationToken.None);
    }

    private sealed record Fixture(TestDocumentBuilder Builder, TestDocument Document, int RegistryId, string RegistryCode);

    private async Task<CalculationFreshness> FreshnessAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        return await new MethodologyStore(db).GetCalculationFreshnessAsync(
            f.Document.DocumentId, f.Document.PeriodKey.Value, null, CancellationToken.None);
    }

    private static async Task SetStatusAsync(Fixture f, ProjectStatus status)
    {
        await using var db = f.Builder.CreateContext();
        _ = await db.Projects.Where(p => p.Id == f.Document.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status));
    }

    /// <summary>The opening of the project: the marks and the months to recalculate, as the window change and the activation ask.</summary>
    private static async Task<int> OpenAsync(Fixture f, DateTime? at = null)
    {
        await using var db = f.Builder.CreateContext();
        var clock = new TestClock(at ?? Now.AddHours(2));
        var trigger = new CalculationTrigger(
            Substitute.For<IBackgroundJobScheduler>(), new PeriodStore(db, clock), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db));
        var outbox = Substitute.For<IRecalcOutbox>();
        RecalcIntent? stored = null;
        _ = outbox.AddAsync(Arg.Do<RecalcIntent>(intent => stored = intent), Arg.Any<CancellationToken>()).Returns(new RecalcIntentRef(1));
        var service = new UnlockedMonthRecalculation(db, trigger, Substitute.For<IBackgroundJobScheduler>(), outbox, clock);
        await using var transaction = await db.Database.BeginTransactionAsync();
        _ = await service.MarkAsync(new UnlockedMonths(f.Document.ProjectId), CancellationToken.None);
        await transaction.CommitAsync();
        return stored is null
            ? 0
            : RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(stored.PayloadJson).Documents.Sum(d => d.PeriodKeys.Count);
    }

    /// <summary>
    /// A month calculated by a current run at <see cref="Now"/>: a published methodology bound to the first column gave a result of
    /// the document; its version reads a registry that has not changed since.
    /// </summary>
    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await builder.OpenPeriodAsync(document);
        var methodology = await PublishedMethodologyAsync(builder, "CB", Now.AddDays(-10));

        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"CR{tag}"), Name("Registry"), isTemporal: false);
        registry.MarkDataChanged(Now.AddDays(-1));
        db.RegistryDefs.Add(registry);
        var versionId = await db.MethodologyVersions.Where(v => v.MethodologyId == methodology).Select(v => v.Id).SingleAsync();
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[0], methodology, "E_CO2", "{}"));
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(versionId, "F1", registry.Id, "X"));

        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, triggeredByUserId: null, Now, document.DocumentId);
        run.Complete("Succeeded", Now.AddMinutes(1), """{"inputsScope":"doc"}""", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(Now)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "R-1", [new CalculationOutputValue(versionId, null, "E_CO2", 1m, unitId)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();

        await using (var check = builder.CreateContext())
        {
            var before = await new MethodologyStore(check).GetCalculationFreshnessAsync(
                document.DocumentId, document.PeriodKey.Value, null, CancellationToken.None);
            Assert.True(before.CalculatedAt is not null && !before.IsStale, "precondition: the month is calculated and up to date");
        }

        return new Fixture(builder, document, registry.Id, registry.Code);
    }

    private static async Task<int> PublishedMethodologyAsync(TestDocumentBuilder builder, string prefix, DateTime at)
    {
        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"{prefix}{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Name(prefix));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(version.AddFormula(EcrCode.Create("F1"), "1", FormulaResultType.Number, null));
        db.MethodologyOutputs.Add(new MethodologyOutput(version.Id, EcrCode.Create("E_CH4"), await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync()));
        version.Publish(1, "test", new DateOnly(2025, 1, 1), testsPassed: true, at);
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
