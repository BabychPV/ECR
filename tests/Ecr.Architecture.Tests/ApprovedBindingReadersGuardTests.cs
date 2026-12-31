using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R4: an approved month shows the result it was approved with, so whoever turns a binding into a shown or stored result must ask
/// the approval first. A reader that is forgotten shows another number than the others. Therefore every place that reads the live
/// bindings or the approved sets directly is listed here with its class (who goes through <c>ResultBindings</c> is safe already); a new one is red until somebody has decided about it.
/// </summary>
/// <remarks>Mutation: add <c>db.CalculationBindings</c> to any other file, or remove a line of the list - red.</remarks>
public sealed class ApprovedBindingReadersGuardTests
{
    /// <summary>What a place has to do with an approved month.</summary>
    private enum Use
    {
        /// <summary>Shows, exports, checks or carries over results of a document month: asks the approval.</summary>
        Result,

        /// <summary>Works on the bindings themselves, on a template version or a methodology: always the live ones.</summary>
        Definition,

        /// <summary>Plans a calculation. Approved sheets are not calculated; a wider answer only costs time.</summary>
        Planning,

        /// <summary>Writes or keeps the approved sets.</summary>
        Approval,
    }

    private static readonly Dictionary<string, (Use Use, int Places, string Reason)> Reviewed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Calculations/Scripting/ScriptEnvironmentChecker.cs"] = (Use.Definition, 1, "Checks a script against the tables of a version."),
        ["src/Ecr.Application/Documents/CalculationYear/CalculationYearViewBuilder.cs"] = (Use.Result, 1, "Year view: the archive's copy of a month, under what the approvals hold."),
        ["src/Ecr.Application/Documents/CalculationIssueHints.cs"] = (Use.Result, 2, "Hints of the stored issues: ReadWithoutVersionsAsync first; the two are for a store without approvals (test doubles)."),
        ["src/Ecr.Application/Documents/Issues/SheetMonthState.cs"] = (Use.Result, 1, "Stale results per sheet: ReadWithoutVersionsAsync first; the one is for a store without approvals."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs"] = (Use.Planning, 2, "Required inputs of the rows an edit touches; an approved month is not edited."),
        ["src/Ecr.Application/Documents/RequiredInputs/RequiredInputsScanner.cs"] = (Use.Result, 2, "Missing inputs of a month: ReadWithoutVersionsAsync first; the two are for a store without approvals."),
        ["src/Ecr.Application/Documents/ShownTableBindings.cs"] = (Use.Result, 2, "Header of a table: ReadWithoutVersionsAsync first; the two are for a store without approvals."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.Workbook.cs"] = (Use.Planning, 1, "Required inputs of the rows an edit touches; an approved month is not edited."),
        ["src/Ecr.Application/Ports/IApprovedResultBindings.cs"] = (Use.Result, 2, "The way of every result reader: the approval first, then the present bindings or the archive's copy."),
        ["src/Ecr.Application/Recalculation/SharedNumberLocks.cs"] = (Use.Approval, 1, "The row mark of the approval, to keep the shared numbers only of the rows the approval covers; reads no bindings."),
        ["src/Ecr.Application/Workflow/OutOfDateApproval.cs"] = (Use.Planning, 1, "Which inputs a submitted sheet reads, to tell the person who approves that they changed; it is not approved yet and no result is shown."),
        ["src/Ecr.Application/Workflow/ResultsBehindElsewhere.cs"] = (Use.Planning, 1, "Which inputs the other sheets of a comparison read, to say that their results wait for a calculation; approved sheets are left out, and no result is shown."),
        ["src/Ecr.Application/Workflow/SubmitSheetHandler.cs"] = (Use.Planning, 1, "The sheet that is being submitted; it is not approved yet."),
        ["src/Ecr.Calculations/ScriptCalculationModule.cs"] = (Use.Planning, 1, "Order of the methodologies in one run; an approved sheet is not calculated."),
        ["src/Ecr.Application/Workflow/ReopenDocumentHandler.cs"] = (Use.Approval, 1, "The row mark of the approval that ends, for the record of the rows it left out; reads no bindings."),
        ["src/Ecr.Domain/Entities/Workflow/ApprovalState.cs"] = (Use.Approval, 3, "The row mark of the approval."),
        ["src/Ecr.Infrastructure/DocumentDependencies/MethodologyRegistryEdges.cs"] = (Use.Definition, 2, "Dependency graph of a version."),
        ["src/Ecr.Infrastructure/Jobs/CalculationConsistencyChecks.cs"] = (Use.Result, 6, "Results against bindings: an approved month against those of its approval; the others look at the template. Two of them (a whole-year column, a column of another unit) compare settings only: no number is read or shown."),
        ["src/Ecr.Infrastructure/Jobs/EditAutoRecalculation.cs"] = (Use.Planning, 2, "What an edit has to recalculate; an approved month is not edited."),
        ["src/Ecr.Infrastructure/Jobs/MethodologyReaders.cs"] = (Use.Planning, 1, "Which months an edit makes out of date or recalculates; an approved number stays, no binding is shown."),
        ["src/Ecr.Infrastructure/Jobs/FirstEditWarmer.cs"] = (Use.Definition, 1, "Warms the query plan; the answer is dropped."),
        ["src/Ecr.Infrastructure/Jobs/SourceDocumentChangeHook.cs"] = (Use.Planning, 1, "Whether a methodology of a page that changed at its source may take the changed column, to choose the months that are told; no result is shown."),
        ["src/Ecr.Infrastructure/Jobs/NightlyChangeDependence.cs"] = (Use.Planning, 1, "Which documents a change wakes at night; approved sheets are not calculated, a wider answer only costs time."),
        ["src/Ecr.Infrastructure/Persistence/PartialRunInheritance.cs"] = (Use.Approval, 2, "The row mark of the approval: rows added after it are not covered by it. Decides only since when the first run of a month counts; no number is shown or stored."),
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LateRows.cs"] = (Use.Approval, 2, "The row mark of the approval: rows added after it are not covered by it. Decides only which months get a mark; no number is shown or stored."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ChangedReads.cs"] = (Use.Planning, 2, "Which later months follow a change: the columns an output fills, and whether the bindings are those of the previous run."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs"] = (Use.Planning, 2, "Methodologies of a run of some tables."),
        ["src/Ecr.Infrastructure/Jobs/MonthColumnReads.cs"] = (Use.Planning, 1, "In which months the number of a script that names a month column counts; approved sheets are not calculated."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ReaderMarks.cs"] = (Use.Planning, 2, "Which columns show the changed results of a run, or begin or stop to show one, for the mark of the months that read them; approved sheets get none."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ShownResults.cs"] = (Use.Planning, 1, "Which changed results a submitted or open month shows itself; only for the mark, no number is shown or changed."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.VanishedResults.cs"] = (Use.Planning, 1, "Where a submitted month showed a number that is gone; only for the mark, no number is shown or changed."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.cs"] = (Use.Result, 3, "Pairs table and methodology of a run, read alone or with the tables of the document; approved sheets take theirs from ApprovedBindingReads. The third orders the owners and readers of a run by table and column; no number is shown or stored by it."),
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.Publish.cs"] = (Use.Planning, 1, "Whether a publish will recalculate a document that is being submitted; approved sheets are not recalculated."),
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.Bindings.cs"] = (Use.Planning, 2, "Which sheets of a month that opened again are older than a changed binding; approved sheets get no mark."),
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs"] = (Use.Planning, 1, "Which sheets of a month that opened again are recalculated, and approved sheets are not calculated."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedBindingReads.cs"] = (Use.Result, 7, "Reads present bindings and approvals in one command, and what the calculation of the first month has to keep."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedBindingSetSql.cs"] = (Use.Approval, 13, "The only text that writes the sets; the counts for the health card."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.cs"] = (Use.Planning, 4, "Which approved sheets have a methodology, whether one may read another month, which of them read a changed value or row, and whether a methodology of theirs has a version published since; no result is shown or changed, a wider answer is only a mark too many."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Formulas.cs"] = (Use.Planning, 1, "Which versions of approved sheets have no methodology at all, so that nothing of one is read for them; no result is shown or changed."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Planned.cs"] = (Use.Planning, 1, "F268: which versions have a methodology at all, so that nothing of one is read for the others; no result is shown or changed."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedMarkForecast.Owed.cs"] = (Use.Planning, 1, "F268: which versions have a methodology at all, to say that open months of moved documents wait for a calculation; no result is read."),
        ["src/Ecr.Infrastructure/Persistence/ArchivedCalculationSnapshotStore.cs"] = (Use.Result, 1, "Bindings of an archived month, from the archive's copy."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.ChangedCellMarks.cs"] = (Use.Result, 4, "Cells changed since a submission: the sheet waits for a decision, no approval holds bindings for it, so the present ones are right."),
        ["src/Ecr.Infrastructure/Persistence/BindingMonthStore.cs"] = (Use.Approval, 2, "Which numbers a changed binding alters: an approval that holds its bindings is left out. For the mark of submitted sheets: whether the methodology fills another column."),
        ["src/Ecr.Infrastructure/Persistence/CalculationBindingStore.cs"] = (Use.Definition, 16, "Editor of the bindings, the overview of a methodology, what a methodology change touches, and the units of the columns an output fills, for the sheets a run calculates; an approved sheet is not calculated and keeps its number."),
        ["src/Ecr.Infrastructure/Persistence/CalculationIssueStore.cs"] = (Use.Result, 3, "Issues of tables nobody binds; an approved month keeps its own."),
        ["src/Ecr.Infrastructure/Persistence/CalculationRowStatusStore.cs"] = (Use.Result, 6, "Row statuses of bound methodologies; an approved month keeps its own."),
        ["src/Ecr.Infrastructure/Persistence/Configurations/SecurityWorkflowConfiguration.cs"] = (Use.Approval, 1, "The constraint: only an approved sheet holds content."),
        ["src/Ecr.Infrastructure/Persistence/DataLineageReader.cs"] = (Use.Definition, 2, "Where the data of a methodology comes from."),
        ["src/Ecr.Infrastructure/Persistence/DirectSourceProjectCheck.cs"] = (Use.Result, 6, "Which sources the results of a document use: present bindings, and those of the approvals that are not present any more."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] = (Use.Result, 7, "Compares the bindings of two versions and names those that are missing in the new one; the check whether an approved month shows a result in a column (ListHiddenValuesAsync) asks what the approval holds, then the present ones."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs"] = (Use.Definition, 1, "P61: which computed columns a methodology fills now, to empty the others in open months; an approved month keeps its numbers (Held), whatever is bound."),
        ["src/Ecr.Infrastructure/Persistence/OutdatedYearResults.cs"] = (Use.Definition, 4, "Which columns of an approved first month belong to a methodology now: the entry asks for a reopening, after which the binding of today is the one used. It shows no result."),
        ["src/Ecr.Infrastructure/Persistence/LateRowYearResults.cs"] = (Use.Definition, 8, "Which columns a row added after the approval has no result in: the approval does not cover the row, so the binding of today is the one it would be calculated by. It shows no result."),
        ["src/Ecr.Infrastructure/Persistence/LateRowReader.cs"] = (Use.Approval, 3, "The row mark of the approval, found first (live or archived year) and then compared; it reads no bindings."),
        ["src/Ecr.Infrastructure/Persistence/ColumnsWithoutSource.cs"] = (Use.Definition, 1, "Computed columns of a version without any source: the nightly check and the publication; shows no number."),
        ["src/Ecr.Infrastructure/Persistence/MappingPreviewStore.cs"] = (Use.Definition, 1, "Which columns a mapping may not target."),
        ["src/Ecr.Infrastructure/Persistence/MatchRuleEntryUsage.cs"] = (Use.Definition, 3, "Whether a rule of today, of an approved month or of an archived one names an entry, before it is deleted for good; no result is read."),
        ["src/Ecr.Infrastructure/Persistence/MethodologyStore.cs"] = (Use.Definition, 6, "Lists for a template, a methodology or a run; results go through GetResultBindingsAsync."),
        ["src/Ecr.Infrastructure/Persistence/RegistryDeletionStore.cs"] = (Use.Definition, 1, "Is a registry named in a binding."),
        ["src/Ecr.Infrastructure/Persistence/RegistryFieldReaderStore.cs"] = (Use.Definition, 2, "Who uses a registry field: the permit columns a binding puts on a sheet, and which methodologies a template version has; no result is read or shown."),
        ["src/Ecr.Infrastructure/Persistence/RegistryUseCompletionBackfill.Bound.cs"] = (Use.Definition, 1, "Which methodologies a template version uses, to record the registries they read."),
        ["src/Ecr.Infrastructure/Persistence/RegistryUseStore.cs"] = (Use.Definition, 1, "Lookup columns the importers of a library are bound to, to record the registries they read."),
        ["src/Ecr.Infrastructure/Persistence/ScriptRuntimeStore.cs"] = (Use.Planning, 2, "Tables of the methodologies a script reads, for all and for each of them."),
        ["src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql"] = (Use.Result, 13, "The archive of a month copies its bindings; the restore writes the sets of approved sheets."),
        ["src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql"] = (Use.Result, 35, "Report views: 21 are the row mark of the approval (late rows, no bindings), 12 ask whether a binding has a condition, the last two are the lists of methodologies and outputs; the numbers go through v_ResultBinding with the set of the approval."),
        ["src/Ecr.Infrastructure/Persistence/Sql/18-document-issue-counts.sql"] = (Use.Approval, 9, "The number of issues in the list: the row mark of the approvals of the first month, read once, and the parts of LateRowYearResults and OutdatedYearResults that ask for it; it shows no result."),
        ["src/Ecr.Infrastructure/Persistence/Sql/12-archive-tables.sql"] = (Use.Result, 12, "Bindings in effect per month, and what an approved month shows in a column of the whole year; a column newer than the approval goes by the next approval that knows it, or by the present bindings."),
        ["src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.cs"] = (Use.Approval, 1, "The row mark of the approvals of the first month, to find the rows added after it that an old total counted; reads no bindings."),
        ["src/Ecr.Infrastructure/Persistence/SheetMonthApprovals.cs"] = (Use.Approval, 1, "Reads the row mark for the rule of late rows; no bindings."),
        ["src/Ecr.Infrastructure/Persistence/SubmissionMonthMarks.cs"] = (Use.Planning, 1, "Whether a methodology writes to a sheet that is not submitted yet, to say before the submission that nobody calculated it; no result is shown."),
        ["src/Ecr.Infrastructure/Persistence/TemplateConnectionStore.cs"] = (Use.Definition, 4, "Which result columns of a version nobody fills and what earlier versions had: decides about new bindings of the version, never about a number; an approved month keeps its own."),
        ["src/Ecr.Infrastructure/Persistence/TemplatePackageDraftWriter.cs"] = (Use.Definition, 1, "Import of a template."),
        ["src/Ecr.Infrastructure/Persistence/TemplatePackageReader.cs"] = (Use.Definition, 1, "Export of a template."),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionDiscardStore.cs"] = (Use.Definition, 1, "Deletes a version nobody uses."),
        ["src/Ecr.Infrastructure/Persistence/RowMonthFillDoubts.cs"] = (Use.Definition, 1, "Whether a methodology gives results in a table; reads no result."),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionStore.cs"] = (Use.Definition, 2, "Copies a version."),
        ["src/Ecr.Infrastructure/Persistence/VersionSourceReader.cs"] = (Use.Definition, 1, "Converts a methodology to a script."),
        ["src/Ecr.Infrastructure/Persistence/WhereUsedStore.cs"] = (Use.Definition, 1, "Where a methodology is used."),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_place_that_reads_bindings_is_reviewed()
    {
        var found = Places();

        var wrong = found.Keys.Union(Reviewed.Keys)
            .Where(file => found.GetValueOrDefault(file) != (Reviewed.TryGetValue(file, out var known) ? known.Places : 0))
            .Order(StringComparer.Ordinal)
            .Select(file => $"{file}: {found.GetValueOrDefault(file)} place(s), reviewed "
                            + (Reviewed.TryGetValue(file, out var known) ? $"{known.Places} as {known.Use}" : "none"))
            .ToList();

        Assert.True(
            wrong.Count == 0,
            "Does the place show or store a result of an approved month? Then it asks the approval first. Decide, then correct the list:\n"
            + string.Join('\n', wrong));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("var x = db.CalculationBindings.Where(b => b.IsActive);", 1)]
    [InlineData("  // db.CalculationBindings", 0)]
    [InlineData("  JOIN cfg.CalculationBinding AS b ON b.Id = i.BindingId", 1)]
    [InlineData("  -- FROM cfg.CalculationBinding", 0)]
    [InlineData("  JOIN cfg.ApprovedBindingSetItem i ON i.SetId = s.Id", 1)]
    [InlineData("  JOIN cfg.v_YearResultBinding AS h ON h.DocumentId = d.Id", 1)]
    [InlineData("  var ids = await methodologies.GetMethodologyIdsBoundToTablesAsync(tables, ct);", 1)]
    [InlineData("  : methodologies.GetColumnBindingsOfTableAsync(tableDefId, ct);", 1)]
    [InlineData("EntityType: \"cfg.CalculationBinding\",", 0)]
    public void The_search_sees_code_and_not_comments(string line, int places)
        => Assert.Equal(places, Count(line));

    private static Dictionary<string, int> Places()
    {
        var root = Root();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!(path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".sql", StringComparison.Ordinal))
                || path.Split('/').Any(p => p is "Migrations" or "seed" or "bin" or "obj" or "node_modules"))
            {
                continue;
            }

            var places = Count(File.ReadAllText(file));
            if (places > 0)
            {
                result[path] = places;
            }
        }

        return result;
    }

    private static int Count(string text)
        => text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("--", StringComparison.Ordinal))
            .Sum(l => Read.Count(Tail.Replace(l, string.Empty)));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }

    // No match limit: it is wall-clock time, so a paused thread fails the guard. NonBacktracking is linear without one.
    private static readonly Regex Read = new(
        @"\bdb\.(?:CalculationBindings|ApprovedBindingSets|ApprovedBindingSetItems)\b|\.GetColumnResultBindingsAsync\(|\.GetMethodologyIdsBound\w*Async\(|\.GetColumnBindingsOfTableAsync\(|\b(?:FROM|JOIN|INTO|UPDATE)\s+(?:cfg\.(?:CalculationBinding|ApprovedBindingSet(?:Item)?|v_YearResultBinding)|arc\.(?:v_CalcBindingEff|CalcSnapshotBinding))\b|N'cfg\.CalculationBinding'\)|\bApprovedRowMark\b",
        RegexOptions.NonBacktracking);

    private static readonly Regex Tail = new(
        @"\s(?://|--).*$",
        RegexOptions.NonBacktracking);
}
