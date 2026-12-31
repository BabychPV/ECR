// tests/Ecr.Infrastructure.Tests/Security/OwnerStandInDecisionTests.Reading.cs
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>F384: the entries reach the profile of the person at every request, by the days of the project.</summary>
public sealed partial class OwnerStandInDecisionTests
{
    /// <summary>In Almaty (+5) it is the 11th already.</summary>
    private static readonly DateTime Evening = new(2027, 1, 10, 20, 0, 0, DateTimeKind.Utc);

    private static readonly DateOnly Day = new(2027, 1, 11);
    private static readonly AsyncLocal<bool> Measuring = new();

    private AccessDecisionService At(EcrDbContext db, DateTime now) => new(
        db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(now), Substitute.For<ICurrentUser>(),
        new WorkflowStore(db));

    [Theory]
    [InlineData(-3, -1, false)]
    [InlineData(-3, 0, true)]
    [InlineData(0, 0, true)]
    [InlineData(1, 5, false)]
    public async Task An_entry_works_on_its_days_in_the_time_zone_of_the_project(int first, int last, bool opens)
    {
        var world = await ArrangeAsync();
        try
        {
            await AddAsync(world, first, last);
            await using var db = sql.CreateContext();
            var service = At(db, Evening);

            var alone = await service.BuildProfileAsync(world.Person, CancellationToken.None);
            var together = await service.BuildProfilesAsync([world.Person, world.Owner], CancellationToken.None);

            Assert.Equal(opens, (await service.CanReadDocumentAsync(alone, world.Third, CancellationToken.None)).IsAllowed);
            Assert.Equal(alone.CacheKey, together[world.Person].CacheKey);
            Assert.Equal(opens ? 1 : 0, together[world.Person].StandIns.Count);
            Assert.Empty(together[world.Owner].StandIns);
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    [Fact]
    public async Task What_ends_the_entry_or_the_access_of_the_owner_works_at_the_next_request()
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5, world.Second);
            Assert.Equal((true, false), (await OpensAsync(world.Second), await OpensAsync(world.Third)));

            await using var db = sql.CreateContext();
            await db.Users.Where(u => u.Id == world.Owner).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
            Assert.False(await OpensAsync(world.Second));
            await db.Users.Where(u => u.Id == world.Owner).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, true));
            Assert.True(await OpensAsync(world.Second));

            await SetModeAsync(db, world.Document, default);
            Assert.False(await OpensAsync(world.Second));
            await SetModeAsync(db, world.Document, DocumentAccessMode.OwnerScoped);

            var roles = await db.RoleAssignments.Where(a => a.UserId == world.Owner).ToListAsync();
            db.RoleAssignments.RemoveRange(roles);
            await db.SaveChangesAsync();
            Assert.False(await OpensAsync(world.Second));
            await using (var again = sql.CreateContext())
            {
                await GiveRoleAsync(again, world);
            }

            Assert.True(await OpensAsync(world.Second));

            var entry = await db.OwnerStandIns.SingleAsync(s => s.Id == id);
            entry.End(world.Person, Evening);
            await db.SaveChangesAsync();
            Assert.False(await OpensAsync(world.Second));
        }
        finally
        {
            await CleanAsync(world);
        }

        async Task<bool> OpensAsync(long document)
        {
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            var person = await service.BuildProfileAsync(world.Person, CancellationToken.None);
            return (await service.CanReadDocumentAsync(person, document, CancellationToken.None)).IsAllowed;
        }
    }

    [Fact]
    public async Task A_deleted_document_leaves_the_entries_it_was_chosen_in()
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5, world.Second, world.Third);
            await using var db = sql.CreateContext();
            await new DocumentDeletionStore(db).DeleteAsync(world.Second, CancellationToken.None);

            Assert.Equal(
                [world.Third], await db.OwnerStandInDocuments.Where(d => d.StandInId == id).Select(d => d.DocumentId).ToListAsync());
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>Nobody else pays; the person pays the same for one entry and for many.</summary>
    [Fact]
    public async Task Reading_the_entries_costs_two_commands_at_most_and_only_the_person()
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);

            var before = await CountAsync();
            await AddAsync(world, 0, 5, world.First);
            var one = await CountAsync();
            for (var i = 0; i < 12; i++)
            {
                await AddAsync(world, 0, 5, world.Second, world.Third);
            }

            var many = await CountAsync();
            Assert.Equal(before + 2, one);
            Assert.Equal(one, many);

            async Task<int> CountAsync()
            {
                await service.BuildProfileAsync(world.Person, CancellationToken.None);   // the caches
                counter.Tally.Reset();
                Measuring.Value = true;
                try
                {
                    await service.BuildProfileAsync(world.Person, CancellationToken.None);
                    return counter.Tally.Snapshot().Total;
                }
                finally
                {
                    Measuring.Value = false;
                }
            }
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    private async Task<int> AddAsync(World world, int first, int last, params long[] documents)
    {
        await using var db = sql.CreateContext();
        await db.Projects.Where(p => p.Id == world.Document.ProjectId)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.TimeZoneId, "Asia/Almaty"));
        var entry = OwnerStandIn.Create(
            world.Document.ProjectId, world.Owner, world.Person,
            new OwnerStandInTerms(Day.AddDays(first), Day.AddDays(last), documents.Length == 0 ? null : documents, MayApprove: false),
            byUserId: world.Owner, today: Day.AddDays(first), Evening);
        db.OwnerStandIns.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }
}
