using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Every place that looks up a column by its <c>Code</c> is reviewed: the code is not the column. A move may rename a column
/// (<c>cfg.ColumnRename</c>), and the same code may be another column of the other version (F329, F341, F342).
/// </summary>
/// <remarks>
/// Seen: SQL that joins <c>cfg.ColumnDef</c> by the code (.cs and Persistence/Sql), and LINQ over <c>ColumnDefs</c> that does. The number of look-ups in
/// a file counts too, so a new one in a reviewed file is red as well. NOT seen: codes compared in memory after both columns were read, and a column kept by its
/// id only, in a record of another version (that was the second part of F342). No text pattern tells those from the lawful ones.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class ColumnCodeLookupSitesTests
{
    private const string Sql = "src/Ecr.Infrastructure/Persistence/Sql/";
    private const string Persistence = "src/Ecr.Infrastructure/Persistence/";
    private const string Jobs = "src/Ecr.Infrastructure/Jobs/";

    /// <summary>Stops a pattern that never ends. It counts time on the wall, so it leaves room for a machine busy with other tests.</summary>
    private const int MatchTimeout = 120_000;

    /// <summary>File: how many look-ups, and why each is right.</summary>
    private static readonly Dictionary<string, (int Count, string Why)> Reviewed = new(StringComparer.Ordinal)
    {
        // Follow the renames.
        [Jobs + "EmptiedWindowCells.cs"] =
            (3, "follows ColumnRename: walks the moves back, the code only where no pair names the column; the other two take the column the walk has found"),
        [Persistence + "ColumnPathMapper.cs"] =
            (4, "the family look-up itself. MapToVersionAsync goes by codes only: a move is refused while a methodology names a column without a namesake (C1)"),
        [Persistence + "DataLineageReader.cs"] =
            (3, "ReadColumnsAsync: the address is codes, then LineageInDoubtAsync; the other two: inside the tables of the bindings, a script names codes"),
        [Persistence + "DocumentVersionMigrationStore.TypedNumbers.cs"] = (1, "follows ColumnRename: reads the columns under every code a pair names"),
        [Persistence + "PermitHistoryUsage.cs"] = (1, "follows ColumnRename: same codes and renames, step by step"),
        [Persistence + "PermitTaskStore.cs"] = (1, "follows ColumnRenameProject: the code only for a column no rename of the project concerns"),
        [Persistence + "WhereUsedStore.cs"] = (1, "namesakes, then LineageInDoubtAsync adds the renamed ones"),

        // Inside one table: the output of a methodology or the field of a script names a column by its code.
        [Jobs + "MonthColumnReads.cs"] = (1, "inside the table of the binding"),
        [Jobs + "RecalculationJob.Selective.cs"] = (1, "inside the tables of the document"),
        [Jobs + "SourceDocumentChangeHook.cs"] = (1, "inside the table of the result"),
        [Persistence + "AuditReader.ChangedCellMarks.cs"] = (1, "inside the table of the result"),
        [Persistence + "BindingMonthStore.cs"] = (1, "inside the table of the binding"),
        [Persistence + "CalculationBindingStore.cs"] = (1, "names for display, inside the named tables"),
        [Persistence + "PermitBindingService.cs"] = (1, "inside the table of the binding"),

        // Across versions, without the renames, and right so.
        [Persistence + "SharedReadChangesReader.cs"] =
            (3, "by the codes first, then SharedReadChangesReader.Renames follows what a rename of the project names; without either the answer is unknown"),
        [Persistence + "TemplateVersionDiscardStore.cs"] =
            (1, "a draft against the version it was cloned from: no project has moved to it; a mapping without a match stops the discard"),
        [Persistence + "TemplateVersionStore.CellBindings.cs"] =
            (3, "a clone against its source: no project has moved yet; what the draft renames goes along with the move (CellBindingCarry)"),
        [Sql + "05-rpt-views.sql"] =
            (5, "which versions lack a code: only says where to ask, a renamed column is asked about too; name clashes inside one table; rpt.fn_PermitColumnsNow walks the pairs"),
        [Sql + "seed/99-epilogue.sql"] = (2, "repair of permits left on an old version: only the same path, the rest is counted for the runbook"),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Finding", "F342")]
    public void A_new_look_up_of_a_column_by_its_code_needs_a_review()
    {
        var found = SourceTree.Production().Select(f => (f.Path, f.Text))
            .Concat(Directory.EnumerateFiles(Path.Combine(SourceTree.Root, Sql), "*.sql", SearchOption.AllDirectories)
                .Select(p => (Path: Path.GetRelativePath(SourceTree.Root, p).Replace('\\', '/'), Text: File.ReadAllText(p))))
            .Select(f => (f.Path, Count: LookUps(f.Text)))
            .Where(f => f.Count > 0)
            .ToDictionary(f => f.Path, f => f.Count, StringComparer.Ordinal);

        var wrong = found.Keys.Union(Reviewed.Keys)
            .Where(p => found.GetValueOrDefault(p) != Reviewed.GetValueOrDefault(p).Count)
            .Order(StringComparer.Ordinal)
            .Select(p => $"{p}: found {found.GetValueOrDefault(p)}, reviewed {Reviewed.GetValueOrDefault(p).Count}")
            .ToList();

        Assert.True(
            wrong.Count == 0,
            "A column is looked up by its Code. In another version of the template the column may have been renamed, and the same code may be another column. "
            + "Use the family look-up: ColumnPathMapper.LineageAsync / LineageInDoubtAsync (all ids of a column), MappingTargetResolver.MapColumnsAsync (the column of "
            + "a version for a project), EmptiedWindowCells (back along the moves). If the code is right here - one table, or the renames are followed - put the "
            + "number and the reason into ColumnCodeLookupSitesTests.Reviewed:"
            + Environment.NewLine + string.Join(Environment.NewLine, wrong));
    }

    /// <summary>What the pattern sees, and what it leaves alone.</summary>
    [Theory]
    [InlineData("JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code", 1)]
    [InlineData("JOIN [cfg].[ColumnDef] c2 ON c2.TableDefId = t2.Id AND c.Code = c2.Code", 1)]
    [InlineData("JOIN cfg.ColumnDef AS n {ColumnByCode} ON n.TableDefId = t.Id\n AND n.Code = x.OutputCode", 1)]
    [InlineData("JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t.Id AND c2.Code = CASE WHEN o.Id IS NULL THEN c.Code ELSE o.Code END", 1)]
    [InlineData("db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.TableDefId) && codes.Contains(c.Code))", 1)]
    [InlineData("from column in db.ColumnDefs.AsNoTracking() where column.Code == path.Code select column.Id", 1)]
    [InlineData("JOIN cfg.ColumnDef AS c ON c.Id = b.ColumnDefId JOIN cfg.SheetDef AS s ON s.Code = o.Code", 0)]
    [InlineData("SELECT c.Code FROM cfg.ColumnDef AS c WHERE c.Id = @id", 0)]
    [InlineData("from c in db.ColumnDefs join t in db.TableDefs on c.TableDefId equals t.Id where t.Code == code select c.Id", 0)]
    [InlineData("// JOIN cfg.ColumnDef AS c2 ON c2.Code = c.Code", 0)]
    [InlineData("-- JOIN cfg.ColumnDef AS c2 ON c2.Code = c.Code", 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Finding", "F342")]
    public void The_pattern_sees_a_look_up_by_code_and_nothing_else(string code, int expected) => Assert.Equal(expected, LookUps(code));

    private static int LookUps(string text)
    {
        var code = Comment().Replace(text, " ");
        return InSql().Count(code) + InLinq().Count(code);
    }

    [GeneratedRegex(@"/\*.*?\*/|(?<!:)//[^\n]*|--\s[^\n]*", RegexOptions.Singleline, matchTimeoutMilliseconds: MatchTimeout)]
    private static partial Regex Comment();

    /// <summary>The alias of <c>cfg.ColumnDef</c>, then its code against the code of something else, before the next column table or the end of the command.</summary>
    [GeneratedRegex(
        @"\bcfg\]?\.\[?ColumnDef\]?\s+(?:AS\s+)?(\w+)\b(?:(?!\bcfg\]?\.\[?ColumnDef\b)[^;]){0,500}?(?:\b\1\.Code\s*=\s*(?:\w+\.\w*Code\b|CASE\b|ISNULL\b|COALESCE\b)|\b\w+\.\w*Code\s*=\s*\1\.Code\b)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: MatchTimeout)]
    private static partial Regex InSql();

    [GeneratedRegex(
        @"\bColumnDefs\b[^;]{0,200}?\.\w+\(\s*(\w+)\s*=>[^;]{0,250}?(?:Contains\(\1\.Code\)|\b\1\.Code\s*==|==\s*\1\.Code\b)"
        + @"|\b(\w+)\s+in\s+\w+\.ColumnDefs\b[^;]{0,900}?(?:Contains\(\2\.Code\)|\b\2\.Code\s*(?:==|equals\b)|(?:==|equals)\s*\2\.Code\b)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: MatchTimeout)]
    private static partial Regex InLinq();
}
