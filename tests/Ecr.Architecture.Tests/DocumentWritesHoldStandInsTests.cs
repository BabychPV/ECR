// tests/Ecr.Architecture.Tests/DocumentWritesHoldStandInsTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F384: every request that changes something under <c>documents/{id}</c> either makes sure in its transaction that whoever writes in place of the owner
/// still does, or stands here with the reason why it need not. A new one is named here before it is merged.
/// </summary>
public sealed class DocumentWritesHoldStandInsTests
{
    private const string Closed = "closed to who works in place of the owner";
    private const string Reads = "changes nothing";
    private const string OwnWork = "the own work of a recipient, not in place of the owner";
    private const string Job = "asks for a background run; the right is checked before";

    /// <summary>Controller and action: the handler that holds the entry (with the method, where one class has several), or the reason after a dash.</summary>
    private static readonly Dictionary<string, string> Writes = new(StringComparer.Ordinal)
    {
        ["Cells.GetRowsByKeys"] = "-" + Reads,
        ["Cells.Patch"] = "PatchCellsHandler",
        ["Cells.PatchStyles"] = "PatchCellStylesHandler",
        ["Cells.CreateRow"] = "CreateRowHandler",
        ["Cells.DeleteRow"] = "DeleteRowHandler",
        ["DocumentAfterSave.Revalidate"] = "-" + Job,
        ["DocumentEditAssignments.Upsert"] = "-" + Closed,
        ["DocumentEditAssignments.Delete"] = "-" + Closed,
        ["DocumentEditAssignments.Fill"] = "-" + OwnWork,
        ["DocumentEditAssignments.Recall"] = "-" + OwnWork,
        ["DocumentEditAssignments.ReassignIssuer"] = "-" + Closed,
        ["DocumentEditAssignments.Validate"] = "ValidateEditAssignmentHandler",
        ["DocumentEditAssignments.Return"] = "ReturnEditAssignmentHandler",
        ["DocumentEditAssignments.ApplySet"] = "-" + Closed,
        ["DocumentEditAssignments.Copy"] = "-" + Closed,
        ["DocumentOwner.Transfer"] = "-" + Closed,
        ["DocumentPeriodReopens.Open"] = "-" + Closed,
        ["DocumentPeriodReopens.Close"] = "-" + Closed,
        ["DocumentPermitBindings.Refresh"] = "RefreshPermitBindingHandler",
        ["DocumentPermitHistory.SaveSplits"] = "SaveCellSplitsHandler",
        ["DocumentPermitHistory.AddRow"] = "AddRowPermitHandler",
        ["DocumentPermitHistory.UndoRow"] = "UndoRowPermitHandler",
        ["DocumentPermitHistory.AddHeader"] = "AddHeaderPermitHandler",
        ["DocumentPermitHistory.UndoHeader"] = "UndoHeaderPermitHandler",
        ["DocumentPurge.Purge"] = "-" + Closed,
        ["DocumentSourceRefresh.Post"] = "RefreshFromSourceHandler",
        ["DocumentWaitingValues.Decide"] = "LeaveAsApprovedHandler",
        ["DocumentWorkflowHistory.Recall"] = "RecallSheetHandler",
        ["Documents.Delete"] = "-" + Closed,
        ["Documents.ChangeKey"] = "-" + Closed,
        ["Documents.PatchHeader"] = "PatchDocumentHeaderHandler",
        ["Documents.Validate"] = "-" + Reads,
        ["Documents.Recalculate"] = "-" + Job,
        ["Documents.MigrateVersion"] = "-" + Closed,
        ["Documents.Submit"] = "SubmitSheetHandler",
        ["Documents.Approve"] = "ApproveSheetHandler",
        ["Documents.RecalculateApprovedDependents"] = "-" + Job,
        ["Documents.Reopen"] = "ReopenDocumentHandler",
        ["Documents.AddSheetCopy"] = "-" + Closed,
        ["Documents.RenameSheetGroup"] = "-" + Closed,
        ["Documents.DeleteSheetCopy"] = "-" + Closed,
        ["Documents.ExportCalculationResultsYear"] = "-" + Reads,
        ["Documents.Export"] = "-" + Reads,
        ["Documents.ImportPreview"] = "-" + Reads,
        ["Documents.ImportApply"] = "PatchCellsHandler",
        ["RowLocks.Create"] = "CreateRowLocksHandler",
        ["RowLocks.Release"] = "ReleaseRowLockHandler",
        ["TableDiscussions.Post"] = "TableDiscussionCommands:PostAsync",
        ["TableDiscussions.Edit"] = "TableDiscussionCommands:EditAsync",
        ["TableDiscussions.Delete"] = "TableDiscussionCommands:DeleteAsync",
        ["TableDiscussions.MarkRead"] = "-the marks of the reader alone",
        ["TableQuery.Query"] = "-" + Reads,
        ["TableQuery.SearchDistinct"] = "-" + Reads,
    };

    private static readonly Regex Route = new("""\[Route\("([^"]+)"\)\]""", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex Action = new(
        """\[Http(?:Post|Put|Patch|Delete)(?:\("([^"]*)"\))?[\s\S]*?public (?:async )?[\w<>?. ]+ (\w+)\(""", RegexOptions.None, TimeSpan.FromSeconds(5));

    private static readonly Regex Holds = new(
        @"\.WriteDocuments?Async\(|InTransactionAsync\(uow, access, profile,", RegexOptions.None, TimeSpan.FromSeconds(5));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "F384")]
    public void Every_change_of_a_document_holds_the_entry_or_says_why_not()
    {
        var files = SourceTree.Production();
        var found = files
            .Where(f => f.Path.EndsWith("Controller.cs", StringComparison.Ordinal))
            .SelectMany(ActionsOnDocuments)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Writes.Keys.Order(StringComparer.Ordinal), found);

        var without = Writes.Values
            .Where(v => v[0] != '-')
            .Distinct(StringComparer.Ordinal)
            .Where(name => !TextsOf(name, files).Any(text => Holds.IsMatch(text)))
            .ToList();
        Assert.True(without.Count == 0, "Nothing holds the entry in: " + string.Join(", ", without));
    }

    /// <summary>The text of a class, part by part, or of one of its methods: from its line to the closing brace in the same column.</summary>
    private static IEnumerable<string> TextsOf(string name, IReadOnlyList<SourceFile> files)
    {
        var parts = name.Split(':');
        var texts = files.SelectMany(f => Blocks(f.Text, $@"^public sealed (?:partial )?class {parts[0]}\b", string.Empty));
        return parts.Length == 1 ? texts : texts.SelectMany(text => Blocks(text, $@"^    public (?:async )?Task[^\n]* {parts[1]}\(", "    "));
    }

    private static IEnumerable<string> Blocks(string text, string start, string indent)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (Match match in Regex.Matches(lines, start, RegexOptions.Multiline, TimeSpan.FromSeconds(5)))
        {
            var end = lines.IndexOf($"\n{indent}}}\n", match.Index, StringComparison.Ordinal);
            yield return end < 0 ? lines[match.Index..] : lines[match.Index..end];
        }
    }

    private static IEnumerable<string> ActionsOnDocuments(SourceFile file)
    {
        var controller = Path.GetFileName(file.Path)[..^"Controller.cs".Length];
        var route = Route.Match(file.Text).Groups[1].Value;
        return Action.Matches(file.Text)
            .Where(m => $"{route}/{m.Groups[1].Value}".StartsWith("api/v1/documents/{", StringComparison.Ordinal))
            .Select(m => $"{controller}.{m.Groups[2].Value}");
    }
}
