using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R-1 (аудит 2026-11): архівна гілка статичних сирих вʼюх SSRS — ДОСЛІВНА копія гарячої із заміною таблиць
/// <c>doc.*</c> на <c>arc.*</c>, позначкою <c>IsArchived = 1</c> і умовою «місяць лежить в архіві».
/// </summary>
/// <remarks>
/// ⛔ Дві гілки <c>UNION ALL</c> — це той самий текст двічі. Правка лише однієї (нова колонка, інший JOIN) дала б
/// різні дані для живого й заархівованого року без жодної помилки: звіт SSRS мовчки показав би інше. Сторож
/// порівнює гілки посимвольно. Стабільні вʼюхи збирає процедура з однієї голови й одного хвоста — там розбіжності
/// бути не може, їх перевіряє <c>ArchivedYearReportViewsTests</c>.
/// </remarks>
public sealed class ReportArchiveBranchTests
{
    private const string RptFile = "src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql";

    private const string Archived = "\n  AND am.PeriodKey = ti.PeriodKey";

    // fx-archive-return-cut-off: a month that the last completed transfer put into the archive gives nothing from doc.*.
    private const string NotArchived = "\n  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey";

    // F308: a transfer leaves the parts of months that are no periods in doc.*, so the archive part asks for them in both places.
    private const string ArchivedParts = "doc.CellPermitPart=>rpt.fn_ArchivedParts()";

    private static string Sql() => File.ReadAllText(
            Path.Combine(SourceTree.Root, RptFile.Replace('/', Path.DirectorySeparatorChar)))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "R-1")]
    [InlineData("rpt.v_DocumentCells", new[] { "doc.CellValue ", "doc.TableRow ", "doc.TableInstance " })]
    [InlineData(
        "rpt.v_DocumentNumbersByPermit",   // F171: rpt.v_DocumentCellsByPermit is a selection of it
        new[] { "doc.CellValue ", "doc.TableRow ", "doc.TableInstance ", ArchivedParts })]
    // P5 (project-window §10.4): стан рядка розрахунку - екземпляри й рядки з arc.*, прогони - чинні (знімок періоду).
    [InlineData(
        "rpt.v_CalculationRowStatus",
        new[] { "doc.TableRow ", "doc.TableInstance ", "calc.CalculationRun=>arc.v_CalcRunEff" })]
    public void Архівна_гілка_вʼюхи_дослівно_повторює_гарячу(string view, string[] archivedTables)
    {
        var sql = Sql();
        var head = $"CREATE OR ALTER VIEW {view}\nAS\n";
        var start = sql.IndexOf(head, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Вʼюху {view} не знайдено.");
        start += head.Length;
        var end = sql.IndexOf("\nGO", start, StringComparison.Ordinal);
        var body = sql[start..end];

        var branches = body.Split("\nUNION ALL\n");
        // Two parts, live and archived: a cell is in exactly one of them, so nothing is counted twice. F60 (area-f-late-column): whatever follows them
        // starts from the values the first month leaves out (columns added after its approval), and both parts before it leave exactly these out.
        var lateParts = branches[2..];
        Assert.Equal(view switch { "rpt.v_DocumentCells" => 1, "rpt.v_DocumentNumbersByPermit" => 2, _ => 0 }, lateParts.Length);
        Assert.All(lateParts, part => Assert.Matches(@"\nFROM rpt\.fn_LateYear(Cells|Values)\(\) AS ", part));
        if (lateParts.Length > 0)
        {
            Assert.All(branches[..2], part => Assert.Contains("NOT EXISTS (SELECT 1 FROM rpt.fn_LateColumns() AS lc WHERE", part, StringComparison.Ordinal));
        }

        Assert.EndsWith(";", branches[^1], StringComparison.Ordinal);
        branches[^1] = branches[^1][..^1];
        AssertRepeats(branches[0], view == "rpt.v_DocumentNumbersByPermit" ? WithMonthAsKey(branches[1]) : branches[1], archivedTables);
        if (lateParts.Length == 2)
        {
            AssertRepeats(branches[2], branches[3], ["doc.CellValue ", "doc.TableRow ", "doc.TableInstance ", ArchivedParts],
                "JOIN doc.Project            AS p  ON p.Id = mv.ProjectId\n", "\n  AND mv.IsArchived = 0", "\n  AND mv.IsArchived = 1");
        }
    }

    /// <summary>
    /// The one join that is written otherwise: the archive has no unique key of month and Id, so the month of the table is given as a range of itself, with a
    /// comment. The rows are the same; the price of a list of documents is held by RptArchivedPermitCellTests. Read here as the live part writes it.
    /// </summary>
    private static string WithMonthAsKey(string archived)
    {
        const string Range = "ON ti.PeriodKey BETWEEN r.PeriodKey AND r.PeriodKey AND ti.Id";
        const string Comment = "-- The month as a range, the same rows.";
        var from = archived.IndexOf(Comment, StringComparison.Ordinal);
        var join = archived.IndexOf("JOIN arc.TableInstance ", StringComparison.Ordinal);
        Assert.True(from >= 0 && join > from && archived.IndexOf(Range, join, StringComparison.Ordinal) > join, $"Once, with its comment: {Range}");
        Assert.All(archived[from..join].Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.StartsWith("--", line, StringComparison.Ordinal));
        return (archived[..from] + archived[join..]).Replace(Range, "ON ti.PeriodKey = r.PeriodKey AND ti.Id", StringComparison.Ordinal);
    }

    private static void AssertRepeats(string hot, string archived, string[] archivedTables)
        => AssertRepeats(
            hot, archived, archivedTables,
            "LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey\n", NotArchived, Archived);

    /// <param name="hot">The part that reads the live tables.</param>
    /// <param name="archived">The part that reads the archive.</param>
    /// <param name="archivedTables">The tables that move into the archive.</param>
    /// <param name="source">The line of the live part that says where the archived months come from. The late columns bring their own answer (F60).</param>
    /// <param name="notArchived">How the live part ends.</param>
    /// <param name="isArchived">How the archived part ends.</param>
    private static void AssertRepeats(string hot, string archived, string[] archivedTables, string source, string notArchived, string isArchived)
    {
        Assert.Contains("CAST(0 AS bit) AS IsArchived", hot, StringComparison.Ordinal);
        (hot, archived) = WithoutPermitOfRow(hot, archived);

        Assert.EndsWith(notArchived, hot, StringComparison.Ordinal);
        Assert.Contains(source, hot, StringComparison.Ordinal);

        var expected = hot[..^notArchived.Length];
        foreach (var (from, to) in archivedTables.Select(Mapping))
        {
            Assert.Contains(from, hot, StringComparison.Ordinal);
            expected = expected.Replace(from, to, StringComparison.Ordinal);
        }

        // The rule of late rows is told in which table the row lies.
        expected = expected.Replace("CAST(0 AS bit) AS IsArchived", "CAST(1 AS bit) AS IsArchived", StringComparison.Ordinal)
                       .Replace("rpt.fn_LateRow(0, ", "rpt.fn_LateRow(1, ", StringComparison.Ordinal)
                   + isArchived;

        Assert.Equal(expected, archived);

        // Таблиці, що архівуються, у гарячій гілці — лише з doc.*, в архівній — лише з arc.* (де лежить місяць, каже rpt.fn_ArchivedMonths).
        var archive = archived[..^isArchived.Length];
        foreach (var (from, _) in archivedTables.Select(Mapping))
        {
            Assert.DoesNotContain(from, archive, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// F171: the one passage that is not repeated: how the permit written in the row, or in another month of the year, is found. The live tables are searched
    /// by a unique key for each cell; the archive has other keys (12-archive-tables.sql) and may hold a row twice. That both give the same permit is held by
    /// DocumentCellsByPermitViewTests and RptArchivedPermitCellTests, the price by RptPermitCellCostTests and RptArchivedPermitCellTests. Each passage reads its own tables only; both begin at a named comment and end at the same line.
    /// </summary>
    private static (string Hot, string Archived) WithoutPermitOfRow(string hot, string archived)
    {
        const string Searched = "-- The cell of the row itself is asked first";
        const string ByKeys = "-- The same permit in the archive, looked for by the keys";
        if (!hot.Contains(Searched, StringComparison.Ordinal))
        {
            return (hot, archived);
        }

        var (live, livePassage) = Cut(hot, Searched);
        var (stored, storedPassage) = Cut(archived, ByKeys);
        Assert.DoesNotContain("arc.", livePassage, StringComparison.Ordinal);
        Assert.DoesNotContain("doc.", storedPassage, StringComparison.Ordinal);
        return (live, stored);

        static (string Others, string Passage) Cut(string part, string from)
        {
            const string To = " AS BaseId) AS bs\n";
            var start = part.IndexOf(from, StringComparison.Ordinal);
            Assert.True(start >= 0 && part.IndexOf(from, start + 1, StringComparison.Ordinal) < 0, $"Once: {from}");
            var end = part.IndexOf(To, start, StringComparison.Ordinal);
            Assert.True(end > start, $"After it: {To}");
            end += To.Length;
            return (part[..start] + part[end..], part[start..end]);
        }
    }

    /// <summary>
    /// P5 (project-window §10.4, рішення П5): генератори вʼюх (<c>_vN</c> і стабільних) пишуть фрагмент обчислень лише
    /// підстановками <c>{CR}/{RUN}/{BND}</c>; гарячу гілку розгортає <c>rpt.fn_ViewBranchSources(.., 0)</c> у живі
    /// <c>calc.*</c>/<c>cfg.*</c>, архівну — <c>(.., 1)</c> у чинні джерела <c>arc.v_Calc*Eff</c> (знімок періоду).
    /// </summary>
    /// <remarks>
    /// ⛔ Пряме ім'я живої таблиці у фрагменті потрапило б і в архівну гілку: заархівований рік показував би числа за
    /// поточними прив'язками, а не за знімком на момент перенесення.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window §10.4")]
    [InlineData("rpt.usp_GenerateTemplateViews")]
    [InlineData("rpt.usp_GenerateStableViews")]
    public void Генератор_пише_джерела_обчислень_підстановками_і_будує_обидві_гілки(string procedure)
    {
        var sql = Sql();
        var start = sql.IndexOf($"CREATE OR ALTER PROCEDURE {procedure}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Процедуру {procedure} не знайдено.");
        var body = sql[start..sql.IndexOf("\nGO", start, StringComparison.Ordinal)];

        foreach (var live in new[] { "calc.CalculationRun AS", "calc.CalculationResult AS", "cfg.CalculationBinding AS bb", "cfg.CalculationBinding AS b\n" })
        {
            Assert.DoesNotContain(live, body, StringComparison.Ordinal);
        }

        foreach (var token in new[] { "{RUN} AS ru", "{CR} AS cr", "{BND} AS bb", "{BPKbb}" })
        {
            Assert.Contains(token, body, StringComparison.Ordinal);
        }

        Assert.Contains("rpt.fn_ViewBranchSources(", body, StringComparison.Ordinal);
        Assert.Matches(@"rpt\.fn_ViewBranchSources\(@\w+, 0\)", body);
        Assert.Matches(@"rpt\.fn_ViewBranchSources\(@\w+, 1\)", body);
        Assert.Contains("\nUNION ALL\n", body, StringComparison.Ordinal);
        Assert.Contains(Archived.TrimStart('\n'), body, StringComparison.Ordinal);
        Assert.Contains(NotArchived.TrimStart('\n'), body, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN rpt.fn_ArchivedMonths() AS am ON", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window §10.4")]
    public void Архівні_джерела_обчислень_це_чинні_вʼюхи_знімка()
    {
        var sql = Sql();
        var start = sql.IndexOf("CREATE OR ALTER FUNCTION rpt.fn_ViewBranchSources", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = sql[start..sql.IndexOf("\nGO", start, StringComparison.Ordinal)];
        var archive = body[..body.IndexOf("RETURN REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@Text", StringComparison.Ordinal)];
        var hot = body[archive.Length..];

        foreach (var (token, eff, live) in new[]
                 {
                     ("{CR}", "arc.v_CalcResultEff", "calc.CalculationResult"),
                     ("{RUN}", "arc.v_CalcRunEff", "calc.CalculationRun"),
                     ("{BND}", "arc.v_ResultBindingEff", "cfg.v_ResultBinding"),
                 })
        {
            Assert.Contains($"N'{token}', N'{eff}'", archive, StringComparison.Ordinal);
            Assert.Contains($"N'{token}', N'{live}'", hot, StringComparison.Ordinal);
            Assert.DoesNotContain(live, archive, StringComparison.Ordinal);
        }

        Assert.Contains("N'{BPKbb}', N' AND bb.PeriodKey = CASE WHEN bb.SetId = 0 THEN ti.PeriodKey ELSE 0 END'", archive, StringComparison.Ordinal);
        Assert.Contains("N'{BPKb}', N' AND b.PeriodKey = CASE WHEN b.SetId = 0 THEN ti.PeriodKey ELSE 0 END'", archive, StringComparison.Ordinal);
    }

    private static (string From, string To) Mapping(string table)
    {
        var arrow = table.IndexOf("=>", StringComparison.Ordinal);

        return arrow >= 0
            ? (table[..arrow] + " ", table[(arrow + 2)..] + " ")
            : (table, string.Concat("arc.", table.AsSpan("doc.".Length)));
    }
}
