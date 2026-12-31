using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The numbers of documents beside a permit and beside its type are those of the places "Where used" shows.</summary>
public sealed partial class PermitUsagesHttpTests
{
    /// <summary>
    /// The first permit stands in the header, which everybody sees who sees the document; the second only in a cell of this month, the third only in a
    /// cell of the month before.
    /// </summary>
    [Theory]
    [InlineData("sheet", 0, 0)]
    [InlineData("table", 0, 0)]
    [InlineData("column", 0, 0)]
    [InlineData("period", 1, 0)]
    [InlineData("elsewhere", 1, 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_number_of_documents_of_a_permit_is_that_of_the_shown_places(string limits, int thisMonth, int monthBefore)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, limits).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        Assert.Equal(Numbers(s, 1, 1, 1), await NumbersAsync(writer, app, s).ConfigureAwait(true));
        Assert.Equal(Numbers(s, 1, 1, 1), await ShownAsync(writer, app, s).ConfigureAwait(true));
        Assert.Equal(Numbers(s, 1, thisMonth, monthBefore), await ShownAsync(limited, app, s).ConfigureAwait(true));
        Assert.Equal(Numbers(s, 1, thisMonth, monthBefore), await NumbersAsync(limited, app, s).ConfigureAwait(true));
    }

    /// <summary>
    /// The numbers above "Where used": every document and every place of the list, and those of the history, for all months and for one, whether the list
    /// is whole or cut. The first permit stands in the cells of both months, of two rows in the month before, and in the history of a row since then; the second in a cell of
    /// this month and in the history of the header since this month; the third in the header and in a cell of the month before.
    /// </summary>
    [Theory]
    [InlineData("sheet", 0, 0, 0)]
    [InlineData("table", 0, 0, 0)]
    [InlineData("column", 0, 0, 0)]
    [InlineData("period", 1, 1, 0)]
    [InlineData("elsewhere", 1, 1, 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_numbers_above_the_places_are_those_of_the_shown_documents(string limits, int allMonths, int thisMonth, int monthBefore)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        await UseInHistoryAsync(s).ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, limits).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        // All months, this one, the one before, and one the document has no tables in.
        (long Permit, (int, int)[] Writer, (int, int)[] Limited)[] expected =
        [
            (s.Active, [(1, 1), (1, 1), (1, 1), (0, 0)], [(allMonths, allMonths), (thisMonth, thisMonth), (monthBefore, monthBefore), (0, 0)]),
            (s.Expired, [(1, 1), (1, 1), (0, 0), (0, 0)], [(1, 1), (1, 1), (0, 0), (0, 0)]),
            (s.Unused, [(1, 0), (1, 0), (1, 0), (0, 0)], [(1, 0), (1, 0), (1, 0), (0, 0)]),
        ];
        foreach (var (permit, ofWriter, ofLimited) in expected)
        {
            Assert.Equal(ofWriter, await AboveAsync(writer, app, s, permit).ConfigureAwait(true));
            Assert.Equal(ofLimited, await AboveAsync(limited, app, s, permit).ConfigureAwait(true));
        }
    }

    /// <summary>
    /// A cut list holds the first places this reader sees, whatever stands before them: the permit is in the cells of the month before and of this month,
    /// in the history of a row since then, and last in that of the header, which everybody sees who sees the document.
    /// </summary>
    [Theory]
    [InlineData("sheet", 1)]
    [InlineData("table", 1)]
    [InlineData("column", 1)]
    [InlineData("period", 3)]
    [InlineData("elsewhere", 5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task A_cut_list_shows_the_first_places_the_reader_sees(string limits, int expected)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        await UseInHistoryAsync(s).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.DocumentHeaderValues.Where(v => v.DocumentId == s.Document.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
            db.PermitSegments.Add(PermitSegment.ForHeader(
                s.Document.DocumentId, s.HeaderFieldId, new DateOnly(s.Period / 100, s.Period % 100, 15), s.Active, s.WriterId, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var reader = await RestrictedReaderAsync(s, limits).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        // Two cells of the month before, one of this month; the later permits of the row and of the header.
        Assert.Equal(5, await PagesAsync(writer, app, s.Active).ConfigureAwait(true));
        Assert.Equal(expected, await PagesAsync(limited, app, s.Active).ConfigureAwait(true));
    }

    /// <summary>The same after a move: the months before it have the columns of version 1, the later permit of the row that of version 2.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("column", false)]
    [InlineData("table", false)]
    [InlineData("nothing", true)]
    [InlineData("column", true)]
    [InlineData("table", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task A_cut_list_after_a_move_shows_what_the_reader_sees(string renamed, bool closedNow)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, "column").ConfigureAwait(true);
        var columnNow = await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        if (closedNow)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE sec.ResourceGrant SET ResourceId = {columnNow} WHERE ResourceId = {s.PermitColumnId} AND ResourceKind = {(byte)ResourceKind.Column} AND IsDeny = 1").ConfigureAwait(true));
        }

        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        // One permit in the header and two cells, the other in a cell of the month before and in the history of a row.
        Assert.Equal((3, 2), (await PagesAsync(writer, app, s.Active).ConfigureAwait(true), await PagesAsync(writer, app, s.Unused).ConfigureAwait(true)));
        Assert.Equal(
            closedNow ? (3, 2) : (1, 0),
            (await PagesAsync(limited, app, s.Active).ConfigureAwait(true), await PagesAsync(limited, app, s.Unused).ConfigureAwait(true)));
    }

    /// <summary>The same for a type, in the list of the types and beside one type: its permits stand only in the cells of the month before.</summary>
    [Theory]
    [InlineData("sheet", 0)]
    [InlineData("table", 0)]
    [InlineData("column", 0)]
    [InlineData("period", 0)]
    [InlineData("elsewhere", 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_number_of_documents_of_a_type_is_that_of_the_shown_places(string limits, int expected)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, limits).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        // The header is seen by everybody who sees the document.
        Assert.Equal((1, 1), await NumbersOfTypeAsync(limited, app, s).ConfigureAwait(true));

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.DocumentHeaderValues.Where(v => v.DocumentId == s.Document.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
            await db.CellValues.Where(c => c.PeriodKeyValue == s.Period && c.ColumnDefId == s.PermitColumnId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        Assert.Equal((1, 1), await NumbersOfTypeAsync(writer, app, s).ConfigureAwait(true));
        Assert.Equal((expected, expected), await NumbersOfTypeAsync(limited, app, s).ConfigureAwait(true));
    }

    /// <summary>A later permit of a row counts by the column of the version its months are on, as it is shown.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("column", false)]
    [InlineData("table", false)]
    [InlineData("nothing", true)]
    [InlineData("column", true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_number_follows_the_history_of_a_row_by_the_column_of_each_month(string renamed, bool closedNow)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var reader = await RestrictedReaderAsync(s, "column").ConfigureAwait(true);
        var columnNow = await MoveFromNextMonthAsync(s, renamed).ConfigureAwait(true);
        if (closedNow)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE sec.ResourceGrant SET ResourceId = {columnNow} WHERE ResourceId = {s.PermitColumnId} AND ResourceKind = {(byte)ResourceKind.Column} AND IsDeny = 1").ConfigureAwait(true));
        }

        using var app = new EcrApiFactory(sql);
        using var writer = await SignedInAsync(app, s.Writer).ConfigureAwait(true);
        using var limited = await SignedInAsync(app, reader).ConfigureAwait(true);

        Assert.Equal(1, (await NumbersAsync(writer, app, s).ConfigureAwait(true))[s.Unused]);
        Assert.Equal(closedNow ? 1 : 0, (await ShownAsync(limited, app, s).ConfigureAwait(true))[s.Unused]);
        Assert.Equal(closedNow ? 1 : 0, (await NumbersAsync(limited, app, s).ConfigureAwait(true))[s.Unused]);

        // The first permit also stands in the header.
        Assert.Equal((1, 1), ((await ShownAsync(limited, app, s).ConfigureAwait(true))[s.Active], (await NumbersAsync(limited, app, s).ConfigureAwait(true))[s.Active]));
    }

    /// <summary>One permit on the page or forty: the same number of commands, for a reader with limits and for one without.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task The_list_asks_as_often_for_one_permit_as_for_many(bool withLimits)
    {
        const int more = 38;
        var s = await ArrangeAsync(rows: 3 + more).ConfigureAwait(true);
        var others = await UseMoreAsync(s, more).ConfigureAwait(true);
        var reader = withLimits ? await RestrictedReaderAsync(s, "period").ConfigureAwait(true) : s.Writer;
        using var app = PagedOpenLoadKit.NewHost(sql);
        using var client = await SignedInAsync(app, reader).ConfigureAwait(true);

        // From the second permit on: the first one stands in the header, and no limits are asked for that.
        var list = $"/api/v1/permits?type={s.TypeCode}&cursor={s.Active}&limit=";
        var one = await CountedAsync(app, client, list + "1").ConfigureAwait(true);
        var many = await CountedAsync(app, client, list + "100").ConfigureAwait(true);

        Assert.Equal(new Dictionary<long, int> { [s.Expired] = 1 }, one.Numbers);
        Assert.Equal(2 + more, many.Numbers.Count);
        Assert.All(others, permit => Assert.Equal(1, many.Numbers[permit]));
        Assert.True(one.Commands > 0);
        Assert.Equal(one.Commands, many.Commands);
    }

    /// <summary>Three places or forty-two, each in a document of its own: the same number of commands for the list, whole or cut by one place.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F300")]
    public async Task Where_used_asks_as_often_for_a_few_documents_as_for_many(bool withLimits, int leftOut)
    {
        const int few = 3, many = 42;
        var s = await ArrangeAsync().ConfigureAwait(true);
        await UseInMonthBeforeAsync(s).ConfigureAwait(true);
        await UseInMoreDocumentsAsync(s, few - 1).ConfigureAwait(true);
        var reader = withLimits ? await RestrictedReaderAsync(s, "elsewhere").ConfigureAwait(true) : s.Writer;
        using var app = PagedOpenLoadKit.NewHost(sql);
        using var client = await SignedInAsync(app, reader).ConfigureAwait(true);

        var first = await CommandsAsync(app, client, $"/api/v1/permits/{s.Unused}/usages?limit={few - leftOut}").ConfigureAwait(true);
        await UseInMoreDocumentsAsync(s, many - few).ConfigureAwait(true);
        var second = await CommandsAsync(app, client, $"/api/v1/permits/{s.Unused}/usages?limit={many - leftOut}").ConfigureAwait(true);

        Assert.Equal((few, few - leftOut), Lines(first.Answer));
        Assert.Equal((many, many - leftOut), Lines(second.Answer));
        Assert.True(first.Commands > 0);
        Assert.Equal(first.Commands, second.Commands);

        static (int Documents, int Shown) Lines(JsonElement usages)
            => (usages.GetProperty("documentCount").GetInt32(), usages.GetProperty("items").GetArrayLength());
    }

    private static Dictionary<long, int> Numbers(Scenario s, int active, int expired, int unused)
        => new() { [s.Active] = active, [s.Expired] = expired, [s.Unused] = unused };

    private static Dictionary<long, int> NumbersIn(JsonElement list)
        => list.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetInt64(), i => i.GetProperty("usedInDocumentCount").GetInt32());

    /// <summary>The numbers of the list of permits.</summary>
    private static async Task<Dictionary<long, int>> NumbersAsync(HttpClient client, EcrApiFactory app, Scenario s)
        => NumbersIn(await GetAsync(client, app, $"/api/v1/permits?type={s.TypeCode}").ConfigureAwait(false));

    /// <summary>In how many documents "Where used" names a place of each permit.</summary>
    private static async Task<Dictionary<long, int>> ShownAsync(HttpClient client, EcrApiFactory app, Scenario s)
    {
        var shown = new Dictionary<long, int>();
        foreach (var permit in new[] { s.Active, s.Expired, s.Unused })
        {
            var usages = await GetAsync(client, app, $"/api/v1/permits/{permit}/usages").ConfigureAwait(false);
            shown[permit] = usages.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("documentId").GetInt64()).Distinct().Count();
        }

        return shown;
    }

    /// <summary>
    /// The numbers above "Where used" for each month; they are those of the list, also when only one place of it is asked for. A list is cut only when it
    /// has more places for this reader than it shows.
    /// </summary>
    private static async Task<(int Documents, int WithHistory)[]> AboveAsync(HttpClient client, EcrApiFactory app, Scenario s, long permit)
    {
        var numbers = new List<(int, int)>();
        foreach (var month in new[] { "", $"&periodKey={s.Period}", $"&periodKey={s.PreviousPeriod}", "&periodKey=202001" })
        {
            var whole = await GetAsync(client, app, $"/api/v1/permits/{permit}/usages?limit=200{month}").ConfigureAwait(false);
            var cut = await GetAsync(client, app, $"/api/v1/permits/{permit}/usages?limit=1{month}").ConfigureAwait(false);
            var items = whole.GetProperty("items").EnumerateArray().ToList();
            Assert.False(whole.GetProperty("truncated").GetBoolean());
            var history = items.FindAll(i => i.GetProperty("kind").GetString() == "history");
            var shown = (
                Documents: items.Select(i => i.GetProperty("documentId").GetInt64()).Distinct().Count(),
                WithHistory: history.Select(i => i.GetProperty("documentId").GetInt64()).Distinct().Count(),
                Links: items.Count - history.Count,
                HistoryLinks: history.Count);
            Assert.Equal((month, shown), (month, Above(whole)));
            Assert.Equal((month, shown), (month, Above(cut)));
            Assert.Equal(items.Count > cut.GetProperty("items").GetArrayLength(), cut.GetProperty("truncated").GetBoolean());
            numbers.Add((shown.Documents, shown.WithHistory));
        }

        return [.. numbers];
    }

    /// <summary>
    /// How many places the whole list has. Every shorter list is its beginning, has its numbers, and is cut when a place is left out.
    /// </summary>
    private static async Task<int> PagesAsync(HttpClient client, EcrApiFactory app, long permit)
    {
        var whole = await GetAsync(client, app, $"/api/v1/permits/{permit}/usages?limit=200").ConfigureAwait(false);
        Assert.False(whole.GetProperty("truncated").GetBoolean());
        var all = whole.GetProperty("items").EnumerateArray().Select(i => i.GetRawText()).ToList();
        for (var limit = 1; limit <= all.Count + 1; limit++)
        {
            var page = await GetAsync(client, app, $"/api/v1/permits/{permit}/usages?limit={limit}").ConfigureAwait(false);
            Assert.Equal(all.Take(limit), page.GetProperty("items").EnumerateArray().Select(i => i.GetRawText()));
            Assert.Equal((limit, Above(whole)), (limit, Above(page)));
            Assert.Equal((limit, limit < all.Count), (limit, page.GetProperty("truncated").GetBoolean()));
        }

        return all.Count;
    }

    private static (int Documents, int WithHistory, int Links, int HistoryLinks) Above(JsonElement usages)
        => (usages.GetProperty("documentCount").GetInt32(), usages.GetProperty("historyDocumentCount").GetInt32(),
            usages.GetProperty("linkCount").GetInt32(), usages.GetProperty("historyLinkCount").GetInt32());

    /// <summary>The first permit in one more cell of the month before and in the history of a row since then, the second in that of the header since this month, the third in the header.</summary>
    private async Task UseInHistoryAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var since = new DateOnly(s.PreviousPeriod / 100, s.PreviousPeriod % 100, 5);
        var thisMonth = new DateOnly(s.Period / 100, s.Period % 100, 1);
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == s.PreviousPeriod
                        && db.TableInstances.Any(i => i.PeriodKeyValue == r.PeriodKeyValue && i.Id == r.TableInstanceId && i.DocumentId == s.Document.DocumentId))
            .OrderBy(r => r.Ordinal).Skip(2).Select(r => r.Id).FirstAsync().ConfigureAwait(false);
        db.CellValues.Add(PermitCell(s, s.PreviousPeriod, row, s.Active));
        db.PermitSegments.AddRange(
            PermitSegment.ForRow(
                s.Document.DocumentId, s.Document.TableDefId, null, s.FirstRowKey, s.PermitColumnId, since, s.Active, s.WriterId, DateTime.UtcNow),
            PermitSegment.ForHeader(s.Document.DocumentId, s.HeaderFieldId, thisMonth, s.Expired, s.WriterId, DateTime.UtcNow));
        await db.SaveChangesAsync().ConfigureAwait(false);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.DocumentHeaderValue SET ValueRegistryEntryId = {s.Unused} WHERE DocumentId = {s.Document.DocumentId}").ConfigureAwait(false));
    }

    private static async Task<(int InList, int OfOne)> NumbersOfTypeAsync(HttpClient client, EcrApiFactory app, Scenario s)
    {
        var list = await GetAsync(client, app, $"/api/v1/permit-types?q={s.TypeCode}").ConfigureAwait(false);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("code").GetString() == s.TypeCode);
        var usage = await GetAsync(client, app, $"/api/v1/permit-types/{s.TypeCode}/usage").ConfigureAwait(false);
        return (item.GetProperty("usedInDocumentCount").GetInt32(), usage.GetProperty("usedInDocumentCount").GetInt32());
    }

    /// <summary>The third permit in a cell of the month before.</summary>
    private async Task UseInMonthBeforeAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == s.PreviousPeriod
                        && db.TableInstances.Any(i => i.PeriodKeyValue == r.PeriodKeyValue && i.Id == r.TableInstanceId && i.DocumentId == s.Document.DocumentId))
            .OrderBy(r => r.Ordinal).Skip(1).Select(r => r.Id).FirstAsync().ConfigureAwait(false);
        db.CellValues.Add(PermitCell(s, s.PreviousPeriod, row, s.Unused));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>More permits of the type, each in a row of its own of this month.</summary>
    private async Task<List<long>> UseMoreAsync(Scenario s, int count)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registry = await db.RegistryEntries.AsNoTracking().Where(e => e.Id == s.Active).Select(e => e.RegistryDefId).SingleAsync().ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var permits = Enumerable.Range(1, count).Select(i =>
        {
            var permit = new RegistryEntry(registry, EcrCode.Create($"M{i}_{tag}"), Text($"M{i}"), 1, DateTime.UtcNow);
            permit.SetValidity(new DateOnly(2020, 1, 1), new DateOnly(2099, 1, 1));
            return permit;
        }).ToList();
        db.RegistryEntries.AddRange(permits);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.AddRange(permits.Select((p, i) => PermitCell(s, s.Period, s.Document.RowIds[3 + i], p.Id)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return [.. permits.Select(p => p.Id)];
    }

    private static CellValue PermitCell(Scenario s, int period, long row, long permit)
        => new(
            new CellAddress(new PeriodKey(period), row, s.PermitColumnId), s.Document.TableDefId,
            new CellValueData { ValueRegistryEntryId = permit });

    private static async Task<(Dictionary<long, int> Numbers, int Commands)> CountedAsync(EcrApiFactory app, HttpClient client, string url)
    {
        var (list, commands) = await CommandsAsync(app, client, url).ConfigureAwait(false);
        return (NumbersIn(list), commands);
    }

    /// <summary>The second answer to the same question, and how many commands it took.</summary>
    private static async Task<(JsonElement Answer, int Commands)> CommandsAsync(EcrApiFactory app, HttpClient client, string url)
    {
        await GetAsync(client, app, url).ConfigureAwait(false);
        var commands = 0;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ =>
        {
            if (PagedOpenLoadKit.Measuring.Value is not { Value: true })
            {
                return false;
            }

            Interlocked.Increment(ref commands);
            return true;
        });
        PagedOpenLoadKit.Measuring.Value = new StrongBox<bool>(true);
        try
        {
            var answer = await GetAsync(client, app, url).ConfigureAwait(false);
            counter.AssertObserved();
            return (answer, commands);
        }
        finally
        {
            PagedOpenLoadKit.Measuring.Value = null;
        }
    }
}
