// tests/Ecr.Infrastructure.Tests/Persistence/PermitFieldRoleTests.ActualEnd.cs
using System.Data.Common;
using Ecr.Application.Errors;
using Ecr.Application.Permits;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F432: the actual end of a permit ends it for everybody. A calculation, a list of a cell and a report read <c>ValidTo</c>, so every way of writing
/// brings an earlier actual end into it. The type here has field codes that the application doesn't know: only the role tells which field it is.
/// </summary>
public sealed partial class PermitFieldRoleTests
{
    private static readonly DateOnly Ended = new(2026, 10, 1);

    /// <summary>Mutation: <c>ActualEndRule.Limit</c> gives the window back as it came.</summary>
    [Fact]
    [Trait("Finding", "F432")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Actual_end_typed_in_the_form_ends_the_validity_and_clearing_it_gives_back_only_what_is_typed()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        await PublishWithOtherCodesAsync(h);
        await using var create = await h.NextRequestAsync();
        var permit = await create.CreatePermit.HandleAsync(new CreatePermitRequest(TypeCode, "R-1", "North", Issued, From, To, Flags), default);

        await using var first = await h.NextRequestAsync();
        var ended = await first.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(permit.RowVersion, "R-1", "North", Issued, From, To, Ended, Flags), default);
        Assert.Equal((Ended, (DateOnly?)Ended), (ended.ValidTo, ended.ActualEnd));
        Assert.Equal((From, Ended), await WindowAsync(permit.Id));

        // Later than the term: the term stays the end.
        await using var second = await h.NextRequestAsync();
        var later = await second.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(ended.RowVersion, "R-1", "North", Issued, From, Ended, To, Flags), default);
        Assert.Equal((Ended, (DateOnly?)To), (later.ValidTo, later.ActualEnd));

        // Cleared: the term is the one that the person typed beside it.
        await using var third = await h.NextRequestAsync();
        var cleared = await third.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(later.RowVersion, "R-1", "North", Issued, From, To, null, Flags), default);
        Assert.Equal((To, (DateOnly?)null), (cleared.ValidTo, cleared.ActualEnd));

        // Before the start: refused, nothing is written.
        await using var fourth = await h.NextRequestAsync();
        await Assert.ThrowsAsync<BusinessRuleException>(() => fourth.UpdatePermit.HandleAsync(
            permit.Id, new UpdatePermitRequest(cleared.RowVersion, "R-1", "North", Issued, From, To, From, Flags), default));
        Assert.Equal((From, To), await WindowAsync(permit.Id));
    }

    /// <summary>
    /// The last day before the actual end and the day itself: the state in the list of permits, the choice of a calculation and of a cell
    /// (<see cref="RegistryResolver"/>) and the rows of the registry on a day say the same. Mutation: <c>ActualEndRule.Limit</c> gives the window back.
    /// </summary>
    [Fact]
    [Trait("Finding", "F432")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_list_the_choice_and_the_rows_agree_on_the_days_around_the_actual_end()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);
        var id = await SeedActiveAsync(h, headerId);
        await using (var write = await h.NextRequestAsync())
        {
            await write.Writer.UpdateAsync(
                new RegistryEntryUpdateBatch(headerId, [new RegistryEntryUpdate(id, new Dictionary<string, object?> { ["Closed"] = Ended })]), default);
        }

        await using var db = sql.CreateContext();
        var entry = await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == id);
        foreach (var (day, valid) in new[] { (Ended.AddDays(-1), true), (Ended, false), (To.AddDays(-1), false) })
        {
            var rows = await new RegistryRowsQuery(db).PageVisibleEntriesAsync(
                new VisibleEntriesFilter(headerId, day, null, null, [], [id]), after: 0, take: 1, default);
            Assert.Equal(
                (day, valid, valid, valid),
                (day,
                    PermitLifecycle.StatusOf(entry.IsActive, entry.ValidTo, Ended, day) == PermitStatuses.Active,
                    new RegistryResolver().IsSelectable(entry, day),
                    rows.Items.Count == 1));
        }
    }

    /// <summary>The editor of registries, the grid, the import and the load from a source write through one writer.</summary>
    [Fact]
    [Trait("Finding", "F432")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Every_write_of_the_registry_ends_the_record_on_its_actual_end()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);
        var id = await SeedActiveAsync(h, headerId);

        await UpdateAsync(new RegistryEntryUpdate(id, new Dictionary<string, object?> { ["Closed"] = Ended }));
        Assert.Equal((From, Ended), await WindowAsync(id));

        // A source that sends the old term again changes nothing, so nothing is calculated again either.
        Assert.False(await UpdateAsync(new RegistryEntryUpdate(id, new Dictionary<string, object?>()) { Validity = new ValidityWindow(From, To) }));
        Assert.False(await UpdateAsync(new RegistryEntryUpdate(id, new Dictionary<string, object?> { ["Closed"] = Ended }) { Validity = new ValidityWindow(From, To) }));
        Assert.Equal((From, Ended), await WindowAsync(id));

        // The window alone: refused with the date, until the actual end is cleared.
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => SetWindowAsync(id, To));
        Assert.Equal(("err.ECR-REG-0422.validAfterActualEnd", "2026-10-01"), (refused.Details!["messageKey"], refused.Details["actualEnd"]));
        await SetWindowAsync(id, Ended.AddMonths(-1));
        Assert.Equal((From, Ended.AddMonths(-1)), await WindowAsync(id));
        await UpdateAsync(new RegistryEntryUpdate(id, new Dictionary<string, object?> { ["Closed"] = null }) { Validity = new ValidityWindow(From, To) });
        Assert.Equal((From, To), await WindowAsync(id));

        async Task<bool> UpdateAsync(RegistryEntryUpdate update)
        {
            await using var request = await h.NextRequestAsync();
            var result = await request.Writer.UpdateAsync(new RegistryEntryUpdateBatch(headerId, [update]), default);
            Assert.Empty(result.Errors);
            return result.Applied;
        }

        async Task SetWindowAsync(long entryId, DateOnly to)
        {
            await using var request = await h.NextRequestAsync();
            var code = await request.Db.RegistryDefs.Where(d => d.Id == headerId).Select(d => d.Code).SingleAsync();
            await new SetEntryValidityHandler(
                    request.Registries, Substitute.For<Ecr.Application.Ports.IOrphanScanner>(), request.Uow, request.Audit, request.Access, request.User, request.Clock,
                    keys: request.KeyService)
                .HandleAsync(code, entryId, From, to, default);
        }
    }

    /// <summary>Permits written by earlier builds: the migration ends them once. Mutation: drop the update of the keys - the window and the key differ.</summary>
    [Fact]
    [Trait("Finding", "F432")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Migration_ends_the_permits_that_earlier_builds_left_open()
    {
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var headerId = await PublishWithOtherCodesAsync(h);
        var id = await SeedActiveAsync(h, headerId);
        await using (var write = await h.NextRequestAsync())
        {
            await write.Writer.UpdateAsync(
                new RegistryEntryUpdateBatch(headerId, [new RegistryEntryUpdate(id, new Dictionary<string, object?> { ["Closed"] = Ended })]), default);
        }

        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE dic.RegistryEntry SET ValidTo = {To} WHERE Id = {id}; UPDATE dic.RegistryEntryKey SET ValidTo = {To} WHERE RegistryEntryId = {id}");
        var before = await RevisionAsync();

        await db.Database.ExecuteSqlRawAsync(PermitActualEndMigrationSql.EndOnActualEnd);
        Assert.Equal((From, Ended), await WindowAsync(id));
        Assert.Equal(before + 1, await RevisionAsync());

        await db.Database.ExecuteSqlRawAsync(PermitActualEndMigrationSql.EndOnActualEnd);
        Assert.Equal(before + 1, await RevisionAsync());

        async Task<long> RevisionAsync()
            => await db.Database.SqlQuery<long>($"SELECT CAST(DataRevision AS bigint) AS Value FROM cfg.RegistryDef WHERE Id = {headerId}").SingleAsync();
    }

    /// <summary>The ends of eight permits in one save take the commands of one. Mutation: read the values of a record without the prefetch of the batch.</summary>
    [Fact]
    [Trait("Finding", "F432")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ends_of_many_permits_take_as_many_commands_as_of_one()
    {
        var commands = new EndCommandCounter();
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData, null, commands);
        var headerId = await PublishWithOtherCodesAsync(h);
        List<long> ids = [];
        await using (var seed = await h.NextRequestAsync())
        {
            var written = await seed.Writer.WriteAsync(
                new RegistryEntryWriteBatch(headerId, [.. Enumerable.Range(1, 9).Select(i =>
                    new RegistryEntryWrite($"N{i}_{_tag}", new Dictionary<string, object?> { ["Ref"] = $"N-{i}", ["Place"] = "North", ["Closed"] = Ended })
                    {
                        Validity = new ValidityWindow(From, To),
                    })]),
                default);
            Assert.True(written.Applied, string.Join(";", written.Errors.Select(e => e.MessageKey)));
            ids.AddRange(written.Rows.Select(r => r.Entry.Id));
        }

        // The window alone: the actual end is looked for among the stored values.
        var one = await EndAsync(ids[..1]);
        var eight = await EndAsync(ids[1..]);
        Assert.True(one > 0);
        Assert.Equal(one, eight);
        foreach (var id in ids)
        {
            Assert.Equal((From, Ended.AddMonths(-1)), await WindowAsync(id));
        }

        async Task<int> EndAsync(IReadOnlyList<long> some)
        {
            await using var request = await h.NextRequestAsync();
            commands.Count = 0;
            var result = await request.Writer.UpdateAsync(
                new RegistryEntryUpdateBatch(headerId, [.. some.Select(id =>
                    new RegistryEntryUpdate(id, new Dictionary<string, object?>()) { Validity = new ValidityWindow(From, Ended.AddMonths(-1)) })]),
                default);
            Assert.Empty(result.Errors);
            return commands.Count;
        }
    }

    private sealed class EndCommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>The stored window; the rows of the key have the same end, otherwise a new permit with the number would be refused.</summary>
    private async Task<(DateOnly? From, DateOnly? To)> WindowAsync(long entryId)
    {
        await using var db = sql.CreateContext();
        var entry = await db.RegistryEntries.AsNoTracking().Where(e => e.Id == entryId).Select(e => new { e.ValidFrom, e.ValidTo }).SingleAsync();
        var ends = await db.Database.SqlQuery<DateOnly?>($"SELECT ValidTo AS Value FROM dic.RegistryEntryKey WHERE RegistryEntryId = {entryId}").ToListAsync();
        Assert.All(ends, end => Assert.Equal(entry.ValidTo, end));
        return (entry.ValidFrom, entry.ValidTo);
    }
}
