using System.Net;
using Ecr.Application.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The publication of a template version connects its empty result columns, so the version a project moves to has a binding the old
/// one never had. The move passes and queues the calculation; what is approved stays without the new binding.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory(Skip = "evidence: one test only")]
    [InlineData("approved")]
    [InlineData("submitted")]
    [InlineData("not signed")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ms-bindings-on-template-publish")]
    public async Task Column_connected_only_in_the_new_version_moves_the_month_and_queues_its_calculation(string month)
    {
        var approved = month == "approved";
        var s = await ArrangeAsync(Target.OnlyLabels, submitted: month != "not signed", approved: approved).ConfigureAwait(true);
        await BindBothVersionsAsync(s, BindingDifference.OnlyInTarget, yearLayout: false).ConfigureAwait(true);
        if (approved)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
            var held = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(true);
            var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId).ConfigureAwait(true);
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

        if (approved)
        {
            // The approval still holds a set, now of the new sheet, and the connected column is not in it: the number stays as approved.
            var state = await after.ApprovalStates.AsNoTracking().SingleAsync(a => a.DocumentId == s.Doc.DocumentId).ConfigureAwait(true);
            Assert.Equal(s.TargetSheetDefId, state.SheetDefId);
            Assert.NotNull(state.ApprovedBindingSetId);
            Assert.Equal(0, await after.ApprovedBindingSetItems.CountAsync(i => i.SetId == state.ApprovedBindingSetId).ConfigureAwait(true));
        }
    }
}
