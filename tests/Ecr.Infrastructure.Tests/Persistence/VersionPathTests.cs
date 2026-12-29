using Ecr.Application.Documents.VersionMigration;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F187: what the kept moves say about an entry of the journal, against histories in which every number is followed from column to column: returns,
/// renames that go round, moves from a month on, moves of a server that keeps no record.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Finding", "F187")]
public sealed class VersionPathTests
{
    private const int Template = 7;
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <remarks>
    /// Mutations: let a stay last until the next one on its version; take a column by its code although the move gave that code to another one; join records
    /// without <c>Since</c>; ignore the number of renames.
    /// </remarks>
    [Fact]
    public void No_entry_is_told_to_belong_to_a_column_its_number_does_not_stand_in()
    {
        var random = new Random(187);
        var told = 0;
        var returned = 0;
        for (var i = 0; i < 40_000; i++)
        {
            var h = new History(random);
            foreach (var month in new[] { 1, 2 })
            {
                var final = h.VersionOf[month];
                var path = VersionPath.Of(h.Moves, Template, h.Renames.Count);
                var stretches = path?.Of(h.Columns, final, h.Versions) ?? [];
                foreach (var entry in h.Entries.Where(e => e.Month == month))
                {
                    var covering = stretches.Where(s => s.ColumnId == entry.Column && s.From <= entry.At && entry.At < s.To && s.FirstKey <= month && month <= s.LastKey)
                        .ToList();
                    if (covering.Count == 0)
                    {
                        // Everything was kept: then no entry is left out.
                        Assert.False(h.IsKept && h.Moves.Count > 0, h.ToString());
                        continue;
                    }

                    var stretch = Assert.Single(covering);
                    var stands = entry.Stands;
                    Assert.True(stands is null || stretch.Places.Any(p => p.ColumnId == stands), $"entry {entry} is told to stand in {string.Join('|', stretch.Places)}\n{h}");
                    told += stretch.Places is [{ Doubt: false }] ? 1 : 0;
                    returned += stands is not null && h.VersionOfColumn(entry.Column) == final && stands != entry.Column ? 1 : 0;
                }
            }
        }

        Assert.True(told > 100_000 && returned > 1_000, $"{told} / {returned}");
    }

    /// <summary>
    /// A load reads only the moves that ended after its oldest entry. For the entries from then on the path says the same as with all of them.
    /// </summary>
    /// <remarks>
    /// The pairs of the moves that are left out are taken away, as for a load. Mutations: leave out one move more; begin the first stay at the smallest time;
    /// forget the months that stayed behind.
    /// </remarks>
    [Fact]
    public void Moves_before_the_oldest_entry_are_not_needed()
    {
        var random = new Random(23);
        var (passed, told) = (0, 0);
        for (var i = 0; i < 20_000; i++)
        {
            var h = new History(random);
            if (h.Entries.Count == 0)
            {
                continue; // Nothing was typed: there is no oldest entry to ask from.
            }

            var oldest = h.Entries[random.Next(h.Entries.Count)].At;
            if (VersionPath.Of(h.Moves, Template, h.Renames.Count) is not { } whole)
            {
                continue;
            }

            var needed = VersionPath.Of(h.Moves, Template, h.Renames.Count, oldest)!.Needed.Select(m => m.Id).ToHashSet();
            var left = h.Moves.ConvertAll(m => needed.Contains(m.Id)
                ? m
                : m with { Record = m.Record with { Columns = [], Months = [], Tables = [] }, HasPairs = false });
            var path = VersionPath.Of(left, Template, h.Renames.Count, oldest)!;
            passed += path.KnownSince > DateTime.MinValue ? 1 : 0;
            Assert.True(path.KnownSince < oldest, h.ToString());
            Assert.Equal((whole.ChangesColumns, whole.MayReturn, whole.FromTheBeginning), (path.ChangesColumns, path.MayReturn, path.FromTheBeginning));
            foreach (var month in new[] { 1, 2 })
            {
                var all = whole.Of(h.Columns, h.VersionOf[month], h.Versions);
                var some = path.Of(h.Columns, h.VersionOf[month], h.Versions);
                foreach (var entry in h.Entries.Where(e => e.Month == month && e.At >= oldest))
                {
                    Assert.True(PlacesOf(all, entry).SequenceEqual(PlacesOf(some, entry)), $"{entry}, oldest {oldest:MM-dd HH}\n{h}");
                    told++;
                }
            }
        }

        Assert.True(passed > 1_000 && told > 10_000, $"{passed} / {told}");

        static IEnumerable<PlaceOfToday> PlacesOf(IReadOnlyList<Stretch> stretches, Typed entry)
            => stretches.Where(s => s.ColumnId == entry.Column && s.From <= entry.At && entry.At < s.To && s.FirstKey <= entry.Month && entry.Month <= s.LastKey)
                .SelectMany(s => s.Places);
    }

    /// <summary>Months put into columns: the entry of March goes to the column of March, one of a month without a column nowhere.</summary>
    /// <remarks>Mutation: look for a rename or the same code before the months.</remarks>
    [Fact]
    public void An_entry_of_a_month_goes_to_the_column_of_that_month()
    {
        ColumnOfPath[] columns =
        [
            new(11, 10, 1, "S/T", "F"), new(12, 10, 1, "S/T", "G"),
            new(21, 20, 2, "S/T", "F"), new(23, 20, 2, "S/T", "F_M03"), new(24, 20, 2, "S/T", "F_M04"), new(22, 20, 2, "S/T", "G"),
            new(33, 30, 3, "S/T", "F_MAR"), new(34, 30, 3, "S/T", "F_M04"), new(32, 30, 3, "S/T", "G"),
        ];
        KeptMove[] moves =
        [
            new(1, Start.AddDays(1), new VersionPathRecord(Template, 1, 2, 0, DateTime.MinValue, 0, false, [], [[11, 3, 23], [11, 4, 24]], [[10, 20]])),
            new(2, Start.AddDays(2), new VersionPathRecord(Template, 2, 3, 0, Start.AddDays(1), 1, false, [[23, 33]], [], [[20, 30]])),
        ];

        var stretches = VersionPath.Of(moves, Template, 1)!.Of(columns, 3, new HashSet<int>());

        var ofF = Assert.Single(stretches, s => s.ColumnId == 11);
        Assert.Equal(12, ofF.Places.Count);
        Assert.Equal(33, ofF.Places.Single(p => p.Month == 3).ColumnId);
        Assert.Equal(34, ofF.Places.Single(p => p.Month == 4).ColumnId);
        Assert.All(ofF.Places.Where(p => p.Month is not (3 or 4)), p => Assert.Null(p.ColumnId));
        Assert.Equal(new PlaceOfToday(null, 32, false), Assert.Single(Assert.Single(stretches, s => s.ColumnId == 12).Places));
        Assert.Null(Assert.Single(Assert.Single(stretches, s => s.ColumnId == 21).Places).ColumnId);
    }

    /// <summary>
    /// The archive has taken the first records with their months. What the others say stays true, and an entry from before them is not told about.
    /// </summary>
    /// <remarks>Mutation: call the first record that is left the beginning.</remarks>
    [Fact]
    public void An_entry_never_needs_a_record_that_is_gone()
    {
        var random = new Random(4);
        var left = 0;
        for (var i = 0; i < 5_000; i++)
        {
            var h = new History(random);
            var kept = h.Moves.Skip(1 + random.Next(2)).ToList();
            foreach (var month in new[] { 1, 2 })
            {
                var stretches = VersionPath.Of(kept, Template, h.Renames.Count)?.Of(h.Columns, h.VersionOf[month], h.Versions) ?? [];
                foreach (var entry in h.Entries.Where(e => e.Month == month && e.Stands is not null))
                {
                    var covering = stretches.Where(s => s.ColumnId == entry.Column && s.From <= entry.At && entry.At < s.To && s.FirstKey <= month && month <= s.LastKey);
                    foreach (var stretch in covering)
                    {
                        left++;
                        Assert.Contains(stretch.Places, p => p.ColumnId == entry.Stands);
                    }
                }
            }
        }

        Assert.True(left > 5_000, $"{left}");
    }

    /// <summary>More pairs than a record keeps: the record says so, and joins nothing. The one after it begins a new path.</summary>
    /// <remarks>Mutation: leave out the look at <c>IsCut</c>.</remarks>
    [Fact]
    public void A_record_without_its_pairs_is_a_gap()
    {
        KeptMove cut = new(1, Start.AddDays(1), new VersionPathRecord(Template, 1, 2, 0, DateTime.MinValue, 1, true, [], [], []));
        KeptMove next = new(2, Start.AddDays(2), new VersionPathRecord(Template, 2, 3, 0, Start.AddDays(1), 1, false, [], [], [[20, 30]]));

        Assert.Null(VersionPath.Of([cut], Template, 1));
        Assert.Equal(Start.AddDays(1), VersionPath.SinceOf([cut], Template, 2, 1, false));
        var path = VersionPath.Of([cut, next], Template, 1);
        Assert.Equal((2, 3, false), (path!.First, path.Last, path.FromTheBeginning));
    }

    /// <summary>The text of a record is read back as it was; another text is no record.</summary>
    [Fact]
    public void A_record_is_read_back()
    {
        var record = new VersionPathRecord(Template, 1, 2, 202604, Start, 3, false, [[1, 2]], [[1, 3, 4]], [[5, 6]]);
        var json = System.Text.Json.JsonSerializer.Serialize(record, System.Text.Json.JsonSerializerOptions.Web);

        Assert.Equivalent(record, VersionPathRecord.Read(json), strict: true);

        // The beginning alone, at its longest: everything but the pairs, and whether there were any that matter.
        var longest = new VersionPathRecord(
            int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc), int.MaxValue, false, [], [], [[5, 6]]);
        var text = System.Text.Json.JsonSerializer.Serialize(longest, System.Text.Json.JsonSerializerOptions.Web);
        Assert.InRange(text.IndexOf("\"columns\":", StringComparison.Ordinal), 1, VersionPathRecord.HeadLength - 50);
        var head = VersionPathRecord.ReadHead(text[..Math.Min(text.Length, VersionPathRecord.HeadLength)]);
        Assert.Equivalent(longest with { Tables = [] }, head!.Value.Record, strict: true);
        Assert.False(head.Value.ChangesColumns);
        Assert.True(VersionPathRecord.ReadHead(json)!.Value.ChangesColumns);
        Assert.Null(VersionPathRecord.ReadHead("""{"templateId":7}"""));
        Assert.Null(VersionPathRecord.ReadHead(null));
        Assert.Null(VersionPathRecord.Read(null));
        Assert.Null(VersionPathRecord.Read("{"));
        Assert.Null(VersionPathRecord.Read("""{"templateId":7}"""));
        Assert.Null(VersionPathRecord.Read(json.Replace("[1,3,4]", "[1,3]", StringComparison.Ordinal)));
    }

    /// <summary>Somebody types a number, and it is followed.</summary>
    private sealed class Typed(int column, DateTime at, int month)
    {
        public int Column { get; } = column;

        public DateTime At { get; } = at;

        public int Month { get; } = month;

        public int? Stands { get; set; } = column;

        public override string ToString() => $"{Column} month {Month} at {At:MM-dd HH} stands in {Stands}";
    }

    private sealed class History
    {
        private readonly List<string> _story = [];

        public History(Random random)
        {
            string[] codes = ["A", "B", "C"];
            var count = random.Next(2, 5);
            Versions = [.. Enumerable.Range(1, count)];
            foreach (var version in Versions)
            {
                var own = codes.Where(_ => random.Next(4) > 0).DefaultIfEmpty("A").ToList();
                Columns.AddRange(own.Select(c => new ColumnOfPath((version * 10) + 1 + Array.IndexOf(codes, c), version, version, "S/T", c)));
            }

            var current = random.Next(1, count + 1);
            VersionOf = new Dictionary<int, int> { [1] = current, [2] = current };
            var split = false;
            var now = Start;
            Type();
            for (var i = random.Next(1, 7); i > 0; i--)
            {
                now = now.AddDays(1);
                var next = random.Next(1, count + 1);
                if (next == current)
                {
                    continue;
                }

                var from = split || random.Next(6) == 0 ? 2 : 0;
                split = from > 0;
                var renames = RenamesOf(current, next);
                var keeps = random.Next(5) > 0;
                var added = renames.Where(r => !Renames.Contains(r)).ToList();
                if (!keeps && renames.Count > 0 && added.Count == 0)
                {
                    keeps = true;   // The one gap nothing shows: a known rename made once more by a server that keeps no record.
                }

                var since = VersionPath.SinceOf(Moves, Template, current, Renames.Count, false);
                Renames.UnionWith(added);
                if (keeps)
                {
                    Moves.Add(new KeptMove(Moves.Count + 1, now, new VersionPathRecord(
                        Template, current, next, from, since, Renames.Count, false, [.. renames.Select(r => new[] { r.From, r.To })], [], [[current, next]])));
                }
                else
                {
                    IsKept = false;
                }

                foreach (var entry in Entries.Where(e => e.Month >= from && e.Stands is not null))
                {
                    entry.Stands = TargetOf(entry.Stands!.Value, next, renames);
                }

                VersionOf[2] = next;
                VersionOf[1] = from == 0 ? next : VersionOf[1];
                _story.Add($"{current}->{next}{(from > 0 ? " from 2" : string.Empty)}{(keeps ? string.Empty : " unkept")} {string.Join(',', renames.Select(r => $"{r.From}>{r.To}"))}");
                current = next;
                Type();
            }

            return;

            List<(int From, int To)> RenamesOf(int old, int target)
            {
                var free = Columns.Where(c => c.VersionId == target).ToList();
                var result = new List<(int, int)>();
                foreach (var column in Columns.Where(c => c.VersionId == old && random.Next(3) == 0))
                {
                    if (free.Count > 0 && free[random.Next(free.Count)] is var other && other.Code != column.Code)
                    {
                        free.Remove(other);
                        result.Add((column.Id, other.Id));
                    }
                }

                return result;
            }

            void Type()
            {
                foreach (var month in new[] { 1, 2 })
                {
                    Entries.AddRange(Columns.Where(c => c.VersionId == VersionOf[month] && random.Next(2) == 0).Select(c => new Typed(c.Id, now.AddHours(random.Next(1, 23)), month)));
                }
            }
        }

        public List<ColumnOfPath> Columns { get; } = [];

        public HashSet<int> Versions { get; }

        public List<KeptMove> Moves { get; } = [];

        public HashSet<(int From, int To)> Renames { get; } = [];

        public List<Typed> Entries { get; } = [];

        public Dictionary<int, int> VersionOf { get; }

        public bool IsKept { get; private set; } = true;

        public int VersionOfColumn(int id) => Columns.Single(c => c.Id == id).VersionId;

        public override string ToString() => $"{string.Join("; ", _story)}\ncolumns {string.Join(' ', Columns.Select(c => $"{c.Id}={c.Code}"))}";

        private int? TargetOf(int column, int version, List<(int From, int To)> renames)
        {
            var renamed = renames.Find(r => r.From == column).To;
            if (renamed != 0)
            {
                return renamed;
            }

            var code = Columns.Single(c => c.Id == column).Code;
            return Columns.Find(c => c.VersionId == version && c.Code == code) is { } same && renames.TrueForAll(r => r.To != same.Id) ? same.Id : null;
        }
    }
}
