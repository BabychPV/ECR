using ClosedXML.Excel;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Єдине читання комірки КНИГИ ІМПОРТУ (чужого файлу): значення таке, як воно лежить у файлі, — без обчислення формул.
/// </summary>
/// <remarks>
/// ⛔ CNT-1 (аудит 2026-12). <c>IXLCell.Value</c> і все, що стоїть на ньому (<c>GetString()</c>, <c>GetDouble()</c>,
/// <c>TryGetValue</c>, <c>DataType</c>), ОБЧИСЛЮЄ формулу, у якої у файлі немає збереженого результату (<c>&lt;f&gt;</c>
/// без <c>&lt;v&gt;</c>), — рушієм ClosedXML, у процесі API, на запит звичайного користувача з правом імпорту. Excel і
/// LibreOffice результат зберігають завжди; без нього книгу пише програма, і така книга може тримати десятки тисяч
/// формул (51 440 у 2.3 МБ — ~4 хв одного аналізу, B23) чи глибокий ланцюжок посилань. Тож тут — лише
/// <c>CachedValue</c> (те саме правило, що <c>ClosedXmlImportGrid.Get</c>); що робити з формулою БЕЗ результату,
/// вирішує викликач (<see cref="IsFormulaWithoutResult"/>), а не мовчазна порожнеча: порожнє значення в імпорті
/// документа означає «стерти».
/// ⚠ Для комірки без формули <c>CachedValue</c> = <c>Value</c> (документація ClosedXML), і <c>Value</c> такої комірки
/// нічого не обчислює; поведінку бібліотеки закріплює <c>ClosedXmlFormulaEvaluationTests</c>.
/// </remarks>
public static class ImportCellReader
{
    /// <summary>Значення комірки з файлу; формула — її збережений результат (порожньо, якщо його немає).</summary>
    /// <param name="cell">Комірка книги імпорту.</param>
    /// <returns>Значення, нічого не обчисливши.</returns>
    public static XLCellValue Value(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return cell.HasFormula ? cell.CachedValue : cell.Value;
    }

    /// <summary>Формула без збереженого результату: прочитати її значення, не обчисливши, неможливо.</summary>
    /// <param name="cell">Комірка книги імпорту.</param>
    /// <returns><c>true</c> — у файлі лише текст формули.</returns>
    /// <remarks>
    /// ⚠ Формула, результат якої — справді порожній рядок, у файлі теж лежить без числа, тож тут вона така сама: файл не
    /// відрізняє «немає результату» від «результат порожній», а обчислювати, щоб дізнатися, — саме те, чого не можна.
    /// </remarks>
    public static bool IsFormulaWithoutResult(IXLCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);

        return cell.HasFormula && cell.CachedValue.IsBlank;
    }
}
