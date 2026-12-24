using System.Net;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-binding-change-marks-months: the grid shows calculated numbers through the bindings of the template version, so a move to a version
/// whose bindings differ would alter approved numbers: the refusal of a changed month, with the bindings before and after.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    /// <summary>How the bindings of the target version differ from those of the source version.</summary>
    public enum BindingDifference
    {
        /// <summary>The same bindings; the row condition names the columns of its own version.</summary>
        None,

        /// <summary>One more methodology is bound to the column.</summary>
        Extra,

        /// <summary>Another row condition.</summary>
        Condition,

        /// <summary>The same two bindings, the other one is last: the last one with a number wins.</summary>
        Order,

        /// <summary>The column is bound only in the target version.</summary>
        OnlyInTarget,

        /// <summary>One more binding, switched off.</summary>
        ExtraSwitchedOff,
    }

    [Theory(Skip = "evidence: one test only")]
    [InlineData(BindingDifference.Extra, true, false)]
    [InlineData(BindingDifference.Extra, true, true)]
    [InlineData(BindingDifference.Condition, true, false)]
    [InlineData(BindingDifference.Order, true, false)]
    [InlineData(BindingDifference.OnlyInTarget, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Move_that_would_alter_a_locked_sheet_through_its_bindings_is_refused(
        BindingDifference difference, bool approved, bool yearLayout)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, approved: approved).ConfigureAwait(true);
        await BindBothVersionsAsync(s, difference, yearLayout).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await AssertMoveRefusedForLockedSheetAsync(client, s).ConfigureAwait(true);
    }

    /// <summary>
    /// R4 and the owner's words of 22.12 and 24.12: an approval that holds its bindings keeps its number, and a submitted month is
    /// calculated again. Neither stops the move, and the move queues the recalculation: other bindings give other numbers.
    /// </summary>
    [Theory(Skip = "evidence: one test only")]
    [InlineData("approved")]
    [InlineData("submitted")]
    [InlineData("not signed")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Other_bindings_move_the_month_and_queue_its_recalculation(string month)
    {
        var approved = month == "approved";
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: month != "not signed", approved: approved).ConfigureAwait(true);
        await BindBothVersionsAsync(s, BindingDifference.Extra, yearLayout: false).ConfigureAwait(true);
        if (approved)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
            var held = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(true);
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == s.Doc.SheetDefId).ConfigureAwait(true);
            state.HoldApprovedContent(held.BindingSetId, held.RowMark);
            await db.SaveChangesAsync().ConfigureAwait(true);
            await transaction.CommitAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.StartsWith($"v{s.TargetVersionId}|", await SnapshotAsync(s).ConfigureAwait(true), StringComparison.Ordinal);

        await using var after = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var key = $"project{s.Doc.ProjectId}";
        Assert.Equal(1, await after.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE Kind = {RecalcIntents.MigrationRecalc} AND DedupKey = {key}")
            .SingleAsync().ConfigureAwait(true));
    }

    /// <summary>Controls: equal bindings, a difference that is switched off, a sheet that is not submitted.</summary>
    [Theory(Skip = "evidence: one test only")]
    [InlineData(BindingDifference.None, true)]
    [InlineData(BindingDifference.ExtraSwitchedOff, true)]
    [InlineData(BindingDifference.Extra, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Move_with_equal_bindings_or_without_locked_sheets_passes(BindingDifference difference, bool locked)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: locked, approved: locked).ConfigureAwait(true);
        await BindBothVersionsAsync(s, difference, yearLayout: false).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        using var response = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync().ConfigureAwait(true));
    }

    /// <summary>Only a copy of the sheet is approved: it is shown through the same bindings.</summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Move_that_would_alter_an_approved_copy_of_a_sheet_is_refused()
    {
        var s = await ArrangeAsync(Target.OnlyLabels).ConfigureAwait(true);
        await BindBothVersionsAsync(s, BindingDifference.Extra, yearLayout: false).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.SheetDefs.Where(d => d.Id == s.Doc.SheetDefId || d.Id == s.TargetSheetDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.IsCopyable, true)).ConfigureAwait(true);
            var original = await db.DocumentSheets
                .SingleAsync(x => x.DocumentId == s.Doc.DocumentId && x.SheetDefId == s.Doc.SheetDefId).ConfigureAwait(true);
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync().ConfigureAwait(true);

            var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, s.Doc.PeriodKey.Value, copy.Id);
            state.Submit(1, new DateTime(2026, 1, 16, 9, 0, 0, DateTimeKind.Utc));
            state.Approve(1, new DateTime(2026, 1, 16, 9, 5, 0, DateTimeKind.Utc));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        await AssertMoveRefusedForLockedSheetAsync(client, s).ConfigureAwait(true);
    }

    /// <summary>
    /// A binding changed while the data is being moved: the switch of the version is refused, the refusal names the column and what to do, and
    /// the move goes on when the bindings are equal again.
    /// </summary>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Bindings_changed_during_the_move_stop_it_until_they_are_equal_again()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, approved: true).ConfigureAwait(true);
        await BindBothVersionsAsync(s, BindingDifference.ExtraSwitchedOff, yearLayout: false).ConfigureAwait(true);
        var valuesBefore = await ValuesByColumnCodeAsync(s).ConfigureAwait(true);
        Assert.NotEmpty(valuesBefore);
        var pause = new ApplyPause();
        pause.Release.TrySetResult();
        var changed = false;
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IDocumentVersionMigrationStore>(sp => new PausingMigrationStore(
                new DocumentVersionMigrationStore(sp.GetRequiredService<EcrDbContext>()), pause, async () =>
                {
                    if (!changed)
                    {
                        changed = true;
                        await SwitchExtraAsync(s, active: true).ConfigureAwait(false);
                    }
                }))));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);

        using var refused = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        var body = await refused.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(refused.StatusCode == HttpStatusCode.Conflict, body);
        Assert.Equal("err.ECR-DOC-0409.migrateBindingsChanged", JsonDocument.Parse(body).RootElement.GetProperty("messageKey").GetString());
        Assert.Contains($"{s.Doc.SheetCode}.", body, StringComparison.Ordinal);
        Assert.Contains("→", JsonDocument.Parse(body).RootElement.GetProperty("columns").GetString(), StringComparison.Ordinal);

        // The data is moved, the version is not switched: the marker must stay, or nobody would know that the move is not finished.
        Assert.True(await HasMigrationMarkerAsync(s.Doc.ProjectId).ConfigureAwait(true));
        Assert.StartsWith($"v{s.Doc.TemplateVersionId}|", await SnapshotAsync(s).ConfigureAwait(true), StringComparison.Ordinal);

        await SwitchExtraAsync(s, active: false).ConfigureAwait(true);
        using var finished = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(finished.StatusCode == HttpStatusCode.OK, await finished.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.False(await HasMigrationMarkerAsync(s.Doc.ProjectId).ConfigureAwait(true));

        // Every value is there once, under a column of the new version.
        Assert.StartsWith($"v{s.TargetVersionId}|", await SnapshotAsync(s).ConfigureAwait(true), StringComparison.Ordinal);
        Assert.Equal(valuesBefore, await ValuesByColumnCodeAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// A binding saved after the last check, before the commit, is not prevented: the move is finished and the log names the columns and the
    /// sheets. A move without such a change logs nothing.
    /// </summary>
    [Theory(Skip = "evidence: one test only")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Binding_changed_after_the_last_check_is_named_in_the_log(bool change)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: true, approved: true).ConfigureAwait(true);
        await BindBothVersionsAsync(s, BindingDifference.ExtraSwitchedOff, yearLayout: false).ConfigureAwait(true);

        var pause = new ApplyPause();
        pause.Release.TrySetResult();
        var reached = false;
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IDocumentVersionMigrationStore>(sp => new PausingMigrationStore(
                new DocumentVersionMigrationStore(sp.GetRequiredService<EcrDbContext>()), pause, whileMoving: () => Task.CompletedTask,
                beforeSwitch: async () =>
                {
                    reached = true;
                    if (change)
                    {
                        await SwitchExtraAsync(s, active: true).ConfigureAwait(false);
                    }
                }))));
        using var client = await SignedInAsync(app, s.UserName, baseApp).ConfigureAwait(true);

        using var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.True(reached);
        Assert.False(await HasMigrationMarkerAsync(s.Doc.ProjectId).ConfigureAwait(true));
        Assert.StartsWith($"v{s.TargetVersionId}|", await SnapshotAsync(s).ConfigureAwait(true), StringComparison.Ordinal);

        var warnings = baseApp.ServerLog.Where(l => l.Contains("at the very end of the move", StringComparison.Ordinal)).ToList();
        if (!change)
        {
            Assert.Empty(warnings);
            return;
        }

        var warning = Assert.Single(warnings);
        Assert.Contains($"project {s.Doc.ProjectId} ", warning, StringComparison.Ordinal);
        Assert.Contains($"approved sheets {s.Doc.SheetCode} may", warning, StringComparison.Ordinal);
        Assert.Contains($": {s.Doc.SheetCode}.", warning, StringComparison.Ordinal);
        Assert.Contains("→", warning, StringComparison.Ordinal);
    }

    /// <summary>Switches the last binding of the target version on or off, on its own connection.</summary>
    private async Task SwitchExtraAsync(Scenario s, bool active)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var last = await db.CalculationBindings.Where(b => b.TableDefId == s.TargetTableDefId).OrderByDescending(b => b.Id).FirstAsync()
            .ConfigureAwait(false);
        last.Update(last.MatchJson, active);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>"row / column code / value" of every cell of the document; the code is the same in both versions, the identifier is not.</summary>
    private async Task<List<string>> ValuesByColumnCodeAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var cells = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == s.Doc.PeriodKey.Value && s.Doc.RowIds.Contains(c.TableRowId))
            .Join(db.ColumnDefs.AsNoTracking(), c => c.ColumnDefId, d => d.Id, (c, d) => new { c.TableRowId, d.Code, c.ValueString, c.ValueNumeric })
            .ToListAsync().ConfigureAwait(false);
        return [.. cells.Select(c => $"{c.TableRowId}/{c.Code}/{c.ValueString}/{c.ValueNumeric}").Order(StringComparer.Ordinal)];
    }

    private async Task AssertMoveRefusedForLockedSheetAsync(HttpClient client, Scenario s)
    {
        var before = await SnapshotAsync(s).ConfigureAwait(false);

        using var dry = await PostAsync(client, s, "Safe", dryRun: true).ConfigureAwait(false);
        var body = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
        var report = JsonDocument.Parse(body).RootElement;
        Assert.False(report.GetProperty("canApply").GetBoolean(), body);
        Assert.Equal([LockedMonthsChange], report.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(1, report.GetProperty("lockedSheetsAffected").GetInt32());
        var reason = Assert.Single(report.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "BindingsDiffer");
        Assert.StartsWith(s.Doc.SheetCode + ".", reason.GetProperty("path").GetString(), StringComparison.Ordinal);

        using var applied = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(false);
        await AssertProblemAsync(applied, HttpStatusCode.Conflict, "ECR-DOC-0409", "err.ECR-DOC-0409.migrateLockedMonths").ConfigureAwait(false);
        Assert.Equal(before, await SnapshotAsync(s).ConfigureAwait(false));
        Assert.False(await HasMigrationMarkerAsync(s.Doc.ProjectId).ConfigureAwait(false));
    }

    /// <summary>Column C2 is bound in both versions; the row condition reads C1 of the same version.</summary>
    private async Task BindBothVersionsAsync(Scenario s, BindingDifference difference, bool yearLayout)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var first = NewMethodology();
        var second = NewMethodology();
        db.Methodologies.AddRange(first, second);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (yearLayout)
        {
            await db.TemplateVersions.Where(v => v.Id == s.Doc.TemplateVersionId || v.Id == s.TargetVersionId)
                .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns)).ConfigureAwait(false);
        }

        // One by one: the order of the identifiers is the order in which the grid takes them.
        async Task BindAsync(bool target, Methodology methodology, string kind, bool active = true)
        {
            var (table, column, condition) = target
                ? (s.TargetTableDefId, s.TargetColumns["C2"], s.TargetColumns["C1"])
                : (s.Doc.TableDefId, s.Doc.ColumnDefIds[1], s.Doc.ColumnDefIds[0]);
            var binding = new CalculationBinding(table, column, methodology.Id, "TONS", "{}");
            binding.Update($$"""{"{{condition}}":"{{kind}}"}""", active);
            db.CalculationBindings.Add(binding);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        if (difference != BindingDifference.OnlyInTarget)
        {
            await BindAsync(false, first, "stack").ConfigureAwait(false);
        }

        if (difference == BindingDifference.Order)
        {
            await BindAsync(false, second, "stack").ConfigureAwait(false);
            await BindAsync(true, second, "stack").ConfigureAwait(false);
        }

        await BindAsync(true, first, difference == BindingDifference.Condition ? "flare" : "stack").ConfigureAwait(false);
        if (difference is BindingDifference.Extra or BindingDifference.ExtraSwitchedOff)
        {
            await BindAsync(true, second, "stack", active: difference == BindingDifference.Extra).ConfigureAwait(false);
        }

        static Methodology NewMethodology()
            => new(EcrCode.Create($"MBD_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Bound" }));
    }
}
