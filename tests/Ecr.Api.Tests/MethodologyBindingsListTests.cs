// tests/Ecr.Api.Tests/MethodologyBindingsListTests.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// perf-methodology-bindings-list: opening the bindings of a methodology costs the same number of SQL commands whatever the
/// number of bindings, and the list has the same rows, values and order as before. Real store, real SQL Server.
/// </summary>
/// <remarks>
/// Every template version keeps its own copies of the bindings, so one methodology collects thousands of them. The handler
/// used to read the code of each bound column with a command of its own.
/// </remarks>
[Collection("SqlServer")]
public sealed class MethodologyBindingsListTests(SqlServerFixture sql)
{
    private static int _tag;

    /// <summary>AC-P: 10 and 1 000 bindings, the same number of commands.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-P")]
    public async Task List_runs_the_same_number_of_commands_for_10_and_1000_bindings()
    {
        var small = await MeasureAsync(await SeedAsync(10).ConfigureAwait(true)).ConfigureAwait(true);
        var large = await MeasureAsync(await SeedAsync(1_000).ConfigureAwait(true)).ConfigureAwait(true);

        // An empty answer would be cheap too.
        Assert.Equal(10, small.Rows);
        Assert.Equal(1_000, large.Rows);
        Assert.True(
            small.Commands == large.Commands,
            $"10 bindings: {small.Commands} commands, 1000 bindings: {large.Commands} commands.\n10 bindings:\n{small.Detail}");
    }

    /// <summary>
    /// AC-1, AC-U: the rows of two template versions, one of them published, switched-off bindings, two outputs of one column and
    /// a removed column (its code stays empty) — in the order "column, output". The expected list is built here from the
    /// stored rows, one lookup per binding, and not with the store that the handler uses.
    /// </summary>
    /// <param name="count">Number of bindings.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(6_000)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-methodology-bindings-list AC-1")]
    public async Task List_keeps_its_content_and_order(int count)
    {
        var methodologyId = await SeedAsync(count).ConfigureAwait(true);

        await using var db = Context(counter: null);
        var stored = await db.CalculationBindings.AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .ToListAsync().ConfigureAwait(true);
        var tableIds = stored.Select(b => b.TableDefId).Distinct().ToList();
        var tables = await db.TableDefs.AsNoTracking()
            .Where(t => tableIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id).ConfigureAwait(true);
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => tableIds.Contains(c.TableDefId))
            .ToDictionaryAsync(c => c.Id).ConfigureAwait(true);
        var expected = stored
            .OrderBy(b => b.ColumnDefId).ThenBy(b => b.OutputCode, StringComparer.Ordinal)
            .Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                (string?)tables[b.TableDefId].Code,
                tables[b.TableDefId].NameL10n.Get("en"),
                columns[b.ColumnDefId].IsDeleted ? null : (string?)columns[b.ColumnDefId].Code))
            .ToList();

        var list = await Handler(db).HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(count, list.Count);
        Assert.Equal(
            expected,
            list.Select(b => (
                b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MatchJson, b.IsActive,
                b.TableCode, b.TableNameL10n?.Get("en"), b.ColumnCode)));
        if (count > 1)
        {
            Assert.Equal(2, list.Select(b => b.TableCode).Distinct().Count());
            Assert.Contains(list, b => !b.IsActive);
            Assert.Single(list, b => b.ColumnCode is null);
        }
    }

    private async Task<(int Commands, int Rows, string Detail)> MeasureAsync(int methodologyId)
    {
        var counter = new DbCommandCounter();
        await using var db = Context(counter);
        var handler = Handler(db);

        // The first command of a connection brings the service commands of EF with it.
        await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(false);
        counter.Tally.Reset();
        IReadOnlyList<CalculationBindingDto> list =
            await handler.HandleAsync(methodologyId, CancellationToken.None).ConfigureAwait(false);
        var seen = counter.Tally.Snapshot();
        return (seen.Total, list.Count, seen.Format());
    }

    /// <summary>
    /// A methodology with <paramref name="count"/> bindings: the first half on a draft template version, the rest on a published
    /// one. From two bindings on: the first column takes two outputs, every seventh binding is switched off and the second
    /// column is removed (it is on the draft version: a published one is immutable).
    /// </summary>
    private async Task<int> SeedAsync(int count)
    {
        var tag = Interlocked.Increment(ref _tag).ToString(CultureInfo.InvariantCulture);
        await using var db = Context(counter: null);
        var code = $"BLIST{tag}_{Guid.NewGuid():N}"[..24];
        var methodology = new Methodology(EcrCode.Create(code), Name(code));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (count == 0)
        {
            return methodology.Id;
        }

        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var columns = new List<ColumnDef>();
        var columnCount = count == 1 ? 1 : count - 1;
        int[] parts = count == 1 ? [1] : [columnCount / 2, columnCount - (columnCount / 2)];
        for (var part = 0; part < parts.Length; part++)
        {
            var document = await builder.BuildAsync(rowCount: 1).ConfigureAwait(false);
            ColumnDef[] added =
            [
                .. Enumerable.Range(1, parts[part]).Select(i =>
                {
                    var column = $"OUT_{i.ToString("00000", CultureInfo.InvariantCulture)}";
                    return new ColumnDef(document.TableDefId, EcrCode.Create(column), Name(column), 100 + i, CellDataType.Calculated);
                }),
            ];
            db.ColumnDefs.AddRange(added);
            await db.SaveChangesAsync().ConfigureAwait(false);
            columns.AddRange(added);
            if (part == 1)
            {
                var version = await db.TemplateVersions.SingleAsync(v => v.Id == document.TemplateVersionId).ConfigureAwait(false);
                version.Publish(1, DateTime.UtcNow);
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        var bindings = columns
            .Select(c => new CalculationBinding(c.TableDefId, c.Id, methodology.Id, "OUT_B", "{}"))
            .ToList();
        if (count > 1)
        {
            // Written last, but listed first: the order is by output, not by id.
            bindings.Add(new CalculationBinding(columns[0].TableDefId, columns[0].Id, methodology.Id, "OUT_A", """{"KIND":"x"}"""));
        }

        for (var i = 6; i < bindings.Count; i += 7)
        {
            bindings[i].Update(bindings[i].MatchJson, isActive: false);
        }

        db.CalculationBindings.AddRange(bindings);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (count > 1)
        {
            var removed = columns[1].Id;
            await db.ColumnDefs.Where(c => c.Id == removed)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDeleted, true)).ConfigureAwait(false);
        }

        return methodology.Id;
    }

    private static ListCalculationBindingsHandler Handler(EcrDbContext db)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(ListCalculationBindingsHandler.Permission).Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        return new ListCalculationBindingsHandler(new CalculationBindingStore(db), new MethodologyDraftStore(db), access, user);
    }

    private EcrDbContext Context(DbCommandCounter? counter)
    {
        var options = new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"));
        if (counter is not null)
        {
            options.AddInterceptors(counter);
        }

        return new EcrDbContext(options.Options);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
