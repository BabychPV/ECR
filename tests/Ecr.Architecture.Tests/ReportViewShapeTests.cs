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
    /// A changed view is locked for its readers until the commit. So a view is changed only when every text that is committed with it is built:
    /// the changes come one after another, with nothing slow between them, and the commit right after them.
    /// </summary>
    /// <remarks>
    /// F41: committed together are the views of ONE table, not of the template any more, so the changes stand inside the loop over the tables,
    /// behind the part that builds. When a project gets another set of renamed columns (<c>@whole</c>), the template is still changed as a
    /// whole: then they wait for the last table. Not held for a caller with a transaction of its own (nothing in the product is
    /// one): the views changed for it stay locked until it commits, while the next tables are built.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Stable_views_are_changed_only_after_every_text_is_built()
    {
        var body = Procedure("rpt.usp_GenerateStableViews");
        var open = body.IndexOf("OPEN cur_views;", StringComparison.Ordinal);
        var built = body.IndexOf("\nnext_group:", StringComparison.Ordinal);
        var close = body.LastIndexOf("CLOSE cur_views;", StringComparison.Ordinal);
        Assert.True(open >= 0 && built > open && close > built, "the loop, or the end of the part that builds the texts of a table, was not found");
        var builds = body[open..built];
        var changes = body[built..close];

        Assert.Contains("INSERT INTO @change (", builds, StringComparison.Ordinal);
        foreach (var change in new[] { "EXEC sys.sp_executesql @ddlWrap", "@Apply = 1", "INTO rpt.ViewSlot" })
        {
            Assert.DoesNotContain(change, builds, StringComparison.Ordinal);
            Assert.Contains(change, changes, StringComparison.Ordinal);
        }

        // Nothing is built among the changes.
        Assert.DoesNotContain("INSERT INTO @change (", changes, StringComparison.Ordinal);
        Assert.DoesNotContain("@Apply = 0", changes, StringComparison.Ordinal);

        // All together: not before the last table is built. Table by table: committed before the next one is.
        var wait = changes.IndexOf("IF @whole = 1 AND @fetched = 0\n            CONTINUE;", StringComparison.Ordinal);
        Assert.True(wait >= 0 && wait < changes.IndexOf("EXEC sys.sp_executesql @ddlWrap", StringComparison.Ordinal), "the changes of a whole template don't wait");
        var commit = changes.IndexOf("IF @each = 1\n                COMMIT TRANSACTION;", StringComparison.Ordinal);
        Assert.True(commit > changes.LastIndexOf("@Apply = 1", StringComparison.Ordinal), "the changes of a table are not committed right after them");
    }
}
