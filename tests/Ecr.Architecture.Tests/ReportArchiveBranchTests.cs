using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R-1 (аудит 2026-11): архівна гілка статичних сирих вʼюх SSRS — ДОСЛІВНА копія гарячої із заміною таблиць
/// <c>doc.*</c> на <c>arc.*</c>, позначкою <c>IsArchived = 1</c> і умовою «екземпляра немає в <c>doc.*</c>».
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

    private const string NotInHot =
        "\n  AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS hot WHERE hot.PeriodKey = ti.PeriodKey AND hot.Id = ti.Id AND am.PeriodKey IS NULL)";

    // fx-archive-return-cut-off: a month that the last completed transfer put into the archive gives nothing from doc.*.
    private const string NotArchived = "\n  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey";

    private static string Sql() => File.ReadAllText(
            Path.Combine(SourceTree.Root, RptFile.Replace('/', Path.DirectorySeparatorChar)))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "R-1")]
    [InlineData("rpt.v_DocumentCells", new[] { "doc.CellValue ", "doc.TableRow ", "doc.TableInstance " }, 2)]
    [InlineData(
        "rpt.v_DocumentCellsByPermit",
        new[] { "doc.CellValue ", "doc.TableRow ", "doc.TableInstance ", "doc.CellPermitPart " })]
    // P5 (project-window §10.4): стан рядка розрахунку - екземпляри й рядки з arc.*, прогони - чинні (знімок періоду).
    [InlineData(
        "rpt.v_CalculationRowStatus",
        new[] { "doc.TableRow ", "doc.TableInstance ", "calc.CalculationRun=>arc.v_CalcRunEff" })]
    public void Архівна_гілка_вʼюхи_дослівно_повторює_гарячу(string view, string[] archivedTables, int parts = 1)
    {
        var sql = Sql();
        var head = $"CREATE OR ALTER VIEW {view}\nAS\n";
        var start = sql.IndexOf(head, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Вʼюху {view} не знайдено.");
        start += head.Length;
        var end = sql.IndexOf("\nGO", start, StringComparison.Ordinal);
        var body = sql[start..end];

        var branches = body.Split("\nUNION ALL\n");
        Assert.Equal(parts * 2, branches.Length);
        for (var part = 0; part < parts; part++)
        {
            var last = part == parts - 1;
            Assert.Equal(last, branches[(part * 2) + 1].EndsWith(';'));
            AssertRepeats(branches[part * 2], last ? branches[(part * 2) + 1][..^1] : branches[(part * 2) + 1], archivedTables);
        }

        if (parts == 2)
        {
            // fx-one-cell-two-numbers: a cell is in exactly one part - the condition of the copies, negated in the first part.
            var copies = Regex.Match(branches[2], @"\nWHERE (?<c>cv\.IsCalculated = 1.*?)\n  AND cv\.IsEmpty = 0", RegexOptions.Singleline).Groups["c"].Value;
            Assert.NotEmpty(copies);
            Assert.Contains($"\nWHERE NOT ({copies})\n  AND cv.IsEmpty = 0", branches[0], StringComparison.Ordinal);
        }
    }

    private static void AssertRepeats(string hot, string archived, string[] archivedTables)
    {
        Assert.Contains("CAST(0 AS bit) AS IsArchived", hot, StringComparison.Ordinal);

        Assert.EndsWith(NotArchived, hot, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey\n", hot, StringComparison.Ordinal);

        var expected = hot[..^NotArchived.Length];
        foreach (var (from, to) in archivedTables.Select(Mapping))
        {
            Assert.Contains(from, hot, StringComparison.Ordinal);
            expected = expected.Replace(from, to, StringComparison.Ordinal);
        }

        // The rule of late rows is told in which table the row lies.
        expected = expected.Replace("CAST(0 AS bit) AS IsArchived", "CAST(1 AS bit) AS IsArchived", StringComparison.Ordinal)
                       .Replace("rpt.fn_LateRow(0, ", "rpt.fn_LateRow(1, ", StringComparison.Ordinal)
                   + NotInHot;

        Assert.Equal(expected, archived);

        // Таблиці, що архівуються, у гарячій гілці — лише з doc.*, в архівній — лише з arc.* (окрім умови «немає в doc.*»).
        var archive = archived[..^NotInHot.Length];
        foreach (var (from, _) in archivedTables.Select(Mapping))
        {
            Assert.DoesNotContain(from, archive, StringComparison.Ordinal);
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
        Assert.Contains(NotInHot.TrimStart('\n'), body, StringComparison.Ordinal);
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
