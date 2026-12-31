using System.Collections;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// The list for a reader whose role is limited to months asks about all twelve months of the year. Months with the same limits are worked out
/// once a request, whatever the number of documents, and the answer stays the one of the rule asked month by month.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait("Requirement", "fx-list-month-limits-work")]
public sealed class ListDocumentsMonthLimitsWorkTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int UserId = 9;
    private const int Year = 2026;
    private static readonly DateTime Changed = new(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Work is counted as questions to the rights of the role: one a resource and a decision.</summary>
    /// <param name="ownerDecides">A project where the owner decides and the reader, an owner, has no role limited to months.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_work_on_the_limits_does_not_grow_with_the_documents_nor_with_the_months(bool ownerDecides)
    {
        var one = await QuestionsAsync(documents: 1, ownerDecides);
        var ten = await QuestionsAsync(documents: 10, ownerDecides);

        Assert.True(one.Limits > 0);
        Assert.Equal(one.Limits, ten.Limits);

        // Whether a document is in the list of the reader at all is asked before any limits: once a document, and only whether its project is denied.
        // That one look is all a further document may cost, whatever the number of months.
        Assert.Equal(one.All + (10 - 1), ten.All);

        // 1 project, 3 sheets, 12 tables, 240 columns: every resource is decided once or twice, not once for each month.
        const int Decisions = 3 + 12 + 240;
        Assert.InRange(one.All, Decisions, Decisions * 4 * 2);
    }

    /// <summary>
    /// The rule asked month by month over limits made for that month alone gives the same list and the same marks: roles limited to months,
    /// to sheets, both and neither, several at once, closed sheets, tables and columns, a project where the owner decides, documents shared with the reader, copies of sheets.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_answer_is_that_of_every_month_asked_alone(bool ownerDecides)
    {
        var random = new Random(20261227);
        var seen = new HashSet<(bool, bool, bool)>();
        for (var i = 0; i < 400; i++)
        {
            var (snapshot, resources) = Template(sheets: 3, tables: 2, columns: 14);
            var layers = Enumerable.Range(0, random.Next(0, 5)).Select(_ => Layer(random, resources)).ToList();
            var shared = Enumerable.Range(0, random.Next(3) == 0 ? random.Next(1, 4) : 0).Select(_ => Shared(random)).ToList();
            var profile = Profile(
                layers, ownerDecides, random.Next(4) == 0 ? new HashSet<string> { resources[random.Next(resources.Count)] } : new HashSet<string>(),
                readsProject: layers.Count == 0 || random.Next(3) == 0, participates: shared.Count > 0);
            int? period = random.Next(3) == 0 ? null : (Year * 100) + random.Next(1, 13);
            int? year = period is null && random.Next(2) == 0 ? Year : null;
            int? staleYear = random.Next(2) == 0 ? Year : null;
            var owner = random.Next(2) == 0 ? UserId : 77;
            DocumentReadScope Fresh() => DocumentReadScope.ForParticipant(profile, Project, snapshot, shared, owner, documentId: 1);
            string[] sheets = random.Next(2) == 0 ? ["S1", "S2"] : ["S1", "S2", "S3"];
            var document = Document(1, sheets) with { OwnerUserId = owner };
            var access = Substitute.For<IAccessDecisionService>();
            access.ReadScopeAsync(profile, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ => Fresh());
            access.ReadScopesAsync(profile, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyDictionary<long, DocumentReadScope>)new Dictionary<long, DocumentReadScope> { [1] = Fresh() });

            var row = Assert.Single(await DocumentSheetVisibility.ApplyAsync(
                access, profile, [document], period, known: null, CancellationToken.None, year, staleYear));

            // The rule, as it is written: nothing shared between the months.
            DocumentReadScope In(int month) => Fresh().InPeriod(PeriodKey.Create(Year, month));
            var own = period is { } p ? Fresh().InPeriod(new PeriodKey(p)) : Fresh();
            bool Closed(DocumentReadScope s) => s.HiddenTableIds().Count > 0 || s.HiddenColumnIds().Count > 0 || sheets.Any(c => !s.CanReadSheetCode(c));
            bool ClosedInProject(DocumentReadScope s) => s.HiddenSheetIds().Count > 0 || s.HiddenTableIds().Count > 0 || s.HiddenColumnIds().Count > 0;
            var months = period is not null || year is not null
                ? Enumerable.Range(1, 12).Select(In).ToList()
                : [.. Fresh().MonthSpans().Select(s => s.Scope)];
            var narrowed = Closed(own);
            var last = narrowed || (Fresh().DependsOnPeriod && months.Any(Closed));
            var someMonth = year is not null && profile.Scoped[Project].Narrowed.Any(l => l.PeriodFrom is not null) && Enumerable.Range(1, 12).Any(m => ClosedInProject(In(m)));
            var stale = narrowed || someMonth || ClosedInProject(own) || (staleYear is not null && Enumerable.Range(1, 12).Any(m => ClosedInProject(In(m))));

            var what = $"case {i}, period {period}, year {year}, stale year {staleYear}, owner {owner}, {layers.Count} layers, {shared.Count} shared";
            Assert.True((last ? (DateTime?)null : Changed) == row.ModifiedAt, what);
            Assert.True((last ? null : "Editor") == row.ModifiedByDisplayName, what);
            Assert.True((last ? null : "Approver") == row.ApproverDisplayName, what);
            Assert.True((stale ? (bool?)null : true) == row.ResultsStale, what);
            Assert.True((stale ? ResultsStaleUndeterminedReason.PartiallyHidden : (ResultsStaleUndeterminedReason?)null) == row.ResultsStaleUndetermined, what);
            Assert.True((narrowed || someMonth ? (int?)null : 4) == row.ErrorCount, what);
            Assert.Equal(sheets.Where(own.CanReadSheetCode).SelectMany(s => new[] { s, s + "#7" }), row.Sheets!.Select(s => s.Code));
            Assert.Equal(sheets.Count(own.CanReadSheetCode), row.SheetCount);
            seen.Add((narrowed, last, stale));
        }

        // Open readers, readers closed out of this month and those closed out of another month only are all among the cases.
        Assert.Contains((false, false, false), seen);
        Assert.Contains((true, true, true), seen);
        Assert.Contains(seen, s => !s.Item1 && s.Item2);
    }

    private static async Task<(int Limits, int All)> QuestionsAsync(int documents, bool ownerDecides)
    {
        var (snapshot, _) = Template(sheets: 3, tables: 4, columns: 20);
        var denies = new CountingSet();
        IReadOnlyList<NarrowedAccess> months = ownerDecides
            ? []
            : [new NarrowedAccess(
                null, new PeriodKey(202601), new PeriodKey(202612),
                new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = GrantLevel.Read }, denies, new HashSet<int> { 5 }, new HashSet<string>())];
        var profile = Profile(months, ownerDecides, ownerDecides ? denies : new HashSet<string>(), readsProject: ownerDecides, participates: false);
        var access = Substitute.For<IAccessDecisionService>();
        access.ReadScopeAsync(profile, Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => DocumentReadScope.For(profile, Project, snapshot, UserId, documentId: 1));

        var rows = await DocumentSheetVisibility.ApplyAsync(
            access, profile, [.. Enumerable.Range(1, documents).Select(i => Document(i, ["S1", "S2", "S3"]) with { OwnerUserId = UserId })], 202603, known: null, CancellationToken.None, staleYear: Year);

        Assert.Equal(documents, rows.Count);
        Assert.All(rows, r => Assert.Equal(Changed, r.ModifiedAt));
        return (denies.AskedBelowProject, denies.Asked);
    }

    private static (TemplateVersionSnapshot Snapshot, List<string> Resources) Template(int sheets, int tables, int columns)
    {
        var template = new TemplateBuilder();
        var resources = new List<string> { $"{ResourceKind.Project}:{Project}" };
        for (var s = 1; s <= sheets; s++)
        {
            var sheet = template.Sheet($"S{s}");
            resources.Add($"{ResourceKind.Sheet}:{sheet.Id}");
            for (var t = 1; t <= tables; t++)
            {
                var table = template.Table(sheet, $"T{s}{t}");
                resources.Add($"{ResourceKind.Table}:{table.Id}");
                for (var c = 1; c <= columns; c++)
                {
                    resources.Add($"{ResourceKind.Column}:{template.Column(table, $"C{c}", isMonthColumn: c <= 12).Id}");
                }
            }
        }

        return (template.Build(), resources);
    }

    private static NarrowedAccess Layer(Random random, List<string> resources)
    {
        var project = $"{ResourceKind.Project}:{Project}";
        var grants = new Dictionary<string, GrantLevel>();
        if (random.Next(4) != 0)
        {
            grants[project] = GrantLevel.Read;
        }

        if (random.Next(4) == 0)
        {
            grants[resources[random.Next(1, resources.Count)]] = random.Next(2) == 0 ? GrantLevel.None : GrantLevel.Write;
        }

        var from = random.Next(1, 13);
        var to = random.Next(from, 13);
        var months = random.Next(4) switch { 0 => (From: (int?)null, To: (int?)null), 1 => (From: 1, To: 12), _ => (From: from, To: to) };
        return new NarrowedAccess(
            random.Next(3) == 0 ? new HashSet<string> { "S1", $"S{random.Next(1, 4)}" } : null,
            months.From is { } f ? PeriodKey.Create(Year, f) : null, months.To is { } l ? PeriodKey.Create(Year, l) : null,
            grants, random.Next(3) == 0 ? new HashSet<string> { resources[random.Next(1, resources.Count)] } : new HashSet<string>(),
            new HashSet<int> { 5 }, new HashSet<string>())
        {
            ApprovesAny = random.Next(3) == 0,
            ActsAsDeputy = random.Next(3) == 0,
            MonthsArePeriods = random.Next(2) == 0,
        };
    }

    /// <summary>A part of the document given to the reader: all of it, a sheet or a table, in every month, in one, or a column month.</summary>
    private static ParticipationGrant Shared(Random random)
    {
        var sheet = random.Next(1, 4);
        var month = random.Next(1, 13);
        return new ParticipationGrant(
            random.Next(2) == 0 ? GrantLevel.Read : GrantLevel.Write, random.Next(4) == 0 ? null : $"S{sheet}",
            random.Next(2) == 0 ? null : $"T{sheet}{random.Next(1, 3)}", random.Next(2) == 0 ? null : PeriodKey.Create(Year, month),
            random.Next(3) == 0 ? (byte)month : null);
    }

    private static AccessProfile Profile(
        IReadOnlyList<NarrowedAccess> layers, bool ownerDecides, IReadOnlySet<string> denied, bool readsProject, bool participates)
        => new()
        {
            OwnerScopedProjectIds = ownerDecides ? new HashSet<int> { Project } : new HashSet<int>(),
            CacheKey = "u9:s1",
            UserId = UserId,
            SecurityStamp = "s1",
            Permissions = new HashSet<string> { "Document.View" },
            Grants = readsProject
                ? new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = GrantLevel.Read }
                : new Dictionary<string, GrantLevel>(),
            Denies = denied,
            HasDocumentParticipations = participates,
            RoleIds = new HashSet<int> { 5 },
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new(new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>()) { Narrowed = layers },
            },
        };

    private static DocumentSummary Document(long id, string[] sheets)
    {
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "S" });
        return new DocumentSummary(
            id, Project, "DOC-" + id, DateTime.UnixEpoch, sheets.Length, new Dictionary<string, string>(),
            ErrorCount: 4, ModifiedAt: Changed, ModifiedByDisplayName: "Editor", ResultsStale: true,
            Sheets: [.. sheets.SelectMany(s => new[] { new DocumentSheetState(s, name, "Draft"), new DocumentSheetState(s + "#7", name, "Draft") })],
            IncludedSheetCodes: sheets, ApproverDisplayName: "Approver", PeriodKind: nameof(PeriodKind.Monthly));
    }

    /// <summary>An empty set that counts how often it is asked.</summary>
    private sealed class CountingSet : IReadOnlySet<string>
    {
        private readonly HashSet<string> _none = [];

        public int Asked { get; private set; }

        /// <summary>The questions about a sheet, a table or a column: the work on the limits.</summary>
        public int AskedBelowProject { get; private set; }

        public int Count => 0;

        public bool Contains(string item)
        {
            Asked++;
            AskedBelowProject += item.StartsWith($"{ResourceKind.Project}:", StringComparison.Ordinal) ? 0 : 1;
            return false;
        }

        public bool IsProperSubsetOf(IEnumerable<string> other) => _none.IsProperSubsetOf(other);

        public bool IsProperSupersetOf(IEnumerable<string> other) => _none.IsProperSupersetOf(other);

        public bool IsSubsetOf(IEnumerable<string> other) => _none.IsSubsetOf(other);

        public bool IsSupersetOf(IEnumerable<string> other) => _none.IsSupersetOf(other);

        public bool Overlaps(IEnumerable<string> other) => _none.Overlaps(other);

        public bool SetEquals(IEnumerable<string> other) => _none.SetEquals(other);

        public IEnumerator<string> GetEnumerator() => _none.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _none.GetEnumerator();
    }
}
