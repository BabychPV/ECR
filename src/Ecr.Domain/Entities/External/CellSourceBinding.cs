// src/Ecr.Domain/Entities/External/CellSourceBinding.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.External;

/// <summary>
/// Прив'язка комірки місячної колонки шаблону до тега PI з власним вікном (<c>ext.CellSourceBinding</c>, <c>D-603</c>).
/// </summary>
/// <remarks>
/// ⚠ Рівень шаблону: (таблиця, колонка, рядок) — адреса комірки в КОЖНОМУ документі шаблону; значення документа лежить
/// окремо (<see cref="CellSourceValue"/>). Тег збирає наявний <see cref="EntityFieldMap"/> (якір збору,
/// <see cref="EntityFieldMapId"/>); один тег живить M1..M12 рядка — кожен місяць своєю прив'язкою зі своїм вікном.
///
/// ⚠ Вікно зберігається розгорнутим (вид, зсув місяця, день, година початку й кінця), а читається одним
/// <see cref="Window"/> — тим самим <see cref="CellWindowSpec"/>, за яким рахує <c>CellWindowRule.Resolve</c>. Календарний
/// місяць пишеться значеннями <see cref="CellWindowSpec.CalendarMonth"/>, тож розгорнуті поля завжди осмислені.
///
/// ⛔ Прив'язка не видаляється — деактивується (<see cref="Deactivate"/>): на неї посилаються значення
/// (<c>ext.CellSourceValue</c>) і позначки ручного значення (<c>doc.CellFormulaOverride.BindingId</c>). Унікальність
/// «одна чинна прив'язка на комірку» — серед активних (фільтрований індекс).
/// </remarks>
public sealed class CellSourceBinding : Entity<int>
{
    /// <summary>Довжина ключа рядка — як <c>doc.TableRow.RowKey</c>.</summary>
    public const int MaxRowKeyLength = 100;

    private CellSourceBinding() { }

    /// <summary>Нова прив'язка комірки.</summary>
    /// <param name="entityFieldMapId">Мапінг, що збирає тег (<c>ext.EntityFieldMap</c>).</param>
    /// <param name="tableDefId">Таблиця шаблону.</param>
    /// <param name="columnDefId">Місячна колонка таблиці.</param>
    /// <param name="rowKey">Ключ рядка шаблону.</param>
    /// <param name="aggregation">Згортка точок вікна.</param>
    /// <param name="isStep">Ряд ступінчастий (впливає лише на згортки за часом).</param>
    /// <param name="window">Вікно комірки (уже перевірене <see cref="CellWindowSpec"/>).</param>
    /// <param name="allowManualOverride">Чи можна замінити значення PI ручним (<c>D-603</c>, відповідь 3 — так).</param>
    /// <param name="createdByUserId">Хто прив'язав.</param>
    /// <param name="createdAt">Коли (UTC).</param>
    /// <returns>Активна прив'язка.</returns>
    public static CellSourceBinding Create(
        int entityFieldMapId,
        int tableDefId,
        int columnDefId,
        string rowKey,
        AggregationKind aggregation,
        bool isStep,
        CellWindowSpec window,
        bool allowManualOverride,
        int createdByUserId,
        DateTime createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rowKey.Length, MaxRowKeyLength, nameof(rowKey));
        ArgumentNullException.ThrowIfNull(window);

        var binding = new CellSourceBinding
        {
            EntityFieldMapId = entityFieldMapId,
            TableDefId = tableDefId,
            ColumnDefId = columnDefId,
            RowKey = rowKey,
            Aggregation = aggregation,
            IsStep = isStep,
            AllowManualOverride = allowManualOverride,
            IsActive = true,
            CreatedByUserId = createdByUserId,
            CreatedAt = createdAt,
            ModifiedAt = createdAt,
        };
        binding.ApplyWindow(window);
        return binding;
    }

    /// <summary>Мапінг, що збирає тег (якір збору).</summary>
    public int EntityFieldMapId { get; private set; }

    /// <summary>Таблиця шаблону.</summary>
    public int TableDefId { get; private set; }

    /// <summary>Місячна колонка.</summary>
    public int ColumnDefId { get; private set; }

    /// <summary>Ключ рядка шаблону.</summary>
    public string RowKey { get; private set; } = null!;

    /// <summary>Згортка точок вікна.</summary>
    public AggregationKind Aggregation { get; private set; }

    /// <summary>Ряд ступінчастий.</summary>
    public bool IsStep { get; private set; }

    /// <summary>Вид вікна.</summary>
    public CellWindowKind WindowKind { get; private set; }

    /// <summary>Зсув місяця початку від місяця колонки.</summary>
    public short StartMonthOffset { get; private set; }

    /// <summary>День початку (0 — останній день місяця; −k — за k днів до останнього).</summary>
    public short StartDay { get; private set; }

    /// <summary>Година початку.</summary>
    public byte StartHour { get; private set; }

    /// <summary>Зсув місяця кінця від місяця колонки.</summary>
    public short EndMonthOffset { get; private set; }

    /// <summary>День кінця, виключно (0 — останній день місяця; −k — за k днів до останнього).</summary>
    public short EndDay { get; private set; }

    /// <summary>Година кінця, виключно.</summary>
    public byte EndHour { get; private set; }

    /// <summary>Чи можна замінити значення PI ручним.</summary>
    public bool AllowManualOverride { get; private set; }

    /// <summary>Чи діє прив'язка; <c>false</c> — знята (не видаляється).</summary>
    public bool IsActive { get; private set; }

    /// <summary>Хто прив'язав.</summary>
    public int CreatedByUserId { get; private set; }

    /// <summary>Коли прив'язано (UTC).</summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Остання зміна (UTC).</summary>
    public DateTime ModifiedAt { get; private set; }

    /// <summary>Оптимістичне блокування.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>Вікно комірки — те саме правило, що й у <c>CellWindowRule.Resolve</c>.</summary>
    /// <remarks>
    /// ⚠ Власне вікно перевіряється заново (<see cref="CellWindowSpec.Custom"/>): рядок, змінений в обхід домену, дає
    /// доменну відмову <c>ECR-INT-0422</c>, а не тихо інше вікно.
    /// </remarks>
    public CellWindowSpec Window => WindowKind == CellWindowKind.CalendarMonth
        ? CellWindowSpec.CalendarMonth
        : CellWindowSpec.Custom(StartMonthOffset, StartDay, StartHour, EndMonthOffset, EndDay, EndHour);

    /// <summary>Змінює вікно.</summary>
    /// <param name="window">Нове вікно.</param>
    /// <param name="at">Коли (UTC).</param>
    public void ChangeWindow(CellWindowSpec window, DateTime at)
    {
        ArgumentNullException.ThrowIfNull(window);
        ApplyWindow(window);
        ModifiedAt = at;
    }

    /// <summary>Змінює згортку й форму ряду.</summary>
    /// <param name="aggregation">Згортка.</param>
    /// <param name="isStep">Ряд ступінчастий.</param>
    /// <param name="at">Коли (UTC).</param>
    public void ChangeFold(AggregationKind aggregation, bool isStep, DateTime at)
    {
        Aggregation = aggregation;
        IsStep = isStep;
        ModifiedAt = at;
    }

    /// <summary>Дозволяє чи забороняє ручне значення замість PI.</summary>
    /// <param name="allow">Дозволити.</param>
    /// <param name="at">Коли (UTC).</param>
    public void SetAllowManualOverride(bool allow, DateTime at)
    {
        AllowManualOverride = allow;
        ModifiedAt = at;
    }

    /// <summary>Знімає прив'язку (не видаляє).</summary>
    /// <param name="at">Коли (UTC).</param>
    public void Deactivate(DateTime at)
    {
        IsActive = false;
        ModifiedAt = at;
    }

    private void ApplyWindow(CellWindowSpec window)
    {
        WindowKind = window.Kind;
        StartMonthOffset = (short)window.StartMonthOffset;
        StartDay = (short)window.StartDay;
        StartHour = (byte)window.StartHour;
        EndMonthOffset = (short)window.EndMonthOffset;
        EndDay = (short)window.EndDay;
        EndHour = (byte)window.EndHour;
    }
}
