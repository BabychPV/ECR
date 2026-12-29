// tests/Ecr.Adapters.Tests/Excel/ExcelImportApplyWorkbookTests.PutOff.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>H09: a background import that is put off because a sheet is busy still has its preview when its turn comes.</summary>
public sealed partial class ExcelImportApplyWorkbookTests
{
    /// <summary>
    /// The preview has one minute left when the job finds a sheet that is being submitted. Five minutes later the sheet is free. The
    /// numbers go in; the job does not end with "the preview has expired" for a file the person has confirmed.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task An_import_that_is_put_off_keeps_its_preview()
    {
        var clock = new TestClock(Now);
        var previews = new PreviewsWithTime(clock);
        var (world, first, second) = await PutOffAsync(previews);

        clock.Advance(TimeSpan.FromMinutes(5));
        await RunJobAsync(world, previews);

        Assert.Equal<decimal?>(71m, await NumberAsync(first));
        Assert.Equal<decimal?>(72m, await NumberAsync(second));
        Assert.Null(await previews.FindAsync(Token, CancellationToken.None));   // applied once, never again
    }

    /// <summary>Putting off does not bring back a preview that is gone: it may have been applied meanwhile.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "H09")]
    public async Task A_preview_that_was_applied_meanwhile_does_not_come_back()
    {
        // The job reads it twice: for the cells that stay out and for the apply.
        var previews = new PreviewsWithTime(new TestClock(Now)) { GoneAfterReads = 2 };
        await PutOffAsync(previews);

        Assert.Null(await previews.FindAsync(Token, CancellationToken.None));
    }

    /// <summary>A workbook of two sheets whose preview has one minute left; the second sheet is being submitted, so the job is put off.</summary>
    private async Task<(World World, ExtraTable First, ExtraTable Second)> PutOffAsync(PreviewsWithTime previews)
    {
        var world = await ArrangeAsync([1, 1]);
        var tables = world.Tables.OrderBy(t => t.SheetDefId).ToList();
        await previews.SaveAsync(
            Token, await PlanOfAsync(world, [(tables[0], 71m), (tables[1], 72m)]), TimeSpan.FromMinutes(1), CancellationToken.None);

        await using var other = CreateContext();
        await using var submitting = await other.Database.BeginTransactionAsync();
        await new SheetEditGate(other).EnterSubmitAsync(world.Doc.DocumentId, tables[1].SheetDefId, Period, CancellationToken.None);
        await Assert.ThrowsAsync<JobDeferredException>(() => RunJobAsync(world, previews));
        return (world, tables[0], tables[1]);
    }

    /// <summary>One turn of the job, as the queue gives it: a new context and a new importer, the same task.</summary>
    private async Task RunJobAsync(World world, PreviewsWithTime previews)
    {
        await using var db = CreateContext();
        var profile = new AccessBuilder { UserId = 1 }
            .Permission("Document.View")
            .Permission(ApplyImportHandler.Permission)
            .Grant(ResourceKind.Project, world.Doc.ProjectId, GrantLevel.Write).Build();
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(1);
        await new ExcelImportJob(Parts(db, profile, plan: "", previews: previews).Importer, new JobActorScope(), access, user)
            .ExecuteAsync(new ExcelImportTask(world.Doc.DocumentId, Token), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>The store of previews with the time of the test: what has expired is not found.</summary>
    private sealed class PreviewsWithTime(TestClock clock) : IImportPreviewStore
    {
        private (string Json, DateTime Until)? _stored;
        private int _reads;

        /// <summary>The preview is applied by somebody else after so many reads; 0 - by nobody.</summary>
        public int GoneAfterReads { get; init; }

        public Task SaveAsync(string token, string payloadJson, TimeSpan lifetime, CancellationToken ct)
        {
            _stored = (payloadJson, clock.UtcNow + lifetime);
            return Task.CompletedTask;
        }

        public Task<string?> FindAsync(string token, CancellationToken ct)
        {
            var json = _stored is { } found && found.Until > clock.UtcNow ? found.Json : null;
            if (++_reads == GoneAfterReads)
            {
                _stored = null;
            }

            return Task.FromResult(json);
        }

        public Task RemoveAsync(string token, CancellationToken ct)
        {
            _stored = null;
            return Task.CompletedTask;
        }
    }
}
