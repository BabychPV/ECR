// tests/Ecr.Infrastructure.Tests/Security/OwnerStandInDecisionTests.Writes.cs
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>F384: a write in place of the owner and the end of the entry, two people who set entries at once, and what the entries of others cost.</summary>
public sealed partial class OwnerStandInDecisionTests
{
    /// <summary>The end waits for the write that has begun; the write that begins after it saves nothing.</summary>
    [Fact]
    public async Task Ending_an_entry_waits_for_the_write_and_stops_the_next_one()
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5);
            await using var db = sql.CreateContext();
            await using var late = sql.CreateContext();
            await using var ending = sql.CreateContext();
            var service = At(db, Evening);
            var lateService = At(late, Evening);
            var person = await SeenAsync(service, world, world.First);
            var latePerson = await SeenAsync(lateService, world, world.First);

            await using var write = await db.Database.BeginTransactionAsync();
            await service.HoldStandInsAsync(person, [world.First], CancellationToken.None);

            await using var end = await ending.Database.BeginTransactionAsync();
            var entering = new OwnerStandInStore(ending).EnterAsync(world.Document.ProjectId, world.Owner, CancellationToken.None);
            Assert.NotSame(entering, await Task.WhenAny(entering, Task.Delay(700)));
            await write.CommitAsync();
            await entering;
            (await ending.OwnerStandIns.SingleAsync(s => s.Id == id)).End(world.Person, Evening);
            await ending.SaveChangesAsync();
            await end.CommitAsync();

            await using var again = await late.Database.BeginTransactionAsync();
            await AssertEndedAsync(() => lateService.HoldStandInsAsync(latePerson, [world.First], CancellationToken.None));
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    [Theory]
    [InlineData("terms")]
    [InlineData("owner")]
    [InlineData("mode")]
    public async Task A_write_saves_nothing_when_what_allowed_it_has_changed(string what)
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5);
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            var person = await SeenAsync(service, world, world.First);

            await using (var other = sql.CreateContext())
            {
                switch (what)
                {
                    case "terms":
                        (await other.OwnerStandIns.SingleAsync(s => s.Id == id)).Change(Terms(null, last: 3), world.Owner, Day);
                        await other.SaveChangesAsync();
                        break;
                    case "owner":
                        await other.Documents.Where(d => d.Id == world.First)
                            .ExecuteUpdateAsync(d => d.SetProperty(x => x.CreatedByUserId, world.Person));
                        break;
                    default:
                        await SetModeAsync(other, world.Document, default);
                        break;
                }
            }

            await using var write = await db.Database.BeginTransactionAsync();
            await AssertEndedAsync(() => service.HoldStandInsAsync(person, [world.First], CancellationToken.None));
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>A write that forgot the question must not pass as the write of anybody.</summary>
    [Fact]
    public async Task A_document_nobody_asked_about_is_not_written()
    {
        var world = await ArrangeAsync();
        try
        {
            await AddAsync(world, 0, 5);
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            var person = await SeenAsync(service, world, world.First);

            await using var write = await db.Database.BeginTransactionAsync();
            await service.HoldStandInsAsync(person, [world.First], CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.HoldStandInsAsync(person, [world.First, world.Second], CancellationToken.None));
            Assert.True(person.FirstStandInFor(world.First, out var right));
            Assert.Equal(world.Owner, right?.OwnerUserId);
            Assert.False(person.FirstStandInFor(world.Second, out _));
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>One takes all documents and the other a chosen one, for the same days: the second sees the first.</summary>
    [Fact]
    public async Task Of_two_entries_for_one_document_set_at_once_one_stays()
    {
        var world = await ArrangeAsync();
        try
        {
            using var start = new Barrier(2);
            var added = await Task.WhenAll(Task.Run(() => SetAsync(null)), Task.Run(() => SetAsync([world.Second])));

            Assert.Single(added, a => a);
            await using var db = sql.CreateContext();
            Assert.Equal(1, await db.OwnerStandIns.CountAsync(s => s.ProjectId == world.Document.ProjectId));

            async Task<bool> SetAsync(long[]? documents)
            {
                await using var own = sql.CreateContext();
                var store = new OwnerStandInStore(own);
                await own.Projects.AnyAsync();   // the connection and the model are ready before the start
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                await using var transaction = await own.Database.BeginTransactionAsync();
                await store.EnterAsync(world.Document.ProjectId, world.Owner, CancellationToken.None);
                var terms = Terms(documents);
                if ((await store.ListOverlappingAsync(world.Document.ProjectId, world.Owner, terms, null, CancellationToken.None)).Count > 0)
                {
                    return false;
                }

                store.Add(OwnerStandIn.Create(world.Document.ProjectId, world.Owner, world.Person, terms, world.Owner, Day, Evening));
                await own.SaveChangesAsync();
                await transaction.CommitAsync();
                return true;
            }
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    [Fact]
    public async Task Entries_overlap_by_day_and_document_and_an_ended_one_does_not()
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5, world.First, world.Second);
            await using var db = sql.CreateContext();
            var store = new OwnerStandInStore(db);

            Assert.Equal([id], await FoundAsync(Terms(null), null));
            Assert.Equal([id], await FoundAsync(Terms([world.Second], first: 5, last: 9), null));
            Assert.Empty(await FoundAsync(Terms([world.Third]), null));
            Assert.Empty(await FoundAsync(Terms(null, first: 6, last: 9), null));
            Assert.Empty(await FoundAsync(Terms(null), id));

            (await db.OwnerStandIns.SingleAsync(s => s.Id == id)).End(world.Owner, Evening);
            await db.SaveChangesAsync();
            Assert.Empty(await FoundAsync(Terms(null), null));

            async Task<List<int>> FoundAsync(OwnerStandInTerms terms, int? except)
                => [.. (await store.ListOverlappingAsync(world.Document.ProjectId, world.Owner, terms, except, CancellationToken.None)).Select(s => s.Id)];
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>The chosen documents are rows of their own: the entry gets a new version all the same, and who had the old one is told.</summary>
    [Fact]
    public async Task A_change_of_the_documents_alone_is_a_new_version_of_the_entry()
    {
        var world = await ArrangeAsync();
        try
        {
            var id = await AddAsync(world, 0, 5, world.First);
            var first = await VersionAsync();

            await ChangeAsync(first, world.Second);
            var second = await VersionAsync();
            Assert.NotEqual(first, second);
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => ChangeAsync(first, world.Third));
            Assert.Equal(second, await VersionAsync());

            async Task<byte[]> VersionAsync()
            {
                await using var db = sql.CreateContext();
                return await db.OwnerStandIns.Where(s => s.Id == id).Select(s => s.RowVersion).SingleAsync();
            }

            async Task ChangeAsync(byte[] version, long document)
            {
                await using var db = sql.CreateContext();
                var uow = new UnitOfWork(db);
                await uow.ExecuteInTransactionAsync(
                    async ct =>
                    {
                        var entry = await new OwnerStandInStore(db).FindForChangeAsync(world.Document.ProjectId, id, version, ct);
                        entry!.Change(Terms([document]), world.Owner, Day);
                        await uow.SaveChangesAsync(ct);
                    },
                    CancellationToken.None);
            }
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>02:00 UTC of the 11th is still the 10th there: an entry of the 11th has not begun, though the database offers it already.</summary>
    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task The_day_west_of_UTC_is_the_one_there(int day, bool opens)
    {
        var world = await ArrangeAsync();
        try
        {
            await AddAsync(world, day, day);
            await using var db = sql.CreateContext();
            await db.Projects.Where(p => p.Id == world.Document.ProjectId)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.TimeZoneId, "America/New_York"));

            var person = await At(db, new DateTime(2027, 1, 11, 2, 0, 0, DateTimeKind.Utc)).BuildProfileAsync(world.Person, CancellationToken.None);
            Assert.Equal(opens ? 1 : 0, person.StandIns.Count);
        }
        finally
        {
            await CleanAsync(world);
        }
    }

    /// <summary>Everybody pays this at every request, also who works in place of nobody.</summary>
    [Fact]
    public async Task A_person_without_an_entry_does_not_pay_for_thousands_of_others()
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = sql.CreateContext();
            var service = At(db, Evening);
            await service.BuildProfileAsync(world.Person, CancellationToken.None);   // the caches
            var none = await PagesAsync();
            var other = await UserAsync(db);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.OwnerStandIn (ProjectId, OwnerUserId, StandInUserId, FirstDay, LastDay, AllDocuments, MayApprove, CreatedByUserId, CreatedAt)
                SELECT TOP (4000) {world.Document.ProjectId}, {world.Owner}, {other}, {Day}, {Day}, 1, 0, {world.Owner}, {Evening}
                  FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
                UPDATE STATISTICS doc.OwnerStandIn;
                """);

            var many = await PagesAsync();
            Assert.True(many <= none + 6, $"{none} -> {many} pages");

            async Task<long> PagesAsync()
                => (await PagesOf.SmallestAsync(db, () => service.BuildProfileAsync(world.Person, CancellationToken.None))).Pages;
        }
        finally
        {
            await using (var db = sql.CreateContext())
            {
                await db.OwnerStandIns.Where(s => s.ProjectId == world.Document.ProjectId).ExecuteDeleteAsync();
            }

            await CleanAsync(world);
        }
    }

    /// <summary>Roles with dates need the time zones of the projects: read once, whatever the number of owners.</summary>
    [Fact]
    public async Task Several_owners_with_dated_roles_cost_the_commands_of_one()
    {
        var worlds = new[] { await ArrangeAsync(), await ArrangeAsync(), await ArrangeAsync() };
        try
        {
            await using var db = sql.CreateContext();
            foreach (var world in worlds)
            {
                (await db.RoleAssignments.SingleAsync(a => a.UserId == world.Owner)).SetValidity(Day.AddDays(-30), Day.AddDays(30));
            }

            await db.SaveChangesAsync();
            await AddAsync(worlds[0], 0, 5);
            var one = await CommandsAsync(1);
            foreach (var world in worlds[1..])
            {
                await AddAsync(world with { Person = worlds[0].Person }, 0, 5);
            }

            Assert.Equal(one, await CommandsAsync(3));

            async Task<int> CommandsAsync(int owners)
            {
                var service = At(db, Evening);
                await service.BuildProfileAsync(worlds[0].Person, CancellationToken.None);   // the caches
                using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value);
                Measuring.Value = true;
                try
                {
                    var person = await service.BuildProfileAsync(worlds[0].Person, CancellationToken.None);
                    Assert.Equal(owners, person.StandIns.Count(s => s.Owner.MayOwnDocumentsIn(s.ProjectId)));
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
            foreach (var world in worlds)
            {
                await CleanAsync(world);
            }
        }
    }

    private static OwnerStandInTerms Terms(long[]? documents, int first = 0, int last = 5)
        => new(Day.AddDays(first), Day.AddDays(last), documents, MayApprove: false);

    private static async Task<AccessProfile> SeenAsync(AccessDecisionService service, World world, long document)
    {
        var person = await service.BuildProfileAsync(world.Person, CancellationToken.None);
        Assert.True((await service.CanReadDocumentAsync(person, document, CancellationToken.None)).IsAllowed);
        return person;
    }

    private static async Task AssertEndedAsync(Func<Task> write)
    {
        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(write);
        Assert.Equal("err.ECR-DOC-0409.standInEnded", refusal.Details?["messageKey"]);
    }
}
