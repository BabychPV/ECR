using System.Globalization;
using ClosedXML.Excel;
using Ecr.Adapters.Excel;
using Xunit;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// CNT-1: поведінка ClosedXML 0.105, на якій стоїть безпечне читання книги імпорту (<see cref="ImportCellReader"/>).
/// </summary>
/// <remarks>
/// ⚠ Тест бібліотеки, а не нашого коду: оновлення ClosedXML, що змінить будь-що з цього, має впасти ТУТ, а не тихо
/// повернути обчислення формул чужої книги в процес API.
/// </remarks>
public sealed class ClosedXmlFormulaEvaluationTests
{
    /// <summary>
    /// <c>GetString()</c> формули БЕЗ збереженого результату ОБЧИСЛЮЄ її (5 × 3 = 15 — числа 15 у файлі немає); формула зі
    /// збереженим результатом віддає збережене (7, хоча обчислення дало б 10). <c>CachedValue</c> не обчислює ніколи,
    /// і <c>IsEmpty()</c> теж.
    /// </summary>
    [Fact]
    public void GetString_evaluates_a_formula_without_saved_result_and_CachedValue_never_does()
    {
        using var workbook = Open(Formulas());
        var ws = workbook.Worksheet(1);
        var saved = ws.Cell("B1");
        var unsaved = ws.Cell("B2");

        Assert.True(unsaved.HasFormula);
        Assert.False(unsaved.IsEmpty());
        Assert.True(unsaved.CachedValue.IsBlank);
        Assert.Equal(7d, saved.CachedValue.GetNumber());
        Assert.Equal(7d, ImportCellReader.Value(saved).GetNumber());
        Assert.True(ImportCellReader.Value(unsaved).IsBlank);
        Assert.True(unsaved.CachedValue.IsBlank);

        Assert.Equal("7", saved.GetString());
        Assert.Equal("15", unsaved.GetString());
        Assert.Equal(15d, unsaved.CachedValue.GetNumber());
    }

    /// <summary>
    /// Для комірки БЕЗ формули <c>GetString()</c> — те саме, що <c>Value.ToString(CurrentCulture)</c>, а
    /// <c>TryGetValue&lt;DateTime&gt;</c> — те саме, що <c>XLCellValue.TryConvert</c>: на цьому стоїть рівність читання
    /// звичайної книги до й після переходу <c>ImportDiffBuilder.Read</c> на <see cref="XLCellValue"/>.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("uk-UA")]
    [InlineData("ru-RU")]
    public void Plain_cell_text_is_the_value_text_in_the_current_culture(string cultureName)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            using var workbook = new XLWorkbook();
            var ws = workbook.AddWorksheet("S");
            ws.Cell("A1").Value = 12.5;
            ws.Cell("A2").Value = new DateTime(2024, 4, 1, 13, 5, 0);
            ws.Cell("A3").Value = true;
            ws.Cell("A4").Value = " ТОО Альфа ";
            ws.Cell("A5").Value = 5_000_000_000d;
            ws.Cell("A6").Value = TimeSpan.FromHours(30);

            foreach (var cell in ws.CellsUsed())
            {
                Assert.Equal(cell.GetString(), ImportCellReader.Value(cell).ToString(CultureInfo.CurrentCulture));
                Assert.Equal(cell.TryGetValue(out DateTime a), ImportCellReader.Value(cell).TryConvert(out DateTime b));
                Assert.Equal(a, b);
                Assert.Equal(cell.DataType, ImportCellReader.Value(cell).Type);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static byte[] Formulas() => RawFormulaWorkbook.Create(
        wb =>
        {
            var ws = wb.AddWorksheet("S");
            ws.Cell("A1").Value = 5;
            ws.Cell("B1").Value = "p";
            ws.Cell("B2").Value = "p";
        },
        new Dictionary<string, (string, string?)>
        {
            ["B1"] = ("A1*2", "7"),
            ["B2"] = ("A1*3", null),
        });

    private static XLWorkbook Open(byte[] bytes) => new(new MemoryStream(bytes));
}
