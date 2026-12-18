using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Documents;

/// <summary>✎ D-603: що саме замінює ручне значення комірки — формулу чи значення PI.</summary>
public enum CellOverrideSourceKind : byte
{
    /// <summary>Формула колонки (<c>D-461</c>); поведінка до <c>D-603</c>.</summary>
    Formula = 0,

    /// <summary>Значення PI за прив'язкою комірки (<c>ext.CellSourceBinding</c>).</summary>
    Pi = 1,
}

/// <summary>
/// ✎ D-461: позначка «ручне значення замість формули» на комірці документа (<c>doc.CellFormulaOverride</c>).
/// </summary>
/// <remarks>
/// ⚠ Саме значення лежить у <see cref="CellValue"/> з <c>IsCalculated = 0</c>; цей рядок робить його
/// ОДНОЗНАЧНИМ (не «колись введене, а потім колонку зробили обчислюваною», а саме свідома заміна формули) і
/// тримає чинну причину для підказки в сітці без читання журналу. Історію «хто/чому/коли» тримає журнал
/// (<c>aud.CellChange.Reason</c>, походження <c>FormulaOverride</c>/<c>FormulaRestored</c>).
///
/// ⛔ Зовнішніх ключів на <c>doc.TableRow</c>/<c>cfg.ColumnDef</c> НЕМАЄ навмисно — той самий прийом, що
/// <see cref="CellStyle"/>: архівація звільняє партиції <c>doc.TableRow</c> через <c>TRUNCATE … WITH (PARTITIONS)</c>,
/// а SQL Server відмовляє в ньому, якщо на таблицю посилається будь-який ключ. Цілісність тримають явні дії:
/// видалення документа, перенос версії, і те, що читачі беруть позначки лише наявних рядків.
///
/// ✎ D-603: єдиний ключ — <c>BindingId</c> → <c>ext.CellSourceBinding</c> (без каскаду): він ПОСИЛАЄТЬСЯ з цієї таблиці,
/// а <c>TRUNCATE … WITH (PARTITIONS)</c> забороняє лише таблицю, на яку посилаються. Прив'язка не видаляється —
/// деактивується, тож ключ не заважає ні архівації, ні розархівації.
/// </remarks>
public sealed class CellFormulaOverride
{
    /// <summary>Найдовша причина — та сама межа, що в причини зміни ключа документа.</summary>
    public const int MaxReasonLength = 1000;

    private CellFormulaOverride() { }

    /// <summary>Нова позначка.</summary>
    public CellFormulaOverride(CellAddress address, long tableInstanceId, string reason, int userId, DateTime at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        PeriodKeyValue = address.PeriodKey.Value;
        TableRowId = address.TableRowId;
        ColumnDefId = address.ColumnDefId;
        TableInstanceId = tableInstanceId;
        Reason = reason;
        SetByUserId = userId;
        SetAt = at;
    }

    /// <summary>✎ D-603: ручне значення замість значення PI прив'язки <paramref name="bindingId"/>.</summary>
    /// <param name="address">Адреса комірки.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="bindingId">Прив'язка комірки (<c>ext.CellSourceBinding</c>).</param>
    /// <param name="reason">Причина (обов'язкова).</param>
    /// <param name="userId">Хто.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <returns>Позначка з видом <see cref="CellOverrideSourceKind.Pi"/>.</returns>
    public static CellFormulaOverride ReplacingPi(
        CellAddress address, long tableInstanceId, int bindingId, string reason, int userId, DateTime at)
        => new(address, tableInstanceId, reason, userId, at)
        {
            SourceKind = CellOverrideSourceKind.Pi,
            BindingId = bindingId,
        };

    /// <summary>Ключ партиції (перший у ключі).</summary>
    public int PeriodKeyValue { get; private set; }

    public long TableRowId { get; private set; }

    public int ColumnDefId { get; private set; }

    /// <summary>Екземпляр таблиці — денормалізовано, щоб зріз читав позначки одним пошуком.</summary>
    public long TableInstanceId { get; private set; }

    /// <summary>Чинна причина (обов'язкова, обрізана).</summary>
    public string Reason { get; private set; } = null!;

    public int SetByUserId { get; private set; }

    public DateTime SetAt { get; private set; }

    /// <summary>✎ D-603: що замінює ручне значення — формулу (типово) чи значення PI.</summary>
    public CellOverrideSourceKind SourceKind { get; private set; }

    /// <summary>✎ D-603: прив'язка комірки, чиє значення PI замінено; лише для <see cref="CellOverrideSourceKind.Pi"/>.</summary>
    public int? BindingId { get; private set; }

    public CellAddress Address => new(new PeriodKey(PeriodKeyValue), TableRowId, ColumnDefId);
}
