using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.TestKit;

/// <summary>
/// ✎ no-hardcode PR11: розрахункові рядки таблиці «місяці в колонках» — роль рядка шаблону
/// (<see cref="RowDef.CalculationRole"/>, <see cref="MonthColumnCalculatedRows"/>), а не префікс ключа в коді. Фікстури тестів і
/// далі називають їх <c>F_…</c> (синтетичні дані), тож ця допомога позначає такі рядки так, як їх позначила міграція
/// <c>NH11RowCalculationRole</c> на живих даних (роль + «лише для читання»; ціль <see cref="ZeroesTableTarget"/> — запобіжник).
/// </summary>
public static class CalculatedRowFixture
{
    /// <summary>Префікс розрахункових рядків у фікстурах тестів (дані тесту, не продукту).</summary>
    public const string Prefix = "F_";

    /// <summary>Ціль рядка-запобіжника у фікстурах (дані тесту, як колишнє правило старої системи).</summary>
    public const string ZeroesTableTarget = "MolecularWeight";

    /// <summary>Чи ключ фікстури — розрахунковий рядок.</summary>
    /// <param name="rowKey">Ключ рядка.</param>
    public static bool IsCalculatedKey(string rowKey)
        => rowKey is not null && rowKey.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Позначає рядок фікстури <c>F_…</c> роллю (і «лише для читання»); решта — без змін.</summary>
    /// <param name="row">Рядок шаблону.</param>
    /// <returns>Той самий рядок.</returns>
    public static RowDef Mark(RowDef row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (IsCalculatedKey(row.RowKeyValue))
        {
            row.SetReadOnly(true);
            row.SetCalculationRole(RoleOf(row.RowKeyValue));

            // integ-source-doc-reader-generic: the short formula target is row data, set the way migration SD01 set it on live data.
            row.SetCalculationTarget(TargetOf(row.RowKeyValue));
        }

        return row;
    }

    /// <summary>Роль, яку фікстура дає ключу <c>F_…</c> (для SQL-вставок: <c>(byte)RoleOf(key)</c>).</summary>
    /// <param name="rowKey">Ключ розрахункового рядка фікстури.</param>
    public static RowCalculationRole RoleOf(string rowKey)
        => !IsCalculatedKey(rowKey)
            ? RowCalculationRole.None
            : string.Equals(TargetOf(rowKey), ZeroesTableTarget, StringComparison.OrdinalIgnoreCase)
                ? RowCalculationRole.CalculatedZeroesTable
                : RowCalculationRole.Calculated;

    /// <summary>Short formula target the fixture gives a calculated key <c>F_X</c>: <c>X</c> (test data, as SD01 backfilled it).</summary>
    /// <param name="rowKey">Calculated row key of the fixture.</param>
    public static string? TargetOf(string rowKey)
        => IsCalculatedKey(rowKey) && rowKey.Length > Prefix.Length ? rowKey[Prefix.Length..] : null;
}
