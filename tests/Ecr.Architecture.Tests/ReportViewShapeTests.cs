using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// F-9 (RPT-VIEWS-2026-12): форма згенерованих вʼюх <c>rpt.v_*</c> — комірки рядка читає ОДИН apply (<c>pc</c>) з умовною
/// агрегацією по ключу рядка, а не <c>LEFT JOIN doc.CellValue</c> на кожну колонку.
/// </summary>
/// <remarks>
/// ⛔ Форма «приєднання на колонку» (до F-9 — гаряча гілка <c>_vN</c> без маршрутизації місяців) на таблицях Land давала
/// ~200 приєднань у гарячій гілці плюс архівну гілку <c>UNION ALL</c>: запит з фільтром року компілювався 15–150+ с навіть
/// без жодного рядка (оптимізатор доходив до TimeOut, а тривалість залежала від статистики — після перенесення року в архів
/// і повернення набір вʼюх ставав щоразу повільнішим). Повернення цієї форми — регрес продуктивності без жодної помилки.
/// </remarks>
public sealed class ReportViewShapeTests
{
    private const string RptFile = "src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql";

    private static string Procedure(string name)
    {
        var sql = File.ReadAllText(Path.Combine(SourceTree.Root, RptFile.Replace('/', Path.DirectorySeparatorChar)))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = sql.IndexOf($"CREATE OR ALTER PROCEDURE {name}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"Процедуру {name} не знайдено.");
        return sql[start..sql.IndexOf("\nGO", start, StringComparison.Ordinal)];
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F-9")]
    [InlineData("rpt.usp_GenerateTemplateViews")]
    [InlineData("rpt.usp_GenerateStableViews")]
    public void Генератор_не_пише_приєднання_комірки_на_колонку(string procedure)
    {
        var body = Procedure(procedure);

        // Текст вʼюхи, що приєднує doc.CellValue з псевдонімом колонки (c<n>) - форма до F-9.
        Assert.DoesNotMatch(@"LEFT JOIN doc\.CellValue AS '\s*\+\s*@alias", body);
        // Комірки читає apply pc по обох ключах кластерного індексу (AN-163).
        Assert.Contains("FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId)))", body, StringComparison.Ordinal);
        Assert.Contains(") AS pc", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// F-9: гаряча й архівна гілки <c>_vN</c> мають одну форму (той самий текст через <c>rpt.fn_ViewBranchSources</c>), тож
    /// окремого «гарячого» проходу з іншою формою немає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F-9")]
    public void Гаряча_й_архівна_гілки_вʼюхи_версії_будуються_з_одного_тексту()
    {
        var body = Procedure("rpt.usp_GenerateTemplateViews");

        Assert.DoesNotContain("@pcPass", body, StringComparison.Ordinal);
        Assert.Contains("SELECT @pcBody = @body,", body, StringComparison.Ordinal);
        Assert.Contains("rpt.fn_ViewBranchSources(@body, 0)", body, StringComparison.Ordinal);
        Assert.Contains("rpt.fn_ViewBranchSources(@pcBody, 1)", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// A changed view is locked for its readers until the commit, and the views of a template are committed together. So the loop that
    /// builds the texts changes no view: the changes come after it, one after another, with nothing slow between them.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Stable_views_are_changed_only_after_every_text_is_built()
    {
        var body = Procedure("rpt.usp_GenerateStableViews");
        var open = body.IndexOf("OPEN cur_views;", StringComparison.Ordinal);
        var close = body.LastIndexOf("CLOSE cur_views;", StringComparison.Ordinal);
        Assert.True(open >= 0 && close > open, "the loop that builds the texts was not found");
        var loop = body[open..close];
        var after = body[close..];

        Assert.DoesNotContain("EXEC sys.sp_executesql @ddlWrap", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("@Apply = 1", loop, StringComparison.Ordinal);
        Assert.DoesNotContain("INTO rpt.ViewSlot", loop, StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql @ddlWrap", after, StringComparison.Ordinal);
        Assert.Contains("@Apply = 1", after, StringComparison.Ordinal);
    }
}
