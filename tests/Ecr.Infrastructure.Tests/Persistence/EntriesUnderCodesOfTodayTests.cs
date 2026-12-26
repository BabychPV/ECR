// tests/Ecr.Infrastructure.Tests/Persistence/EntriesUnderCodesOfTodayTests.cs
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F188: a number typed into the column of all months, on whichever version, belongs to the column of its month today, also when the project has
/// moved on to another year version since. The move with the map is the second of three versions here.
/// </summary>
/// <remarks>Mutations: take the pairs of the map as they are - nothing is found on the last version; leave the versions before the move out.</remarks>
[Collection("SqlServer")]
public sealed class EntriesUnderCodesOfTodayTests(SqlServerFixture sql)
{
    private sealed record Moves(EcrDbContext Db, TestDocument Doc, int FirstF, int SecondF, int TableId, Dictionary<int, ColumnOfToday> Today, int M03, int M04);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task An_entry_of_a_month_is_found_after_two_moves()
    {
        var s = await ArrangeAsync();
        await using var db = s.Db;
        await EventAsync(s, """[{"o":%F,"m":3,"n":%3},{"o":%F,"m":4,"n":%4}]""");
        var entries = new EntriesUnderCodesOfToday(db);

        Assert.Equal(
            new EntriesUnderCodesOfToday.EntryOfMonth[]
            {
                new(s.FirstF, 3, s.M03, false), new(s.FirstF, 4, s.M04, false), new(s.SecondF, 3, s.M03, false), new(s.SecondF, 4, s.M04, false),
            }.OrderBy(e => (e.Id, e.Month)),
            (await OfMonthsAsync(entries, s)).OrderBy(e => (e.Id, e.Month)));

        // An event that comes meanwhile is seen, by the same load too.
        await EventAsync(s, """[{"o":%F,"m":3,"n":%4}]""");
        Assert.Equal(6, (await OfMonthsAsync(entries, s)).Count);
    }

    /// <summary>
    /// A second move of the project after the answer was remembered, on the same version of this template too: that of another of its templates, or one
    /// made by another server. Both servers see it at the next load, also when its transaction ended an hour after the time in its event.
    /// </summary>
    /// <remarks>Mutation: answer from the memory without reading the events since.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task A_move_that_comes_after_the_answer_was_remembered_is_seen()
    {
        var s = await ArrangeAsync();
        await using var db = s.Db;
        using var one = new MonthMoveMemory();
        using var other = new MonthMoveMemory();
        await EventAsync(s, """[{"o":%F,"m":3,"n":%3}]""");
        foreach (var memory in new[] { one, other })
        {
            Assert.Equal(2, (await OfMonthsAsync(new EntriesUnderCodesOfToday(db, memory), s)).Count);
        }

        await EventAsync(s, """[{"o":%F,"m":4,"n":%4}]""", ago: 60);
        foreach (var memory in new[] { one, other })
        {
            Assert.Equal(4, (await OfMonthsAsync(new EntriesUnderCodesOfToday(db, memory), s)).Count);
            Assert.Equal(4, (await OfMonthsAsync(new EntriesUnderCodesOfToday(db, memory), s)).Count);
        }
    }

    /// <summary>The events before the answer are not read again: this is what the memory is for.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task Old_events_are_not_read_again()
    {
        var s = await ArrangeAsync();
        await using var db = s.Db;
        using var memory = new MonthMoveMemory();
        await EventAsync(s, """[{"o":%F,"m":3,"n":%3}]""");
        Assert.Equal(2, (await OfMonthsAsync(new EntriesUnderCodesOfToday(db, memory), s)).Count);

        await EventAsync(s, """[{"o":%F,"m":4,"n":%4}]""", ago: 3 * 24 * 60);
        Assert.Equal(2, (await OfMonthsAsync(new EntriesUnderCodesOfToday(db, memory), s)).Count);
    }

    /// <summary>No event says where the months went, or its text is cut: the same columns by the usual code, and every one of them in doubt.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task Without_the_map_the_columns_are_known_by_their_usual_codes_and_in_doubt(bool cut)
    {
        var s = await ArrangeAsync();
        await using var db = s.Db;
        if (cut)
        {
            await EventAsync(s, """[{"o":%F,"m":3""", closed: false);
        }

        var found = await OfMonthsAsync(new EntriesUnderCodesOfToday(db), s);

        Assert.All(found, e => Assert.True(e.Doubt));
        Assert.Contains(found, e => (e.Id, e.Month, e.Column) == (s.SecondF, 3, s.M03));
        Assert.DoesNotContain(found, e => (e.Id, e.Column) == (s.SecondF, s.M03) && e.Month != 3);
    }

    /// <summary>The move had nothing to put into months: a column it dropped holds no month column.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task A_move_without_a_map_leaves_nothing_in_doubt()
    {
        var s = await ArrangeAsync();
        await using var db = s.Db;
        await EventAsync(s, "null");

        Assert.Empty(await OfMonthsAsync(new EntriesUnderCodesOfToday(db), s));
    }

    /// <summary>
    /// Both versions have a copy for each month and the same month columns; the second has dropped another column. The project never moved its months, so
    /// there is no event to look for, and a number typed into the dropped column holds no month column.
    /// </summary>
    /// <remarks>Mutation: ask for the usual codes also when the table of today is no year table.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F188")]
    public async Task A_dropped_column_holds_no_month_column_when_the_months_never_moved()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202603, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();
        _ = await VersionAsync(db, doc, "2", layout: 0, [("DROPPED", null), ("KEPT_M03", 3), ("KEPT_M04", 4)]);
        var today = await VersionAsync(db, doc, "3", layout: 0, [("KEPT_M03", 3), ("KEPT_M04", 4)]);

        var renamed = await new EntriesUnderCodesOfToday(db).OfTablesAsync(
            doc.ProjectId, doc.DocumentId, [today.TableId],
            new Dictionary<int, ColumnOfToday> { [today.Columns[0]] = new("KEPT_M03", 3), [today.Columns[1]] = new("KEPT_M04", 4) }, CancellationToken.None);

        Assert.Equal(EntriesUnderCodesOfToday.None, renamed);
    }

    private static async Task<IReadOnlyList<EntriesUnderCodesOfToday.EntryOfMonth>> OfMonthsAsync(EntriesUnderCodesOfToday entries, Moves s)
    {
        var lineage = await new ColumnPathMapper(s.Db).LineageInDoubtAsync(s.Today.Keys.ToList(), s.Doc.DocumentId, CancellationToken.None);
        return await entries.OfMonthsAsync(s.Doc.ProjectId, s.Doc.DocumentId, [s.TableId], s.Today, lineage.ByColumn, CancellationToken.None);
    }

    /// <summary>Two versions with a copy for each month and the column F, then two with F_M03 and F_M04.</summary>
    private async Task<Moves> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202603, columnCount: 2, rowCount: 1);
        var db = builder.CreateContext();
        var code = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == doc.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();
        var second = await VersionAsync(db, doc, "2", layout: 0, [(code, null)]);
        var third = await VersionAsync(db, doc, "3", layout: 1, [($"{code}_M03", 3), ($"{code}_M04", 4)]);
        var fourth = await VersionAsync(db, doc, "4", layout: 1, [($"{code}_M03", 3), ($"{code}_M04", 4)]);
        _third = third.Columns;
        return new Moves(
            db, doc, doc.ColumnDefIds[1], second.Columns[0], fourth.TableId,
            new Dictionary<int, ColumnOfToday> { [fourth.Columns[0]] = new($"{code}_M03", 3), [fourth.Columns[1]] = new($"{code}_M04", 4) },
            fourth.Columns[0], fourth.Columns[1]);
    }

    private int[] _third = [];

    internal static async Task<(int TableId, int[] Columns)> VersionAsync(EcrDbContext db, TestDocument doc, string number, int layout, (string Code, int? Month)[] columns)
    {
        var tableId = await db.Database.SqlQuery<int>($"""
            SET NOCOUNT ON;
            DECLARE @v int, @s int;
            INSERT cfg.TemplateVersion (TemplateId, Version, Status, Layout, CreatedAt, CreatedByUserId)
            SELECT v.TemplateId, {number}, 0, {layout}, v.CreatedAt, v.CreatedByUserId FROM cfg.TemplateVersion AS v WHERE v.Id = {doc.TemplateVersionId};
            SET @v = CAST(SCOPE_IDENTITY() AS int);
            INSERT cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal) SELECT @v, s.Code, s.NameL10n, s.Ordinal FROM cfg.SheetDef AS s WHERE s.Id = {doc.SheetDefId};
            SET @s = CAST(SCOPE_IDENTITY() AS int);
            INSERT cfg.TableDef (SheetDefId, Code, NameL10n, Ordinal, LayoutKind, RowMode)
            SELECT @s, t.Code, t.NameL10n, t.Ordinal, 0, t.RowMode FROM cfg.TableDef AS t WHERE t.Id = {doc.TableDefId};
            SELECT CAST(SCOPE_IDENTITY() AS int) AS Value;
            """).ToListAsync();
        const string header = """{"en":"c"}""";
        var ids = new List<int>();
        foreach (var (code, month) in columns)
        {
            ids.AddRange(await db.Database.SqlQuery<int>($"""
                SET NOCOUNT ON;
                INSERT cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, IsMonthColumn, MonthNumber)
                VALUES ({tableId[0]}, {code}, {header}, {ids.Count + 1}, 2, {month is not null}, {month});
                SELECT CAST(SCOPE_IDENTITY() AS int) AS Value;
                """).ToListAsync());
        }

        return (tableId[0], [.. ids]);
    }

    private async Task EventAsync(Moves s, string map, bool closed = true, int ago = 0)
    {
        var text = $$"""{"projectId":{{s.Doc.ProjectId}},"fromVersionId":{{await VersionOfAsync(s.Db, s.SecondF)}},"toVersionId":{{await VersionOfAsync(s.Db, _third[0])}},"monthColumns":"""
            + map.Replace("%F", $"{s.SecondF}", StringComparison.Ordinal).Replace("%3", $"{_third[0]}", StringComparison.Ordinal)
                .Replace("%4", $"{_third[1]}", StringComparison.Ordinal)
            + (closed ? "}" : string.Empty);
        var user = await CellSourceBindingTestKit.AnyUserIdAsync(s.Db);
        await s.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.SecurityEvent (ChangedAt, EventType, DetailsJson, ChangedByUserId) VALUES (DATEADD(minute, {-ago}, SYSUTCDATETIME()), N'DocumentVersionMigrated', {text}, {user})
            """);
    }

    private static Task<int> VersionOfAsync(EcrDbContext db, int columnId)
        => (from c in db.ColumnDefs
            join t in db.TableDefs on c.TableDefId equals t.Id
            join sheet in db.SheetDefs on t.SheetDefId equals sheet.Id
            where c.Id == columnId
            select sheet.TemplateVersionId).SingleAsync();
}
