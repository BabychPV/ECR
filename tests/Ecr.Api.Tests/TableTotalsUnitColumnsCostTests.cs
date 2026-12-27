using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F11: a table of twelve pairs "number column, unit column" asks the database for its totals as often as a table of one pair, and every
/// pair keeps the unit and the defaults of its own. Synthetic data only.
/// </summary>
/// <remarks>
/// MUTATIONS (each turns a test here red): the unit of the first pair for all of them; the default unit of another pair; the rows of a unit
/// counted over all pairs; one statement for each pair; the unit cell looked up for each number instead of each row; no <c>RECOMPILE</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableTotalsUnitColumnsCostTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Rows = 6;
    private const int RowWithoutNumber = 4;
    private const int RowWithoutUnit = 5;
    private const int RowWithEmptyUnit = 6;
    private const decimal DefaultNumber = 7m;

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Twelve_unit_columns_cost_as_many_commands_as_one()
    {
        var one = await TotalsAsync(pairs: 1).ConfigureAwait(true);
        var twelve = await TotalsAsync(pairs: 12).ConfigureAwait(true);

        Assert.True(
            one.Commands.Count == twelve.Commands.Count,
            $"1 pair: {one.Commands.Count}, 12 pairs: {twelve.Commands.Count}\n" + string.Join("\n---\n", twelve.Commands));
    }

    /// <summary>
    /// A plan made for a table of five rows must not serve one of 14,400: with the memory of five rows it took 24.6 s instead of 2.4 s
    /// (SQL Server 2019 Express; the pages are the same, so only the text can be held here). Both kinds of statement, for numbers and for rows.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public async Task The_size_of_another_table_does_not_choose_the_plan(int pairs)
    {
        var read = await TotalsAsync(pairs).ConfigureAwait(true);

        var byUnit = read.Commands.Where(text => text.Contains("DefaultUnit", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, byUnit.Count);
        Assert.All(byUnit, text => Assert.Contains("RECOMPILE", text, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    public async Task Every_pair_keeps_its_own_unit_and_its_own_defaults(int pairs)
    {
        var read = await TotalsAsync(pairs).ConfigureAwait(true);

        for (var pair = 1; pair <= pairs; pair++)
        {
            Assert.Equal(Expected(pair, read.Units), read.Totals[pair - 1]);
        }
    }

    /// <summary>
    /// Sixty number columns before one unit column: the unit of a row is looked up once, not for each number. The last two columns show that
    /// columns with other units, or with none but that of the template row, are not mixed up with them.
    /// </summary>
    [Fact]
    public async Task Number_columns_that_share_a_unit_column_do_not_look_it_up_again()
    {
        const int shared = 60;
        const int rows = 200;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: shared + 5, rowCount: rows).ConfigureAwait(true);
        int[] amounts = [.. doc.ColumnDefIds.Skip(1).Take(shared)];
        var (firstUnit, other, secondUnit, last) = (
            doc.ColumnDefIds[shared + 1], doc.ColumnDefIds[shared + 2], doc.ColumnDefIds[shared + 3], doc.ColumnDefIds[shared + 4]);
        await using var db = builder.CreateContext();
        var units = (await db.Database.SqlQuery<int>($"SELECT TOP (3) Id AS Value FROM uom.Unit ORDER BY Id").ToListAsync().ConfigureAwait(true)).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Unit} WHERE Id IN ({firstUnit}, {secondUnit});
            UPDATE cfg.RowDef SET UnitId = {units[0]} WHERE Id = {doc.RowDefIds[0]};
            """).ConfigureAwait(true);
        for (var row = 1; row <= rows; row++)
        {
            foreach (var column in amounts.Append(other).Append(last))
            {
                Add(row, column, new CellValueData { ValueNumeric = row });
            }

            Add(row, firstUnit, new CellValueData { ValueUnitId = units[row % 3] });
            Add(row, secondUnit, new CellValueData { ValueUnitId = units[(row + 1) % 3] });
        }

        await db.SaveChangesAsync().ConfigureAwait(true);

        List<UnitOfColumn> ofShared = [.. amounts.Select(id => new UnitOfColumn(id, firstUnit, null, WithRows: false))];
        List<UnitOfColumn> all = [.. ofShared, new(other, secondUnit, null, WithRows: false), new(last, null, null, WithRows: false)];
        await db.Database.OpenConnectionAsync().ConfigureAwait(true);
        var reader = new TableTotalsReader(db);
        var (one, _) = await ReadAsync([ofShared[0]]).ConfigureAwait(true);
        var (sixty, groups) = await ReadAsync(ofShared).ConfigureAwait(true);
        var (mixed, groupsOfAll) = await ReadAsync(all).ConfigureAwait(true);

        (int? Unit, decimal Sum, int Count)[] first = [Of(1, 0), Of(2, 0), Of(0, 0)];
        foreach (var column in amounts)
        {
            Assert.Equal(first, UnitsOf(groups, column));
            Assert.Equal(first, UnitsOf(groupsOfAll, column));
        }

        (int? Unit, decimal Sum, int Count)[] ofOther = [Of(2, 1), Of(0, 1), Of(1, 1)];
        (int? Unit, decimal Sum, int Count)[] ofLast = [(units[0], 1m, 1), (null, (rows * (rows + 1) / 2) - 1m, rows - 1)];
        Assert.Equal(ofOther, UnitsOf(groupsOfAll, other));
        Assert.Equal(ofLast, UnitsOf(groupsOfAll, last));

        var pages = $"pages: 1 column {one}, {shared} columns {sixty}, columns with three places of the unit {mixed}";
        Assert.True(sixty <= one * 3 / 2, pages);
        Assert.True(mixed <= one * 3, pages);

        void Add(int row, int column, CellValueData value)
            => db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, doc.RowIds[row - 1], column), doc.TableDefId, value));

        // The rows whose unit is units[index]; the unit column is `shift` further on.
        (int? Unit, decimal Sum, int Count) Of(int index, int shift)
        {
            var own = Enumerable.Range(1, rows).Where(row => (row + shift) % 3 == index).ToList();
            return (units[index], own.Sum(), own.Count);
        }

        static (int? Unit, decimal Sum, int Count)[] UnitsOf(IReadOnlyList<UnitCellGroup> groups, int column)
            => [.. groups.Where(g => g.ColumnDefId == column).Select(g => (g.UnitId, g.Sum, g.Numbers))];

        // The second of two equal readings, by the counter of the session.
        async Task<(long Pages, IReadOnlyList<UnitCellGroup> Groups)> ReadAsync(List<UnitOfColumn> columns)
        {
            await AskAsync().ConfigureAwait(false);
            var before = await PagesAsync().ConfigureAwait(false);
            var result = await AskAsync().ConfigureAwait(false);
            return (await PagesAsync().ConfigureAwait(false) - before, result);

            async Task<IReadOnlyList<UnitCellGroup>> AskAsync()
                => (await reader
                    .UnitGroupsAsync(doc.TableInstanceId, doc.PeriodKey, doc.TableDefId, columns, rowIds: null, [], CancellationToken.None)
                    .ConfigureAwait(false))!;
        }

        Task<long> PagesAsync()
            => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>Every second pair has a number by default, every third a unit by default.</summary>
    private static bool HasDefaultNumber(int pair) => pair % 2 == 1;

    private static bool HasDefaultUnit(int pair) => pair % 3 == 0;

    private static decimal NumberOf(int pair, int row) => (row * 100m) + pair;

    private static int UnitOf(int pair, int row, int[] units) => units[(row + pair) % 3];

    private static int DefaultUnitOf(int pair, int[] units) => units[pair % 2];

    /// <summary>What the page shows, row by row: units in the order they first appear.</summary>
    private static (int? Unit, decimal Sum, int Count)[] Expected(int pair, int[] units)
    {
        var result = new List<(int? Unit, decimal Sum, int Count)>();
        for (var row = 1; row <= Rows; row++)
        {
            if (row == RowWithoutNumber && !HasDefaultNumber(pair))
            {
                continue;
            }

            var number = row == RowWithoutNumber ? DefaultNumber : NumberOf(pair, row);
            int? unit = row switch
            {
                RowWithEmptyUnit => null,
                RowWithoutUnit => HasDefaultUnit(pair) ? DefaultUnitOf(pair, units) : null,
                _ => UnitOf(pair, row, units),
            };
            var at = result.FindIndex(r => r.Unit == unit);
            if (at < 0)
            {
                result.Add((unit, number, 1));
            }
            else
            {
                result[at] = (unit, result[at].Sum + number, result[at].Count + 1);
            }
        }

        return [.. result];
    }

    /// <summary>The totals of a new table and the commands of the second of two equal requests: the structure and the rights are in memory then.</summary>
    private async Task<(List<string> Commands, List<(int? Unit, decimal Sum, int Count)[]> Totals, int[] Units)> TotalsAsync(int pairs)
    {
        var (doc, units) = await ArrangeAsync(pairs).ConfigureAwait(false);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
        var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(false);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300);
        app.Server.PreserveExecutionContext = true;
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
        var url = string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}/totals");
        using (await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(false))
        {
        }

        // Only what asks for this table counts: a reading of settings or of rights that comes in between is not the subject.
        var commands = new List<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true } || !AsksForTheTable(command, doc.TableInstanceId))
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(command.CommandText);
            }

            return true;
        });
        Measuring.Value = new StrongBox<bool>(true);
        List<(int? Unit, decimal Sum, int Count)[]> totals = [];
        try
        {
            using var body = await TableRowsPagingApiTests.GetAsync(client, url).ConfigureAwait(false);
            var columns = body.RootElement.GetProperty("columns");
            for (var pair = 1; pair <= pairs; pair++)
            {
                totals.Add([.. columns.GetProperty(codes[doc.ColumnDefIds[AmountAt(pair)]]).GetProperty("units").EnumerateArray().Select(u => (
                    u.GetProperty("unitId").ValueKind == JsonValueKind.Null ? (int?)null : u.GetProperty("unitId").GetInt32(),
                    decimal.Parse(u.GetProperty("sum").ToString(), CultureInfo.InvariantCulture),
                    u.GetProperty("count").GetInt32()))]);
            }
        }
        finally
        {
            Measuring.Value = null;
        }

        Assert.NotEmpty(commands);
        return (commands, totals, units);
    }

    private static bool AsksForTheTable(DbCommand command, long tableInstanceId)
        => command.Parameters.Cast<DbParameter>().Any(p => p.Value switch
        {
            long id => id == tableInstanceId,
            string ids => ids == string.Create(CultureInfo.InvariantCulture, $"[{tableInstanceId}]"),
            _ => false,
        });

    private static int AmountAt(int pair) => (pair * 2) - 1;

    private static int UnitAt(int pair) => pair * 2;

    private async Task<(TestDocument Doc, int[] Units)> ArrangeAsync(int pairs)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, columnCount: 1 + (pairs * 2), rowCount: Rows).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        var units = (await db.Database.SqlQuery<int>($"SELECT TOP (3) Id AS Value FROM uom.Unit ORDER BY Id").ToListAsync().ConfigureAwait(false)).ToArray();
        for (var pair = 1; pair <= pairs; pair++)
        {
            var (amount, unit) = (doc.ColumnDefIds[AmountAt(pair)], doc.ColumnDefIds[UnitAt(pair)]);
            var number = HasDefaultNumber(pair) ? DefaultNumber.ToString(CultureInfo.InvariantCulture) : null;
            var ofUnit = HasDefaultUnit(pair) ? DefaultUnitOf(pair, units).ToString(CultureInfo.InvariantCulture) : null;
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE cfg.ColumnDef SET DefaultValue = {number} WHERE Id = {amount};
                UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Unit}, DefaultValue = {ofUnit} WHERE Id = {unit};
                """).ConfigureAwait(false);
            for (var row = 1; row <= Rows; row++)
            {
                if (row != RowWithoutNumber)
                {
                    Add(row, amount, new CellValueData { ValueNumeric = NumberOf(pair, row) });
                }

                if (row != RowWithoutUnit)
                {
                    Add(row, unit, row == RowWithEmptyUnit ? new CellValueData { IsEmpty = true } : new CellValueData { ValueUnitId = UnitOf(pair, row, units) });
                }
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return (doc, units);

        void Add(int row, int column, CellValueData value)
            => db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, doc.RowIds[row - 1], column), doc.TableDefId, value));
    }
}
