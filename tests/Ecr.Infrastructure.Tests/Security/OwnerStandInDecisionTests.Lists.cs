// tests/Ecr.Infrastructure.Tests/Security/OwnerStandInDecisionTests.Lists.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>F384: the documents of the entries for lists, and the people of the entries for letters and names on the page.</summary>
public sealed partial class OwnerStandInDecisionTests
{
    /// <summary>The page of a project costs the same with one entry as with several, chosen documents and names included.</summary>
    [Fact]
    public async Task The_page_of_entries_costs_the_same_for_one_and_for_several()
    {
        var world = await ArrangeAsync();
        try
        {
            await AddAsync(world, 0, 1, world.First);
            var one = await ReadAsync(1);
            await AddAsync(world, 2, 3, world.First, world.Second);
            await AddAsync(world, 4, 5);
            await AddAsync(world, 6, 7, world.Second);
            Assert.Equal(one, await ReadAsync(4));
        }
        finally
        {
            await CleanAsync(world);
        }

        async Task<int> ReadAsync(int expected)
        {
            await using var db = sql.CreateContext();
            var query = new OwnerStandInQuery(db, new TestClock(Evening));
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            Measuring.Value = true;
            try
            {
                var rows = await query.ListAsync(new OwnerStandInFilter(ProjectId: world.Document.ProjectId, OwnerUserId: world.Owner), 200, CancellationToken.None);
                Assert.Equal(expected, rows.Count);
                return counter.Tally.Snapshot().Total;
            }
            finally
            {
                Measuring.Value = false;
            }
        }
    }

    /// <summary>One statement for one chosen document and for all the owner has; what the owner gave away is not among them.</summary>
    [Fact]
    public async Task The_documents_of_the_entries_are_found_by_one_command()
    {
        var world = await ArrangeAsync();
        try
        {
            await AssertFindsAsync(0, []);
            await AddAsync(world, 0, 5, world.First, world.Third);
            await AssertFindsAsync(1, [world.First, world.Third]);

            await using (var db = sql.CreateContext())
            {
                await db.Documents.Where(d => d.Id == world.Third).ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, world.Person));
            }

            await AssertFindsAsync(1, [world.First]);
            await AddAsync(world, 0, 5);
            await AssertFindsAsync(1, [world.First, world.Second]);
        }
        finally
        {
            await CleanAsync(world);
        }

        async Task AssertFindsAsync(int commands, long[] documents)
        {
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            var person = await service.BuildProfileAsync(world.Person, CancellationToken.None);
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
            Measuring.Value = true;
            try
            {
                var found = await service.StandInDocumentsAsync(person, CancellationToken.None);
                Assert.All(found.Values, right => Assert.Equal(world.Owner, right.OwnerUserId));
                Assert.Equal(commands, counter.Tally.Snapshot().Total);
                Assert.Equal(documents.Order(), found.Keys.Order());
            }
            finally
            {
                Measuring.Value = false;
            }
        }
    }

    /// <summary>20:00 UTC of the 10th is the 11th there. The people are those of today, and approve only by the entry that says so.</summary>
    [Fact]
    public async Task Letters_and_names_know_who_works_in_place_of_the_owner_today()
    {
        var world = await ArrangeAsync();
        try
        {
            await AddAsync(world, 1, 5, world.First);
            await AddAsync(world, -3, -1, world.Third);
            var id = await AddAsync(world, 0, 0, world.Second);
            await using var db = sql.CreateContext();
            var state = new ApprovalState(world.Second, world.Document.SheetDefId, world.Document.PeriodKey.Value);
            state.Submit(world.Owner, Evening);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            var name = await db.Users.Where(u => u.Id == world.Person).Select(u => u.DisplayName).SingleAsync();
            var mail = new SheetWorkflowMailStore(db, new TestClock(Evening), new ConfigurationBuilder().Build());

            Assert.Empty(await mail.CurrentStandInsAsync(world.First, CancellationToken.None));
            Assert.Empty(await mail.CurrentStandInsAsync(world.Third, CancellationToken.None));
            var today = Assert.Single(await mail.CurrentStandInsAsync(world.Second, CancellationToken.None));
            Assert.Equal((world.Second, world.Person, false), (today.DocumentId, today.UserId, today.MayApprove));
            await AssertNamesAsync(approves: false);

            await db.OwnerStandIns.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.MayApprove, true));
            Assert.True(Assert.Single(await mail.CurrentStandInsAsync(world.Second, CancellationToken.None)).MayApprove);
            await AssertNamesAsync(approves: true);

            await SetModeAsync(db, world.Document, DocumentAccessMode.Legacy);
            Assert.Empty(await mail.CurrentStandInsAsync(world.Second, CancellationToken.None));
            await SetModeAsync(db, world.Document, DocumentAccessMode.OwnerScoped);

            async Task AssertNamesAsync(bool approves)
            {
                var period = world.Document.PeriodKey.Value;
                var asked = await new StepApproverStore(db, new TestClock(Evening), new WorkflowStore(db))
                    .LoadAsync(world.Second, period, 50, CancellationToken.None);
                Assert.Equal(approves, asked!.Candidates.Any(c => c.UserId == world.Person));

                var people = await new CampaignDocumentStore(db, new TestClock(Evening))
                    .ResponsibleAsync(period, [world.First, world.Second], CancellationToken.None);
                Assert.Contains(name, people[world.Second].DataEntry);
                Assert.Equal(approves, people[world.Second].Approvers.Contains(name));
                Assert.DoesNotContain(name, people[world.First].DataEntry);
            }
        }
        finally
        {
            await CleanAsync(world);
        }
    }
}
