using Ecr.Application.Documents.VersionMigration;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A kept move and its place in the journal.</summary>
/// <param name="Id">Number of the record: the order of the moves (clocks of two servers differ).</param>
/// <param name="At">Its time, UTC.</param>
/// <param name="Record">What was kept.</param>
internal sealed record KeptMove(long Id, DateTime At, VersionPathRecord Record)
{
    /// <summary>The pairs are there; without them only the beginning of the record has been read.</summary>
    public bool HasPairs { get; init; } = true;

    /// <summary>The move did more than carry columns over by their codes.</summary>
    public bool ChangesColumns { get; init; } = Record.ChangesColumns;
}

/// <summary>A column of any version of the template.</summary>
/// <param name="Id">Column.</param>
/// <param name="TableId">Its table.</param>
/// <param name="VersionId">Its version.</param>
/// <param name="TablePath">Sheet and table by code.</param>
/// <param name="Code">Code.</param>
internal sealed record ColumnOfPath(int Id, int TableId, int VersionId, string TablePath, string Code);

/// <summary>Where the numbers of a column stand today; <c>null</c> - nowhere, the column was dropped on the way.</summary>
/// <param name="Month">Only those of this month; <c>null</c> - of every month.</param>
/// <param name="ColumnId">Column of today.</param>
/// <param name="Doubt">It is one of two, nobody knows which.</param>
internal sealed record PlaceOfToday(int? Month, int? ColumnId, bool Doubt);

/// <summary>Entries of one column, written in one stretch of time for some months of the project, belong to these columns of today.</summary>
/// <param name="ColumnId">The column the entries name.</param>
/// <param name="From">From this moment (UTC).</param>
/// <param name="To">Before this one.</param>
/// <param name="FirstKey">First month.</param>
/// <param name="LastKey">Last month.</param>
/// <param name="Places">Columns of today.</param>
internal sealed record Stretch(int ColumnId, DateTime From, DateTime To, int FirstKey, int LastKey, IReadOnlyList<PlaceOfToday> Places);

/// <summary>
/// F187: the unbroken end of the kept moves of a project in one template. It says for an entry of the journal on which stay of the project on that
/// version it was written, and which column its number stands in after the moves that followed. No database here.
/// </summary>
/// <remarks>
/// ⛔ Two records join only when the later one names the moment of the earlier one: a server of the version before keeps no record, and what lies before
/// such a gap is left to the rule of the kept renames. A later rename without a record is seen by the number of renames.
/// </remarks>
internal sealed class VersionPath
{
    /// <summary>
    /// How much later than a move an entry from before it may be dated, and the other way round: the clocks of two servers. Beyond it an entry between two
    /// stays is one of a move nobody kept.
    /// </summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(1);

    private readonly List<KeptMove> _moves;

    /// <summary>How many of the first moves ended before the oldest entry: no entry was written on the versions they left.</summary>
    private readonly int _passed;

    private VersionPath(List<KeptMove> moves, DateTime? oldest)
    {
        _moves = moves;
        _passed = oldest is { } entry ? moves.TakeWhile(m => m.At < entry - ClockSlack).Count() : 0;
    }

    /// <summary>The moves whose pairs matter.</summary>
    public IEnumerable<KeptMove> Needed => _moves.Skip(_passed);

    /// <summary>What it says holds for entries from this moment on; the smallest time - for all.</summary>
    public DateTime KnownSince => _passed == 0 ? DateTime.MinValue : _moves[_passed - 1].At + ClockSlack;

    /// <summary>The version it begins with.</summary>
    public int First => _moves[0].Record.FromVersionId;

    /// <summary>The version it ends with.</summary>
    public int Last => _moves[^1].Record.ToVersionId;

    /// <summary>The project had made no rename before it: until then a column was known by its code.</summary>
    public bool FromTheBeginning => _moves[0].Record.Since == DateTime.MinValue;

    /// <summary>Anything but the code decides: there was a rename, or months went into columns.</summary>
    public bool ChangesColumns => _moves.Exists(m => m.ChangesColumns);

    /// <summary>An entry may name a column of today's version and belong to another one: the project has been on it before.</summary>
    public bool MayReturn => ChangesColumns && (_moves.Exists(m => _moves.Exists(n => n.Id <= m.Id && n.Record.FromVersionId == m.Record.ToVersionId))
                                                || (FromTheBeginning && First != Last));

    /// <summary>The path; <c>null</c> - none that holds until today.</summary>
    /// <param name="moves">The kept moves of the project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="renameCount">How many renames of the project there are in it now.</param>
    /// <param name="oldest">The time of the oldest entry that is asked about; <c>null</c> - any.</param>
    public static VersionPath? Of(IEnumerable<KeptMove> moves, int templateId, int renameCount, DateTime? oldest = null)
    {
        var all = moves.Where(m => m.Record.TemplateId == templateId).OrderBy(m => m.Id).ToList();
        if (all.Count == 0 || all[^1].Record.IsCut || all[^1].Record.RenameCount != renameCount)
        {
            return null;
        }

        var first = all.Count - 1;
        while (first > 0 && !all[first - 1].Record.IsCut && all[first].Record.Since == all[first - 1].At
               && all[first - 1].Record.ToVersionId == all[first].Record.FromVersionId
               && all[first - 1].Record.FromPeriodKey <= all[first].Record.FromPeriodKey)
        {
            first--;
        }

        var path = new List<KeptMove>();
        foreach (var move in all.Skip(first))
        {
            path.Add(path.Count > 0 && move.At < path[^1].At ? move with { At = path[^1].At } : move);
        }

        return new VersionPath(path, oldest);
    }

    /// <summary>Since when nothing is unknown about the version a project is on, right before it moves on (<see cref="VersionPathRecord.Since"/>).</summary>
    /// <param name="moves">The kept moves of the project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="versionId">The version the project is on.</param>
    /// <param name="renameCount">How many renames of the project there are in the template.</param>
    /// <param name="hasOldRenames">There are renames nobody knows the project of.</param>
    public static DateTime? SinceOf(IEnumerable<KeptMove> moves, int templateId, int versionId, int renameCount, bool hasOldRenames)
        => moves.Where(m => m.Record.TemplateId == templateId).MaxBy(m => m.Id) is { } last
           && last.Record.ToVersionId == versionId && last.Record.RenameCount == renameCount
            ? last.At
            : renameCount == 0 && !hasOldRenames ? DateTime.MinValue : null;

    /// <summary>The tables these ones were, on all versions of the path; they themselves too.</summary>
    /// <param name="tableIds">Tables of one version.</param>
    public HashSet<int> TablesOf(IEnumerable<int> tableIds)
    {
        var known = tableIds.ToHashSet();
        var pairs = Needed.SelectMany(m => m.Record.Tables).ToList();
        for (var before = 0; before != known.Count;)
        {
            before = known.Count;
            foreach (var pair in pairs)
            {
                if (known.Contains(pair[1]))
                {
                    known.Add(pair[0]);
                }
                else if (known.Contains(pair[0]))
                {
                    known.Add(pair[1]);
                }
            }
        }

        return known;
    }

    /// <summary>Whose entries count where, for the months whose tables are of this version; empty - for none.</summary>
    /// <param name="columns">Every column of the tables, on all versions.</param>
    /// <param name="versionId">The version of the tables asked for.</param>
    /// <param name="older">
    /// Versions the project may have been on before the path, without a rename: there a column is known by its code. Only when the path is
    /// <see cref="FromTheBeginning"/>.
    /// </param>
    public IReadOnlyList<Stretch> Of(IReadOnlyCollection<ColumnOfPath> columns, int versionId, IReadOnlySet<int> older)
    {
        var known = columns.ToDictionary(c => c.Id);
        var byTable = columns.GroupBy(c => c.TableId).ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase));
        var byVersion = columns.ToLookup(c => c.VersionId);
        var result = new List<Stretch>();
        int[] starts = [0, .. _moves.Select(m => m.Record.FromPeriodKey).Where(k => k > 0).Distinct().Order()];
        for (var i = 0; i < starts.Length; i++)
        {
            var moves = _moves.Where(m => m.Record.FromPeriodKey <= starts[i]).ToList();
            if ((moves.Count == 0 ? First : moves[^1].Record.ToVersionId) == versionId)
            {
                OfMonths(moves, starts[i], i + 1 < starts.Length ? starts[i + 1] - 1 : int.MaxValue);
            }
        }

        return result;

        void OfMonths(List<KeptMove> all, int firstKey, int lastKey)
        {
            // Later moves are from the same month on or a later one, so those of these months are the first ones of the path.
            var passed = Math.Min(_passed, all.Count);
            var moves = all[passed..];
            var isFirst = FromTheBeginning && passed == 0;

            // From the end: where the numbers of the columns of each stay stand today.
            var places = new Dictionary<int, Place>[moves.Count + 1];
            var versions = new int[moves.Count + 1];
            versions[^1] = versionId;
            places[^1] = byVersion[versionId].ToDictionary(c => c.Id, c => new Place(c.Id, null));
            for (var i = moves.Count - 1; i >= 0; i--)
            {
                versions[i] = moves[i].Record.FromVersionId;
                var step = new Step(moves[i].Record, known, byTable);
                places[i] = byVersion[versions[i]].ToDictionary(c => c.Id, c => step.Of(c, places[i + 1]));
            }

            var start = isFirst ? DateTime.MinValue : passed > 0 ? all[passed - 1].At : _moves[0].Record.Since ?? _moves[0].At;
            for (var i = 0; i < versions.Length; i++)
            {
                // Between two stays on one version the border lies in the middle at the latest.
                var left = i == 0 ? -1 : Array.LastIndexOf(versions, versions[i], i - 1);
                var again = Array.IndexOf(versions, versions[i], i + 1);
                var from = i == 0 ? start
                    : Later(moves[i - 1].At - ClockSlack, left >= 0 ? Middle(moves[left].At, moves[i - 1].At) : isFirst ? moves[0].At : start);
                var to = i == moves.Count ? DateTime.MaxValue
                    : Earlier(moves[i].At + ClockSlack, again >= 0 ? Middle(moves[i].At, moves[again - 1].At) : DateTime.MaxValue);
                foreach (var (column, place) in places[i])
                {
                    Add(column, from, to, place, null);
                }
            }

            if (!isFirst)
            {
                return;
            }

            // Before the path: on a version it comes to later as well, nobody knows which of the two holds when they differ.
            var end = moves.Count == 0 ? DateTime.MaxValue : moves[0].At;
            var ofFirst = byVersion[versions[0]].GroupBy(c => (c.TablePath, c.Code), PathComparer.Instance).ToDictionary(g => g.Key, g => g.First().Id, PathComparer.Instance);
            foreach (var column in columns.Where(c => c.VersionId != versions[0] && older.Contains(c.VersionId)))
            {
                var place = ofFirst.TryGetValue((column.TablePath, column.Code), out var same) ? places[0][same] : null;
                var stay = Array.IndexOf(versions, column.VersionId) is >= 0 and var at ? places[at][column.Id] : null;
                Add(column.Id, DateTime.MinValue, end, place ?? stay ?? Place.Nowhere, place is null || stay is null || stay.Equals(place) ? null : stay);
            }

            void Add(int column, DateTime from, DateTime to, Place place, Place? other)
            {
                if (from < to)
                {
                    result.Add(new Stretch(column, from, to, firstKey, lastKey, PlacesOf(place, other)));
                }
            }
        }
    }

    private static List<PlaceOfToday> PlacesOf(Place place, Place? other)
    {
        List<Place> all = other is null ? [place] : [place, other];
        return all.Exists(p => p.ByMonth is not null)
            ? [.. Enumerable.Range(1, 12).SelectMany(m => all.Select(p => new PlaceOfToday(m, p.In(m), other is not null)).Distinct())]
            : [.. all.Select(p => new PlaceOfToday(null, p.ColumnId, other is not null))];
    }

    private static DateTime Later(DateTime one, DateTime other) => one > other ? one : other;

    private static DateTime Earlier(DateTime one, DateTime other) => one < other ? one : other;

    private static DateTime Middle(DateTime one, DateTime other) => one >= other ? one : new DateTime(one.Ticks + ((other.Ticks - one.Ticks) / 2), one.Kind);

    /// <summary>One column for every month, or one for each.</summary>
    private sealed record Place(int? ColumnId, int?[]? ByMonth)
    {
        public static readonly Place Nowhere = new(null, null);

        public int? In(int month) => ByMonth is null ? ColumnId : ByMonth[month - 1];

        public bool Equals(Place? other)
            => other is not null && ColumnId == other.ColumnId
               && (ByMonth is null ? other.ByMonth is null : other.ByMonth is not null && Enumerable.SequenceEqual(ByMonth, other.ByMonth));

        public override int GetHashCode() => ColumnId ?? 0;
    }

    /// <summary>What one move did to the columns.</summary>
    private sealed class Step
    {
        private readonly Dictionary<int, int> _renamed;
        private readonly Dictionary<int, int> _tables;
        private readonly ILookup<int, int[]> _months;
        private readonly HashSet<int> _taken;
        private readonly Dictionary<int, ColumnOfPath> _known;
        private readonly Dictionary<int, Dictionary<string, ColumnOfPath>> _byTable;

        public Step(VersionPathRecord record, Dictionary<int, ColumnOfPath> known, Dictionary<int, Dictionary<string, ColumnOfPath>> byTable)
        {
            _known = known;
            _byTable = byTable;
            _tables = record.Tables.GroupBy(t => t[0]).ToDictionary(g => g.Key, g => g.First()[1]);
            _renamed = record.Columns.GroupBy(c => c[0]).ToDictionary(g => g.Key, g => g.First()[1]);
            _months = record.Months.ToLookup(c => c[0]);
            _taken = [.. record.Columns.Select(c => c[1]), .. record.Months.Select(c => c[2])];
        }

        public Place Of(ColumnOfPath column, Dictionary<int, Place> next)
        {
            if (_months.Contains(column.Id))
            {
                var months = new int?[12];
                foreach (var pair in _months[column.Id].Where(p => p[1] is >= 1 and <= 12))
                {
                    months[pair[1] - 1] = next.GetValueOrDefault(pair[2])?.In(pair[1]);
                }

                return new Place(null, months);
            }

            if (_renamed.TryGetValue(column.Id, out var renamed))
            {
                return next.GetValueOrDefault(renamed) ?? Place.Nowhere;
            }

            // By the code, unless that column got its number from another one.
            return _tables.TryGetValue(column.TableId, out var table) && _byTable.TryGetValue(table, out var there)
                   && there.TryGetValue(_known[column.Id].Code, out var same) && !_taken.Contains(same.Id)
                ? next.GetValueOrDefault(same.Id) ?? Place.Nowhere
                : Place.Nowhere;
        }
    }

    private sealed class PathComparer : IEqualityComparer<(string TablePath, string Code)>
    {
        public static readonly PathComparer Instance = new();

        public bool Equals((string TablePath, string Code) x, (string TablePath, string Code) y)
            => string.Equals(x.TablePath, y.TablePath, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Code, y.Code, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string TablePath, string Code) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TablePath), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Code));
    }
}
