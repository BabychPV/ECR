using Ecr.Domain.Entities.Configuration;

namespace Ecr.TestKit;

/// <summary>
/// ✎ no-hardcode PR11: розрахункові рядки таблиці «місяці в колонках» — рядки шаблону «лише для читання»
/// (<see cref="MonthColumnCalculatedRows"/>), а не префікс ключа в коді. Фікстури тестів і далі називають їх <c>F_…</c>
/// (синтетичні дані), тож ця допомога позначає такі рядки так, як їх позначає шаблон.
/// </summary>
public static class CalculatedRowFixture
{
    /// <summary>Префікс розрахункових рядків у фікстурах тестів (дані тесту, не продукту).</summary>
    public const string Prefix = "F_";

    /// <summary>Чи ключ фікстури — розрахунковий рядок.</summary>
    /// <param name="rowKey">Ключ рядка.</param>
    public static bool IsCalculatedKey(string rowKey)
        => rowKey is not null && rowKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Позначає рядок фікстури <c>F_…</c> «лише для читання»; решта — без змін.</summary>
    /// <param name="row">Рядок шаблону.</param>
    /// <returns>Той самий рядок.</returns>
    public static RowDef Mark(RowDef row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (IsCalculatedKey(row.RowKeyValue))
        {
            row.SetReadOnly(true);
        }

        return row;
    }
}
