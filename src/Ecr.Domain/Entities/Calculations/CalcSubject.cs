using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Суб'єкт розрахунку — розрахунок без документа (DESIGN-pi-composition-methodology §4, людина 09.12 Q4: «окремі сутності:
/// отримали дані з джерела, порахували, записали результати»). Приклад — тип факельного розрахунку FLERT_INT_SG.
/// </summary>
/// <remarks>
/// Прогін (<c>RunCalcSubjectHandler</c>) читає рядки джерела <see cref="DataSourceId"/> запитом <see cref="SourceQuery"/> за
/// межі періоду (<c>@PeriodStart</c>, <c>@PeriodEnd</c>), рахує кожен рядок версією методології <see cref="MethodologyId"/>,
/// чинною на дату рядка (<see cref="DateColumn"/>), і пише <c>calc.CalculationResult</c> з <c>CalcSubjectId</c> і без
/// <c>DocumentId</c>.
/// </remarks>
public sealed class CalcSubject : Entity<int>
{
    /// <summary>Найдовший код.</summary>
    public const int MaxCodeLength = 64;

    /// <summary>Найдовша назва.</summary>
    public const int MaxNameLength = 200;

    /// <summary>Найдовший перелік колонок ключа рядка.</summary>
    public const int MaxRowKeyColumnsLength = 400;

    /// <summary>Найдовше ім'я колонки дати.</summary>
    public const int MaxColumnLength = 128;

    private CalcSubject() { }

    /// <summary>Створює суб'єкт.</summary>
    /// <param name="code">Код (FLERT_INT_SG…), унікальний.</param>
    /// <param name="name">Назва для екрана.</param>
    /// <param name="dataSourceId">Джерело (<c>ext.DataSource</c>).</param>
    /// <param name="sourceQuery">Запит рядків періоду; параметри <c>@PeriodStart</c> (включно) і <c>@PeriodEnd</c> (виключно).</param>
    /// <param name="rowKeyColumns">Колонки ключа рядка через <c>;</c> (EFID; EFID;DataForJoin…).</param>
    /// <param name="dateColumn">Колонка дати рядка для вибору версії; <c>null</c> — кінець періоду.</param>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="grain">Зернистість рядка.</param>
    /// <param name="sourceProjectId">Проєкт для <c>DOCVALUE</c> (HSE400); <c>null</c> — немає.</param>
    public CalcSubject(
        string code,
        string name,
        int dataSourceId,
        string sourceQuery,
        string rowKeyColumns,
        string? dateColumn,
        int methodologyId,
        CalcSubjectGrain grain,
        int? sourceProjectId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceQuery);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKeyColumns);
        if (!Enum.IsDefined(grain))
        {
            throw new ArgumentOutOfRangeException(nameof(grain), grain, "Невідома зернистість.");
        }

        Code = code.Trim();
        Name = name.Trim();
        DataSourceId = dataSourceId;
        SourceQuery = sourceQuery;
        RowKeyColumns = rowKeyColumns.Trim();
        DateColumn = string.IsNullOrWhiteSpace(dateColumn) ? null : dateColumn.Trim();
        MethodologyId = methodologyId;
        Grain = grain;
        SourceProjectId = sourceProjectId;
        IsActive = true;
    }

    /// <summary>Код (FLERT_INT_SG…).</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Назва для екрана.</summary>
    public string Name { get; private set; } = null!;

    /// <summary>Джерело рядків (<c>ext.DataSource</c>).</summary>
    public int DataSourceId { get; private set; }

    /// <summary>Запит рядків періоду (параметри <c>@PeriodStart</c>, <c>@PeriodEnd</c>).</summary>
    public string SourceQuery { get; private set; } = null!;

    /// <summary>Колонки ключа рядка через <c>;</c>; ключ — їхні значення через <c>;</c>.</summary>
    public string RowKeyColumns { get; private set; } = null!;

    /// <summary>Колонка дати рядка (версія методології, <c>registry as of</c>); <c>null</c> — кінець періоду.</summary>
    public string? DateColumn { get; private set; }

    /// <summary>Методологія, версія якої рахує рядок.</summary>
    public int MethodologyId { get; private set; }

    /// <summary>Зернистість рядка.</summary>
    public CalcSubjectGrain Grain { get; private set; }

    /// <summary>Проєкт документів-джерел для <c>DOCVALUE</c>; <c>null</c> — немає.</summary>
    public int? SourceProjectId { get; private set; }

    /// <summary>Вимкнений суб'єкт не рахується й не показується в переліку для запуску.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Колонки ключа рядка.</summary>
    /// <returns>Імена колонок у порядку ключа.</returns>
    public IReadOnlyList<string> KeyColumns()
        => RowKeyColumns.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Зернистість рядка суб'єкта розрахунку.</summary>
public enum CalcSubjectGrain : byte
{
    /// <summary>Подія (EFID).</summary>
    Event = 1,

    /// <summary>Доба.</summary>
    Day = 2,

    /// <summary>Місяць.</summary>
    Month = 3,
}
