// tests/Ecr.Architecture.Tests/DocumentOwnerComparisonGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Every place that compares the owner of a document with a person is listed here with what the comparison is for. A change of what
/// the owner may do has to reach all of them: in the program and in the text of SQL.
/// </summary>
/// <remarks>
/// The source is read, not the assembly: some stores compare in SQL. A new comparison makes the test red until it is listed;
/// so does a listed one that is gone.
/// </remarks>
public sealed class DocumentOwnerComparisonGuardTests
{
    /// <summary>What a comparison with the owner decides.</summary>
    private enum Use
    {
        /// <summary>What the owner sees or does while working in the document.</summary>
        Work,

        /// <summary>Only the owner in person: giving the document away, deleting it, locking its rows, a filter by the owner.</summary>
        InPerson,

        /// <summary>Not the owner of a document: who started a job, wrote a message, locked a row, holds a session.</summary>
        Other,
    }

    private const string App = "src/Ecr.Application/";
    private const string Doc = App + "Documents/";
    private const string Db = "src/Ecr.Infrastructure/Persistence/";
    private const string Service = "src/Ecr.Infrastructure/Security/AccessDecisionService.cs";

    private static readonly (string File, string Comparison, int Times, Use For)[] Known =
    [
        (App + "Security/AccessProfile.cs", "owner == UserId", 2, Use.Work),
        (App + "Security/StandInRight.cs", "owner == OwnerUserId", 1, Use.Work),
        (App + "Security/EditRules.cs", "owner == profile.UserId", 1, Use.Work),
        (App + "Security/EditAssignmentGuard.cs", "userId == documentOwnerUserId", 1, Use.Work),
        (App + "Workflow/ReopenDocumentHandler.cs", "owner == profile.UserId", 1, Use.Work),
        (App + "Workflow/ApprovalQueue/ListMyApprovalQueueHandler.cs", "r.DocumentOwnerUserId != profile.UserId", 1, Use.Work),
        (App + "Workflow/ApprovalQueue/ListMyApprovalQueueHandler.cs", "row.DocumentOwnerUserId == profile.UserId", 1, Use.Work),
        (App + "Workflow/ReturnedSheets/ListMyReturnedSheetsHandler.cs", "row.OwnerUserId == userId", 1, Use.Work),
        (App + "Permits/MyTasks/PermitTaskView.cs", "scope.OwnerUserId == profile.UserId", 1, Use.Work),
        (App + "Permits/MyTasks/PermitTaskView.cs", "kind.OwnerId == profile.UserId", 1, Use.Work),
        (App + "Permits/MyTasks/PermitTaskView.cs", "scope.OwnerUserId != kind.OwnerId", 1, Use.Work),
        (Doc + "DocumentQueryHandlers.cs", "document.OwnerUserId == profile.UserId", 2, Use.Work),
        (Doc + "DocumentQueryHandlers.cs", "document.OwnerUserId != profile.UserId", 1, Use.Work),
        (Doc + "DocumentQueryHandlers.cs", "ownerUserId == profile.UserId", 2, Use.Work), // one of the two is about deleting: in person
        (Doc + "DocumentSheetVisibility.cs", "document.OwnerUserId != readerUserId", 1, Use.Work),
        (Doc + "EditAssignments/EditAssignmentAccess.cs", "authorUserId == profile.UserId", 3, Use.Work), // two of the three name people: in person
        (Doc + "EditAssignments/EditAssignmentHandlers.cs", "r.DocumentOwnerUserId == profile.UserId", 1, Use.Work),
        (Service, "contexts[i].DocumentOwnerUserId != profiles[i].UserId", 1, Use.Work),
        (Db + "ApprovalQueueStore.cs", "x.d.CreatedByUserId == ownerUserId", 2, Use.Work),
        (Db + "ApprovalQueueStore.cs", "x.d.CreatedByUserId == userId", 2, Use.Work),
        (Db + "DocumentListSummaryStore.cs", "d.CreatedByUserId = {ownedReader}", 4, Use.Work),
        (Db + "DocumentListSummaryStore.cs", "d.CreatedByUserId = {rsReader}", 2, Use.Work),
        (Db + "DocumentListSummaryStore.cs", "d.CreatedByUserId == ownedReader", 2, Use.Work),
        (Db + "DocumentListSummaryStore.cs", "d.CreatedByUserId == ownerUserId", 1, Use.Work),
        (Db + "DocumentRoleScopeQuery.cs", "d.CreatedByUserId == reader", 1, Use.Work),
        (Db + "DocumentStore.cs", "d.CreatedByUserId == reader", 8, Use.Work),
        (Db + "EditAssignmentManagementStore.cs", "x.d.CreatedByUserId == userId", 2, Use.Work),
        (Db + "PermitTaskStore.cs", "d.CreatedByUserId = @owner", 1, Use.Work),
        (Db + "ProjectStore.cs", "document.CreatedByUserId == userId", 1, Use.Work),
        (Db + "ProjectTemplateStore.cs", "d.CreatedByUserId == ownerUserId", 1, Use.Work),
        (Db + "SearchStore.cs", "d.CreatedByUserId = {ownerUserId}", 1, Use.Work),

        (Doc + "DeleteDocumentHandler.cs", "owner == profile.UserId", 1, Use.InPerson),
        (Doc + "RowLocks/RowLockHandlers.cs", "target.OwnerUserId != profile.UserId", 1, Use.InPerson),
        (Doc + "StandIns/OwnerStandInNotifier.cs", "byUserId == entry.OwnerUserId", 1, Use.InPerson),
        (Doc + "StandIns/OwnerStandInRules.cs", "ownerUserId == profile.UserId", 1, Use.InPerson),
        (Doc + "StandIns/OwnerStandInRules.cs", "profile.UserId == parties.OwnerUserId", 2, Use.InPerson),
        (Db + "OwnerStandInQuery.cs", "d.CreatedByUserId == ownerUserId", 2, Use.InPerson),
        (Db + "OwnerStandInQuery.cs", "d.CreatedByUserId == s.OwnerUserId", 2, Use.InPerson),
        (Db + "OwnerStandInQuery.cs", "d.CreatedByUserId == userId", 1, Use.InPerson),
        (Doc + "EditAssignments/TransferDocumentOwnerHandler.cs", "newOwnerId == document.CreatedByUserId", 1, Use.InPerson),
        (Doc + "EditAssignments/TransferDocumentOwnerHandler.cs", "tracked.CreatedByUserId != document.CreatedByUserId", 1, Use.InPerson),
        ("src/Ecr.Domain/Entities/Documents/Document.cs", "newOwnerUserId == CreatedByUserId", 1, Use.InPerson),
        ("src/Ecr.Domain/Entities/Documents/OwnerStandIn.cs", "standInUserId == ownerUserId", 1, Use.InPerson),
        (Db + "DocumentAccessModeStore.cs", "a.DelegatedByUserId != d.CreatedByUserId", 2, Use.InPerson),
        (Db + "DocumentDeletionStore.cs", "m.AuthorUserId != owner", 1, Use.InPerson),
        (Db + "DocumentDeletionStore.cs", "r.UserId != owner", 1, Use.InPerson),
        (Db + "DocumentStore.cs", "d.CreatedByUserId == me", 1, Use.InPerson),
        (Db + "DocumentStore.cs", "d.CreatedByUserId == owner", 1, Use.InPerson),
        (Db + "EditAssignmentManagementStore.cs", "r.CreatedByUserId == userId", 1, Use.InPerson),

        ("src/Ecr.Adapters.Excel/ExcelImporter.cs", "owner != currentUser.UserId", 1, Use.Other),
        ("src/Ecr.Api/Auth/IdleSession.cs", "actor == ownerId", 1, Use.Other),
        ("src/Ecr.Api/Controllers/AuthController.cs", "actor == ownerId", 1, Use.Other),
        ("src/Ecr.Api/Security/SessionUserMiddleware.cs", "tabUserId != ownerId", 1, Use.Other),
        (App + "Integration/IntegrationHandlers.cs", "job.CreatedByUserId == userId", 1, Use.Other),
        (App + "Integration/IntegrationHandlers.cs", "owner == userId", 2, Use.Other),
        (App + "Integration/IntegrationHandlers.cs", "ownerId != userId", 2, Use.Other),
        (App + "Projects/Archive/UnarchiveProjectHandler.cs", "job.CreatedByUserId == profile.UserId", 1, Use.Other),
        (Doc + "CalcStatus/GetDocumentCalcStatusHandler.cs", "failure.CreatedByUserId == me", 1, Use.Other),
        (Doc + "CalcStatus/GetDocumentCalcStatusHandler.cs", "job.CreatedByUserId == me", 1, Use.Other),
        (Doc + "Discussions/TableDiscussionAccess.cs", "u != authorUserId", 1, Use.Other),
        (Doc + "DownloadExportHandler.cs", "book.OwnerUserId != requester", 1, Use.Other),
        (Doc + "RowLocks/RowLockHandlers.cs", "item.OwnerUserId != profile.UserId", 1, Use.Other),
        (Doc + "RowLocks/RowLockHandlers.cs", "record.OwnerUserId == profile.UserId", 1, Use.Other),
        (Doc + "VersionMigration/MigrateDocumentVersionHandler.cs", "active.CreatedByUserId == request.Profile.UserId", 1, Use.Other),
        (Doc + "VersionMigration/MigrateDocumentVersionHandler.cs", "ownerId != request.Profile.UserId", 1, Use.Other),
        (Db + "EditAssignmentStore.cs", "s.OwnerUserId == ownerUserId", 4, Use.Other),
        (Db + "JobProgressStore.cs", "p.CreatedByUserId != author", 3, Use.Other),
        (Db + "JobProgressStore.cs", "p.CreatedByUserId == author", 6, Use.Other),
        (Db + "JobRunHistoryReader.cs", "h.CreatedByUserId == author", 1, Use.Other),
        (Db + "OwnerStandInQuery.cs", "s.OwnerUserId == ownerId", 1, Use.Other),
        (Db + "OwnerStandInQuery.cs", "x.Id == s.CreatedByUserId", 1, Use.Other),
        (Db + "OwnerStandInStore.cs", "s.OwnerUserId = {1}", 1, Use.Other),
        (Doc + "StandIns/OwnerStandInRules.cs", "s.OwnerUserId != entry.OwnerUserId", 1, Use.Other), // which of today's entries are of the same owner
        (Db + "OwnerStandInStore.cs", "s.OwnerUserId == ownerUserId", 1, Use.Other),
        (Db + "RowLockStore.cs", "x.OwnerUserId != userId", 1, Use.Other),
        (Db + "TableDiscussionStore.cs", "m.AuthorUserId == authorUserId", 1, Use.Other),
        (Service, "last.OwnerUserId == ownerUserId", 1, Use.Other),
        (Service, "s.OwnerUserId == row.CreatedByUserId", 1, Use.Other),
        (Service, "x.OwnerUserId != userId", 1, Use.Other),
    ];

    private const string Before = @"(?:[\w!?]+(?:\[\w+\])?\.)*";

    /// <summary>A name that is the owner by itself.</summary>
    private const string Owner = Before + @"(?:\w*[oO]wnerUserId|CreatedByUserId|authorUserId)\b";

    /// <summary>A name that is the owner only next to a person: the same words are used for the owner of a value or of a month.</summary>
    private const string OwnerOfSomething = Before + @"(?:owner|\w*[oO]wnerId)\b";

    private const string Person = "(?:" + Before + @"(?:\w*UserId|userId)|me|reader|actor|requester)\b";
    private const string Anyone = "(?:" + Before + @"\w+)";
    private const string Equal = @"\s*(?:==|!=)\s*";

    private static readonly Regex Comparison = new(
        @"(?<![\w.@{])(?:"
        + Owner + Equal + Anyone + "|" + Anyone + Equal + Owner + "|"
        + OwnerOfSomething + Equal + Person + "|" + Person + Equal + OwnerOfSomething + "|"
        + Owner + @"\s*(?:=|<>)\s*(?:@\w+|\{\w+\})"
        + @")(?![\w.(])",
        RegexOptions.CultureInvariant);

    /// <summary>Not a question about a person: the owner is not known, or the name of the owner is joined.</summary>
    private static readonly Regex NoPerson = new(@"\bnull\b|\bu\.Id\b", RegexOptions.CultureInvariant);

    private static readonly Regex Comment = new(@"(^|\s)(//|--).*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "F384")]
    public void Every_comparison_of_a_document_owner_with_a_person_is_listed()
    {
        var root = SourceTree.Root;
        var found = Directory.EnumerateDirectories(Path.Combine(root, "src"))
            .Where(project => Path.GetFileName(project) != "Ecr.Web")
            .SelectMany(project => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".cs" or ".sql")
            .Select(file => (Name: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(f => !Regex.IsMatch(f.Name, "/(obj|bin|node_modules|Migrations)/", RegexOptions.CultureInvariant))
            .SelectMany(f => ComparisonsIn(File.ReadAllText(f.File)).Select(c => (File: f.Name, Comparison: c)))
            .GroupBy(c => c)
            .ToDictionary(g => g.Key, g => g.Count());
        var known = Known.ToDictionary(k => (k.File, k.Comparison), k => k.Times);

        var differences = found.Keys.Union(known.Keys)
            .Where(k => found.GetValueOrDefault(k) != known.GetValueOrDefault(k))
            .Select(k => $"  {k.File}: {k.Comparison} - found {found.GetValueOrDefault(k)}, listed {known.GetValueOrDefault(k)}")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            differences.Count == 0,
            "The owner of a document is compared with a person in a place that is not listed (or is gone). Decide what it is for "
            + "and list it:" + Environment.NewLine + string.Join(Environment.NewLine, differences));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "F384")]
    [InlineData("if (document.OwnerUserId == profile.UserId)", "document.OwnerUserId == profile.UserId")]
    [InlineData("return profile.UserId != row.CreatedByUserId;", "profile.UserId != row.CreatedByUserId")]
    [InlineData("rows[i].DocumentOwnerUserId != people[i].UserId", "rows[i].DocumentOwnerUserId != people[i].UserId")]
    [InlineData("x is { } owner && owner == me", "owner == me")]
    [InlineData("WHERE d.CreatedByUserId = {reader} AND 1 = 1", "d.CreatedByUserId = {reader}")]
    [InlineData("WHERE d.CreatedByUserId = @me", "d.CreatedByUserId = @me")]
    [InlineData("a.OwnerUserId\n    == b.UserId", "a.OwnerUserId == b.UserId")]
    [InlineData("OwnerUserId = document.CreatedByUserId,", null)]
    [InlineData("if (document.OwnerUserId == null)", null)]
    [InlineData("owner == month", null)]
    [InlineData("db.Users.Where(u => u.Id == d.CreatedByUserId)", null)]
    [InlineData("// document.OwnerUserId == profile.UserId", null)]
    public void The_search_sees_a_comparison_and_nothing_else(string source, string? expected)
        => Assert.Equal(expected is null ? [] : [expected], ComparisonsIn(source));

    private static IEnumerable<string> ComparisonsIn(string source)
        => Comparison.Matches(Comment.Replace(source, string.Empty))
            .Select(m => Regex.Replace(m.Value, @"\s+", " ", RegexOptions.CultureInvariant))
            .Where(c => !NoPerson.IsMatch(c));
}
