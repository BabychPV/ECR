// tests/Ecr.Application.Tests/Documents/DocumentVersionMovesTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>F191: what the journal keeps of a move to another version of the template, and what the history of a document tells of it.</summary>
public sealed class DocumentVersionMovesTests
{
    private const long DocumentId = 501;
    private const int Month = 209903;
    private const int UserId = 7;
    private const int TemplateId = 3;
    private const int OtherTemplateId = 4;
    private static readonly DateTime At = new(2099, 4, 1, 6, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Thousands of columns at risk, with codes as long as a code may be: the record names a part, says how many there were, and stays under 41,000
    /// characters.
    /// </summary>
    /// <remarks>Mutation: keep every name - the record has two million characters.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    public void The_record_of_a_move_has_a_limit_and_says_how_many_columns_there_were()
    {
        const int all = 5000;
        var side = string.Join('.', new string('S', 64), new string('T', 64), new string('C', 64));
        var report = Report([.. Enumerable.Repeat($"{side} \u2192 {side}", all)]);

        var record = VersionMoveRecord.For(At, projectId: 10, TemplateId, isMain: true, report, fromPeriodKey: Month, UserId, correlationId: null);

        Assert.Equal((0, VersionMoveRecord.EntityType, 10), (record.TemplateVersionId, record.EntityType, record.EntityId));
        Assert.InRange(record.NewJson!.Length, 39_000, 41_000);
        var kept = VersionMoveRecord.Read(record.NewJson);
        Assert.NotNull(kept);
        Assert.Equal((all, VersionMoveRecord.MaxColumns, Month), (kept.TypedColumnCount, kept.TypedColumns.Count, kept.FromPeriodKey));
        Assert.Equal([side, side], VersionMoveRecord.AddressesOf(kept.TypedColumns[0]));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"templateId\":3}")]
    [InlineData("[1]")]
    [InlineData("{")]
    public void An_entry_of_another_shape_is_not_a_move(string? json) => Assert.Null(VersionMoveRecord.Read(json));

    /// <summary>
    /// The names a reader may not see are not told, and not that there were such. A code the document no longer has may be that of a hidden column
    /// under its old name: who sees everything reads it, who does not learns only that the list is not whole.
    /// </summary>
    /// <remarks>Mutations: show every kept name; show a code the document does not have to everybody.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(false, "S1.T1.OPEN|S1.T1.SECRET|S1.T1.GONE|S1.T1.GONE \u2192 S1.T1.OPEN", false)]
    [InlineData(true, "S1.T1.OPEN|S1.T1.GONE \u2192 S1.T1.OPEN", true)]
    public async Task A_name_the_reader_may_not_see_is_not_told(bool denied, string expected, bool omitted)
    {
        string[] names = ["S1.T1.OPEN", "S1.T1.SECRET", "S1.T1.GONE", "S1.T1.GONE \u2192 S1.T1.OPEN"];
        var world = new World(denied, Entry(new VersionMoveRecord(TemplateId, true, "1", "2", 0, names, names.Length)));

        var answer = await world.Handler.HandleAsync(DocumentId, Month, year: false, CancellationToken.None).ConfigureAwait(true);

        var move = Assert.Single(answer.Moves);
        Assert.Equal(expected.Split('|'), move.TypedColumns);
        Assert.Equal(omitted, move.TypedColumnsOmitted);
        Assert.Equal(("1", "2", (int?)null, "Olena Koval", At), (move.FromVersion, move.ToVersion, move.FromPeriodKey, move.ByDisplayName, move.At));
        Assert.True(move.WholeProject);
    }

    /// <summary>A move that begins after the open month did not touch it, and one of another template did not touch this document.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(true, 0, true)]
    [InlineData(true, Month, true)]
    [InlineData(true, Month + 1, false)]
    [InlineData(false, 0, false)]
    public async Task Only_moves_that_touched_the_document_in_the_open_month_are_shown(bool main, int from, bool shown)
    {
        var world = new World(denied: false, Entry(new VersionMoveRecord(TemplateId, main, "1", "2", from, [], 0)));

        var answer = await world.Handler.HandleAsync(DocumentId, Month, year: false, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(shown ? 1 : 0, answer.Moves.Count);
        await world.Access.DidNotReceive().ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).ConfigureAwait(true);
    }

    /// <summary>The first month of a move follows the months of the role, as the columns do: it is named when the role has it, else there is none.</summary>
    /// <remarks>Mutation: <c>FromPeriodKey</c> as the record has it.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(209907, null)]
    [InlineData(209910, 209910)]
    public async Task The_first_month_of_a_move_is_one_of_the_months_of_the_role(int from, int? named)
    {
        const int October = 209910;
        var world = new World(denied: false, Entry(new VersionMoveRecord(TemplateId, true, "1", "2", from, [], 0)));
        world.ReadBy(NarrowedReader.Of(October, October), October);

        var move = Assert.Single((await world.Handler.HandleAsync(DocumentId, October, year: false, CancellationToken.None)).Moves);

        Assert.Equal(("1", "2", named, false), (move.FromVersion, move.ToVersion, move.FromPeriodKey, move.WholeProject));
    }

    /// <summary>
    /// The months of a year are those in which the role sees a sheet this document has. In November the role has no sheet of it, only one of the
    /// template that the document was made without: a move from November on touched nothing the reader sees.
    /// </summary>
    /// <remarks>Mutation: <c>VisiblePeriodsAsync</c> without the sheets of the document.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(209910, true)]
    [InlineData(209911, false)]
    public async Task The_months_of_a_year_are_those_with_a_sheet_of_the_document_for_the_role(int from, bool shown)
    {
        const int October = 209910;
        var world = new World(denied: false, Entry(new VersionMoveRecord(TemplateId, true, "1", "2", from, [], 0)));
        world.YearOf(October, closed: 209911);

        var answer = await world.Handler.HandleAsync(DocumentId, October, year: true, CancellationToken.None);

        int[] expected = shown ? [from] : [];
        Assert.Equal(expected, answer.Moves.Select(m => m.FromPeriodKey ?? 0));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task More_moves_than_are_shown_are_told(int beyond, bool olderOmitted)
    {
        var entry = Entry(new VersionMoveRecord(TemplateId, true, "1", "2", 0, [], 0));
        var world = new World(denied: false, [.. Enumerable.Repeat(entry, GetDocumentVersionMovesHandler.MaxMoves + beyond)]);

        var answer = await world.Handler.HandleAsync(DocumentId, Month, year: false, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(GetDocumentVersionMovesHandler.MaxMoves, answer.Moves.Count);
        Assert.Equal(olderOmitted, answer.OlderOmitted);
    }

    /// <summary>
    /// In a project with two templates a document shows the moves of its own one; a document of the main template may name it or have no template.
    /// </summary>
    /// <remarks>Mutation: <c>own == move.TemplateId</c> - always true.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(null, "main")]
    [InlineData(TemplateId, "main")]
    [InlineData(OtherTemplateId, "other")]
    public async Task A_document_shows_the_moves_of_its_own_template(int? own, string expected)
    {
        var world = new World(
            denied: false, own, At,
            Entry(new VersionMoveRecord(TemplateId, true, "1", "main", 0, [], 0)),
            Entry(new VersionMoveRecord(OtherTemplateId, false, "1", "other", 0, [], 0)));

        var answer = await world.Handler.HandleAsync(DocumentId, Month, year: false, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(expected, Assert.Single(answer.Moves).ToVersion);
    }

    /// <summary>A move before the document was created did not touch it; those left out are older still, so nothing is said of them.</summary>
    /// <remarks>Mutations: do not compare the moments; say "older moves" by the count alone.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F191")]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task A_move_before_the_document_was_created_is_not_shown(int createdMinutesLater, bool shown)
    {
        var entry = Entry(new VersionMoveRecord(TemplateId, true, "1", "2", 0, [], 0));
        var world = new World(
            denied: false, templateId: null, At.AddMinutes(createdMinutesLater),
            [.. Enumerable.Repeat(entry, GetDocumentVersionMovesHandler.MaxMoves + 1)]);

        var answer = await world.Handler.HandleAsync(DocumentId, Month, year: false, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal((shown ? GetDocumentVersionMovesHandler.MaxMoves : 0, shown), (answer.Moves.Count, answer.OlderOmitted));
    }

    private static StructureChangeView Entry(VersionMoveRecord record) => new(
        At, VersionMoveRecord.EntityType, AccessBuilder.ProjectId, VersionMoveRecord.Operation, null,
        JsonSerializer.Serialize(record, JsonSerializerOptions.Web), null, UserId, "Olena Koval");

    private static DocumentVersionMigrationDto Report(IReadOnlyList<string> typed) => new(
        DocumentId, 10, 1, 1, "1.0.0", 2, "2.0.0", VersionMigrationMode.Safe, DryRun: false, Applied: true, CanApply: true, [], 0, 0, 0, 0, [],
        ItemsTruncated: false)
    {
        TypedColumns = typed,
    };

    /// <summary>A document of the main template with the columns OPEN and SECRET, and a journal with these entries.</summary>
    private sealed class World
    {
        private readonly IMonthColumnRouter _router = Substitute.For<IMonthColumnRouter>();
        private readonly IDocumentStore _sheets = Substitute.For<IDocumentStore>();
        private readonly int _sheetId;
        private readonly int _versionId;

        public World(bool denied, params StructureChangeView[] entries)
            : this(denied, templateId: null, At, entries)
        {
        }

        public World(bool denied, int? templateId, DateTime created, params StructureChangeView[] entries)
        {
            var template = new TemplateBuilder();
            var sheet = template.Sheet("S1");
            var table = template.Table(sheet, "T1");
            template.Sheet("S2");
            template.Column(table, "OPEN");
            var secret = template.Column(table, "SECRET");
            var snapshot = template.Build();
            (_sheetId, _versionId) = (sheet.Id, snapshot.TemplateVersionId);
            _sheets.GetIncludedSheetIdsAsync(DocumentId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<int>>([sheet.Id]);

            var profile = new AccessBuilder { UserId = UserId }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
            if (denied)
            {
                profile.Deny(ResourceKind.Column, secret.Id);
            }

            Access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile.Build());
            Access.ReadScopeAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>())
                .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
            Access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
            Access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns((int?)AccessBuilder.ProjectId);

            var user = Substitute.For<ICurrentUser>();
            user.UserId.Returns(UserId);
            var audit = Substitute.For<IAuditReader>();
            audit.ReadStructureChangesAsync(
                    Arg.Is<IReadOnlyList<string>>(types => types.Count == 1 && types[0] == VersionMoveRecord.EntityType), AccessBuilder.ProjectId,
                    Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => entries.Take(call.ArgAt<int>(2)).ToList());

            var documents = Substitute.For<IRepository<Document, long>>();
            documents.FindAsync(DocumentId, Arg.Any<CancellationToken>())
                .Returns(new Document(AccessBuilder.ProjectId, "D", createdByUserId: 1, created, templateId));

            Handler = new GetDocumentVersionMovesHandler(audit, documents, Access, user, _router, _sheets);
        }

        public IAccessDecisionService Access { get; } = Substitute.For<IAccessDecisionService>();

        public GetDocumentVersionMovesHandler Handler { get; }

        /// <summary>
        /// The document keeps its year in one table with the calendar October and the closed month. The reader sees the project, but not the sheet
        /// of the document in the closed month.
        /// </summary>
        public void YearOf(int month, int closed)
        {
            _router.Enabled.Returns(true);
            _router.GetDocumentAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(new MonthRoutingDocument(DocumentId, AccessBuilder.ProjectId, _versionId));
            _router.RoutesComputedVersion(_versionId).Returns(true);
            _router.YearPeriodKeysAsync(AccessBuilder.ProjectId, month / 100, Arg.Any<CancellationToken>())
                .Returns<IReadOnlyList<int>>([month, closed]);
            var basis = new AccessBuilder { UserId = UserId }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                .Build();
            Access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
                .Returns(NarrowedReader.ClosedIn(basis, closed, $"{ResourceKind.Sheet}:{_sheetId}"));
        }

        /// <summary>Another reader, whose role has only this month.</summary>
        public void ReadBy(AccessProfile reader, int month)
        {
            Access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(reader);
            Access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call => call.ArgAt<int>(2) == month ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant));
        }
    }
}
