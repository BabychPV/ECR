// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.OtherVersion.cs
using System.Data.Common;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-readers-on-another-version: after a move "from month" the months of a year stand on several versions of the template, and the journal names a column
/// by the id it has in the version of its own month. An approved month reads the column all the same.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <remarks>Mutation: the columns of the journal are looked for by their ids - March is approved with a number of 7, February has 11, and no mark.</remarks>
    /// <param name="versions">On how many versions the year stands.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task A_value_of_a_month_on_another_template_version_marks_the_approved_month(int versions)
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        if (versions == 3)
        {
            moved = await OnOtherVersionAsync(moved, month: 1);
            await JournalAsync(moved, month: 1, "5", "5", minutes: 1);
        }

        Assert.Empty(await MarkedOverVersionsAsync(moved));

        await JournalAsync(moved, month: 2, "7", "11", minutes: 1);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(moved));

        await JournalAsync(moved, month: 2, "11", "7", minutes: 2);
        Assert.Empty(await MarkedOverVersionsAsync(moved));
    }

    /// <summary>
    /// February was edited, then moved to another version, then edited back: its two records name two columns, but it is one cell with the value of the
    /// approval.
    /// </summary>
    /// <remarks>Mutation: the ids are translated for the reader only and not in the comparison - two cells, both changed, and a mark for nothing.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task A_value_changed_back_after_the_move_of_its_month_marks_nothing()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "7", "11", minutes: 1);
        var moved = await OnOtherVersionAsync(world, month: 2);
        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(moved));

        await JournalAsync(moved, month: 2, "11", "7", minutes: 2);

        Assert.Empty(await MarkedOverVersionsAsync(moved));
    }

    /// <summary>
    /// F175, F-a. February stands on a version with an input the version of March has not, and there it is calculated into the column March reads. An edit
    /// of that input makes the number of the approved March old, before February is calculated again.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F175")]
    public async Task An_input_that_only_the_other_version_has_marks_the_approved_month()
    {
        var world = await ArrangeAsync();
        await RecordReadsAsync(world);
        await ApproveAsync(world, 3);
        var moved = await OnOtherVersionAsync(world, month: 2);
        int unit;
        int calculated;
        ColumnDef added;
        await using (var db = world.Builder.CreateContext())
        {
            var table = await db.ColumnDefs.Where(c => c.Id == moved.InputColumns[2]).Select(c => c.TableDefId).SingleAsync();
            added = new ColumnDef(table, EcrCode.Create(Code("EXTRA", 2)), Name("EXTRA"), 98, CellDataType.Decimal);
            added.SetMonth(true, 2);
            db.ColumnDefs.Add(added);
            await db.SaveChangesAsync();
            unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var code = Code("X", 2);
            calculated = await db.ColumnDefs.Where(c => c.TableDefId == table && c.Code == code).Select(c => c.Id).SingleAsync();
            await db.CalculationBindings.Where(b => b.TableDefId == table && b.ColumnDefId == calculated).ExecuteDeleteAsync();
        }

        var there = moved with
        {
            Doc = world.Doc with { TableDefId = added.TableDefId },
            InputColumns = new Dictionary<int, int>(moved.InputColumns) { [2] = added.Id },
        };
        await PublishAsync(
            world.Builder, there.Doc, unit, "E" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            "rows from " + world.TableCode + ";\noutput E02: kg = row.EXTRA[2] * 2;", "E02", calculated);
        await ReadsAsync(there, "E02", MethodologyReadField.RecordedMarker, otherMonths: false);
        await ReadsAsync(there, "E02", "EXTRA", otherMonths: true);
        Assert.Empty(await MarkedOverVersionsAsync(world));

        await JournalAsync(there, month: 2, "7", "11", minutes: 1);

        Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world));
    }

    /// <summary>
    /// The versions are kept in memory, so a year on three of them costs as many commands as a year on two; a year on one asks for nothing more than
    /// before.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task The_mark_costs_as_many_commands_with_three_versions_as_with_two()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 1, "7", "11", minutes: 1);
        await JournalAsync(world, month: 2, "7", "11", minutes: 1);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var one = await CommandsAsync(world, memory);

        var two = await OnOtherVersionAsync(world, month: 2);
        await JournalAsync(two, month: 2, "11", "12", minutes: 2);
        var ofTwo = await CommandsAsync(two, memory);

        var three = await OnOtherVersionAsync(two, month: 1);
        await JournalAsync(three, month: 1, "11", "12", minutes: 2);
        var ofThree = await CommandsAsync(three, memory);

        Assert.True(ofTwo == ofThree, $"commands: one version {one}, two {ofTwo}, three {ofThree}");
        // The versions of the columns, the project of the document and its kept renames.
        Assert.True(ofTwo - one is >= 0 and <= 3, $"commands: one version {one}, two {ofTwo}");
    }

    /// <summary>The month stands on a new copy of the version it had, as after a move "from month": the same codes, other ids.</summary>
    private static async Task<World> OnOtherVersionAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var version = await new TemplateVersionStore(db).CloneAsync(
            world.Doc.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Now, CancellationToken.None);
        var table = await db.TableDefs
            .Where(t => t.Code == world.TableCode && db.SheetDefs.Any(s => s.Id == t.SheetDefId && s.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
        var code = Code("IN", month);
        var column = await db.ColumnDefs.Where(c => c.TableDefId == table && c.Code == code).Select(c => c.Id).SingleAsync();
        var (period, instance) = (Period(month), world.Instances[month]);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.TableInstance SET TableDefId = {table} WHERE PeriodKey = {period} AND Id = {instance}"));
        return world with { InputColumns = new Dictionary<int, int>(world.InputColumns) { [month] = column } };
    }

    private static async Task<int[]> MarkedOverVersionsAsync(World world)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = world.Builder.CreateContext();
        return await MarkedOverVersionsAsync(world, db, memory);
    }

    private static async Task<int[]> MarkedOverVersionsAsync(World world, EcrDbContext db, MemoryCache memory)
    {
        var marked = await new DocumentCalcStatusStore(db, metadata: new MetadataCache(memory, db), columnRenames: new ColumnRenameMap(db))
            .ApprovedReadsChangedAsync(world.Doc.DocumentId, default);
        return [.. marked.Select(m => m.PeriodKey).Order()];
    }

    /// <summary>The commands of one answer, once the versions are in memory.</summary>
    private async Task<int> CommandsAsync(World world, MemoryCache memory)
    {
        var commands = 0;
        for (var i = 0; i < 2; i++)
        {
            var counter = new ReadingCommands();
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            Assert.Equal([Period(3)], await MarkedOverVersionsAsync(world, db, memory));
            commands = counter.Count;
        }

        return commands;
    }

    private sealed class ReadingCommands : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }
}
