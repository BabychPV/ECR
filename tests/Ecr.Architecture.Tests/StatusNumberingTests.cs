using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Числа статусів у <c>05-rpt-views.sql</c> відповідають енумам, з яких їх читає код.
/// </summary>
/// <remarks>
/// ⛔ Нумерація <see cref="DocumentStatus"/> (<c>wf.ApprovalState.Status</c>, колонка <c>Status</c>/<c>_Status</c> у
/// сирих вʼюхах: 1 = Submitted, 2 = Approved). Звіт регулятора, що взяв не те число, мовчки віддав би чернетку чи
/// відхилене. Зміна нумерації енума ламає цей тест, доки SQL не збігся.
/// ✎ P-1124-3 (D-NEW): друга нумерація (<c>SnapshotStatus</c>, вʼюха зрізу <c>rpt.v_WaterReport_v1</c>) прибрана разом
/// зі зрізами звітності.
/// </remarks>
public sealed class StatusNumberingTests
{
    private const string RptFile = "src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql";

    private static string Sql() => File.ReadAllText(
        Path.Combine(SourceTree.Root, RptFile.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Нумерація_енумів_статусів_зафіксована()
    {
        Assert.Equal(
            [(0, "Draft"), (1, "Submitted"), (2, "Approved"), (3, "Rejected")],
            Enum.GetValues<DocumentStatus>().OrderBy(v => (byte)v).Select(v => ((int)(byte)v, v.ToString())).ToArray());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Сирі_вʼюхи_віддають_статус_подання_за_нумерацією_DocumentStatus()
    {
        var sql = Sql();
        var legend = $"{(byte)DocumentStatus.Draft} Draft, {(byte)DocumentStatus.Submitted} Submitted, "
                     + $"{(byte)DocumentStatus.Approved} Approved,";

        // Легенда (у коментарі) — у примітці до сирих вʼюх.
        Assert.True(
            System.Text.RegularExpressions.Regex.Count(sql, System.Text.RegularExpressions.Regex.Escape(legend)) >= 1,
            "Легенда 0 Draft, 1 Submitted, 2 Approved має бути у примітці сирих вʼюх.");

        // ⛔ ІМЕНОВАНИЙ ВИНЯТОК (B138, рішення людини 16.11): функція rpt.fn_RecalculatedAfterSubmission — єдине місце файла,
        // де статус подання ПОРІВНЮЄТЬСЯ: позначка «перераховано після подання» стосується лише поданих аркушів
        // (те саме правило, що в картці документа, DocumentStore). Вона не фільтрує рядків вʼюх — дає колонку
        // _RecalculatedAfterSubmission. Її тіло вилучається з перевірки нижче, а саме порівняння фіксується тут числом енума.
        const string head = "CREATE OR ALTER FUNCTION rpt.fn_RecalculatedAfterSubmission ()";
        var start = sql.IndexOf(head, StringComparison.Ordinal);
        Assert.True(start >= 0, "Функцію rpt.fn_RecalculatedAfterSubmission не знайдено.");
        var end = sql.IndexOf("\nGO", start, StringComparison.Ordinal);
        var function = sql[start..end];
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(function, @"a\.Status\b"));
        Assert.Contains($"WHERE a.Status = {(byte)DocumentStatus.Submitted}\n", function.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        sql = sql.Remove(start, end - start);

        // F60 (area-f-late-column): the second and last named exception, rpt.fn_LateColumns - the columns an approval IN FORCE leaves out. It is no filter
        // of rows by status: a number nobody approved must not stand in an approved month.
        const string lateHead = "CREATE OR ALTER FUNCTION rpt.fn_LateColumns ()";
        start = sql.IndexOf(lateHead, StringComparison.Ordinal);
        Assert.True(start >= 0, "rpt.fn_LateColumns is not found.");
        end = sql.IndexOf("\nGO", start, StringComparison.Ordinal);
        Assert.Contains($"WHERE a.Status = {(byte)DocumentStatus.Approved} AND ", sql[start..end], StringComparison.Ordinal);
        sql = sql.Remove(start, end - start);

        // Сирі вʼюхи не фільтрують за статусом: він лише колонка (довга й широка).
        Assert.DoesNotContain("a.Status IN", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("a.Status =", sql, StringComparison.Ordinal);
        // довга, широка (_vN), широка стабільна (RPT-STABLE) і «за дозволом» (j5, rpt.v_DocumentCellsByPermit) вʼюхи:
        // статус - колонка в кожній (довга й «за дозволом» — двома гілками, гарячою й архівною, R-1; текст стабільної
        // збирається з однієї голови, тож у файлі вона одна)
        // area-f-owner-month-once: the two parts of the long view with computed copies of other months are gone, so six.
        // F60 (area-f-late-column): the values the first month leaves out, one more part of the long view and two of the one by permit, so nine.
        // F169: and the results (rpt.v_CalculationResult), so ten.
        Assert.Equal(10, System.Text.RegularExpressions.Regex.Count(sql, @"COALESCE\(a\.Status, 0\)"));
    }
}
