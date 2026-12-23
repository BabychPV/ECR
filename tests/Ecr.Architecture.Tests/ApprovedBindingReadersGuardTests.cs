using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R4: an approved month shows the result it was approved with, so whoever turns a binding into a shown or stored result must ask
/// the approval first. A reader that is forgotten shows another number than the others. Therefore every place that reads the live
/// bindings or the approved sets is listed here with its class; a new one is red until somebody has decided about it.
/// </summary>
/// <remarks>Mutation: add <c>db.CalculationBindings</c> to any other file, or remove a line of the list - red.</remarks>
public sealed partial class ApprovedBindingReadersGuardTests
{
    /// <summary>What a place has to do with an approved month.</summary>
    private enum Use
    {
        /// <summary>Shows, exports, checks or carries over results of a document month: has to ask the approval (part 2 of R4).</summary>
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
        ["src/Ecr.Application/Calculations/CalculatedCellOverlay.cs"] = (Use.Result, 2, "Calculated cells of the grid, of exports and of filters."),
        ["src/Ecr.Application/Calculations/MonthRowResultOverlay.cs"] = (Use.Result, 2, "Results of the month rows of a year table."),
        ["src/Ecr.Application/Calculations/Scripting/ScriptEnvironmentChecker.cs"] = (Use.Definition, 1, "Checks a script against the tables of a version."),
        ["src/Ecr.Application/Documents/CalculationYear/CalculationYearViewBuilder.cs"] = (Use.Result, 2, "Year view of the results."),
        ["src/Ecr.Application/Documents/GetCalculationResultsHandler.cs"] = (Use.Result, 2, "Results panel."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.Workbook.cs"] = (Use.Result, 1, "Which cells of a workbook are results and not input."),
        ["src/Ecr.Application/Documents/RowStatusVisibility.cs"] = (Use.Result, 1, "Whose row status is shown."),
        ["src/Ecr.Calculations/ScriptCalculationModule.cs"] = (Use.Result, 1, "Results of other months and documents, read for a script."),
        ["src/Ecr.Calculations/ScriptRuntime.cs"] = (Use.Result, 1, "Results of another table, read by a script."),
        ["src/Ecr.Domain/Entities/Workflow/ApprovalState.cs"] = (Use.Approval, 3, "The row mark of the approval."),
        ["src/Ecr.Infrastructure/DocumentDependencies/MethodologyRegistryEdges.cs"] = (Use.Definition, 2, "Dependency graph of a version."),
        ["src/Ecr.Infrastructure/Jobs/CalculationConsistencyChecks.cs"] = (Use.Result, 3, "Compares results with bindings; an approved month must not become a finding."),
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = (Use.Definition, 2, "Formula columns of a version without any source."),
        ["src/Ecr.Infrastructure/Jobs/EditAutoRecalculation.cs"] = (Use.Planning, 3, "What an edit has to recalculate; an approved month is not edited."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs"] = (Use.Planning, 2, "Methodologies of a run of some tables."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.cs"] = (Use.Result, 2, "Pairs table and methodology: also what an approved sheet carries over to the next run."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedBindingSetSql.cs"] = (Use.Approval, 11, "The only text that writes the sets; the counts for the health card."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedContentMigrationSql.cs"] = (Use.Approval, 8, "Copies for the way back of the migration."),
        ["src/Ecr.Infrastructure/Persistence/ArchivedCalculationSnapshotStore.cs"] = (Use.Result, 1, "Bindings of an archived month, from the archive's copy."),
        ["src/Ecr.Infrastructure/Persistence/CalculationBindingStore.cs"] = (Use.Definition, 12, "Editor of the bindings and what a methodology change touches."),
        ["src/Ecr.Infrastructure/Persistence/CalculationIssueStore.cs"] = (Use.Result, 1, "Issues of tables nobody binds any more."),
        ["src/Ecr.Infrastructure/Persistence/CalculationRowStatusStore.cs"] = (Use.Result, 2, "Row statuses of bound methodologies."),
        ["src/Ecr.Infrastructure/Persistence/Configurations/SecurityWorkflowConfiguration.cs"] = (Use.Approval, 1, "The constraint: only an approved sheet holds content."),
        ["src/Ecr.Infrastructure/Persistence/DataLineageReader.cs"] = (Use.Definition, 2, "Where the data of a methodology comes from."),
        ["src/Ecr.Infrastructure/Persistence/DirectSourceProjectCheck.cs"] = (Use.Result, 1, "Which sources the results of a document month use."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] = (Use.Definition, 3, "Compares the bindings of two versions."),
        ["src/Ecr.Infrastructure/Persistence/MappingPreviewStore.cs"] = (Use.Definition, 1, "Which columns a mapping may not target."),
        ["src/Ecr.Infrastructure/Persistence/MethodologyStore.cs"] = (Use.Result, 6, "The read behind the result readers; the others are lists for a methodology or a run."),
        ["src/Ecr.Infrastructure/Persistence/RegistryDeletionStore.cs"] = (Use.Definition, 1, "Is a registry named in a binding."),
        ["src/Ecr.Infrastructure/Persistence/RegistryStore.cs"] = (Use.Definition, 1, "Is a registry named in a binding."),
        ["src/Ecr.Infrastructure/Persistence/ScriptRuntimeStore.cs"] = (Use.Planning, 1, "Tables of the methodologies a script reads."),
        ["src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql"] = (Use.Result, 13, "The archive of a month copies its bindings; the restore writes the sets of approved sheets."),
        ["src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql"] = (Use.Result, 11, "Report views; the last two are the lists of methodologies and outputs."),
        ["src/Ecr.Infrastructure/Persistence/Sql/12-archive-tables.sql"] = (Use.Result, 3, "Bindings in effect per month."),
        ["src/Ecr.Infrastructure/Persistence/SheetMonthApprovals.cs"] = (Use.Approval, 1, "Reads the row mark for the rule of late rows; no bindings."),
        ["src/Ecr.Infrastructure/Persistence/TemplatePackageDraftWriter.cs"] = (Use.Definition, 1, "Import of a template."),
        ["src/Ecr.Infrastructure/Persistence/TemplatePackageReader.cs"] = (Use.Definition, 1, "Export of a template."),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionDiscardStore.cs"] = (Use.Definition, 1, "Deletes a version nobody uses."),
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
            .Sum(l => Read().Count(Tail().Replace(l, string.Empty)));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }

    [GeneratedRegex(
        @"\bdb\.(?:CalculationBindings|ApprovedBindingSets|ApprovedBindingSetItems)\b|\.GetColumnResultBindingsAsync\(|\b(?:FROM|JOIN|INTO|UPDATE)\s+(?:cfg\.(?:CalculationBinding|ApprovedBindingSet(?:Item)?)|arc\.(?:v_CalcBindingEff|CalcSnapshotBinding))\b|N'cfg\.CalculationBinding'\)|\bApprovedRowMark\b",
        RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Read();

    [GeneratedRegex(@"\s(?://|--).*$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tail();
}
