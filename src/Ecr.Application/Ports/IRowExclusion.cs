// src/Ecr.Application/Ports/IRowExclusion.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ R3 row-active-condition F1 (DESIGN §10.2 п.3): ЄДИНЕ джерело відповіді «чи рахується рядок методологією» для всіх
/// споживачів — прогону, обов'язкових входів (D-578), воріт PATCH, подання (422), матриці покриття, нагляду R4.
/// </summary>
/// <remarks>
/// Джерело сьогодні: версія-скрипт — речення <c>rows from … where … active when …</c> скомпільованого скрипта (відсутній
/// <c>active when</c> = «усі рядки», <c>Match.cs</c>); legacy-версія (рушій <c>Formulas</c>) — прапорець контейнера
/// <c>Methodology.RowActivityFilter</c> (D-425). Правило розв'язується раз на (версія шаблону, таблиця, версія методології),
/// перевірка рядка — у пам'яті над уже прочитаними значеннями. ⛔ Ніхто, крім провайдера, не читає <c>RowActivityFilter</c>
/// і не обчислює <c>active when</c> (сторож <c>RowExclusionSingleSourceGuardTests</c>).
/// </remarks>
public interface IRowExclusion
{
    /// <summary>Правила версій методологій для таблиці версії шаблону.</summary>
    /// <param name="templateVersionId">Версія шаблону екземпляра (коди таблиці й колонок скрипта).</param>
    /// <param name="tableDefId">Таблиця цієї версії.</param>
    /// <param name="versions">Версії методологій.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Версія методології → правило; кожна запитана версія є в словнику (без умови — <see cref="RowExclusionRule.None"/>).</returns>
    public Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
        int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct);

    /// <summary>
    /// ✎ R3 F2 (AC-1/AC-6/AC-8): правило ТАБЛИЦІ версії шаблону («Rows excluded when», <c>cfg.TableDef.RowExclusionJson</c>) —
    /// дефолт для legacy-методологій без власного прапорця і джерело обов'язковості статусу; <c>null</c> — правила немає або
    /// його колонки статусу в таблиці немає.
    /// </summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="tableDefId">Таблиця цієї версії.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TableRowExclusionRule?> TableRuleAsync(int templateVersionId, int tableDefId, CancellationToken ct)
        => Task.FromResult<TableRowExclusionRule?>(null);

    /// <summary>
    /// ✎ perf-missing-inputs-panel: наперед для КІЛЬКОХ таблиць (документ, аркуш) — тексти скриптів версій, записи <c>entry()</c>
    /// їхніх речень і прапорці D-425 legacy-версій фіксованою кількістю звернень; подальші <see cref="ForVersionsAsync"/> цих
    /// таблиць беруть їх з пам'яті області, а не читають по таблиці чи версії.
    /// </summary>
    /// <param name="versions">Версії методологій, що перевірятимуться (з методологією й рушієм).</param>
    /// <param name="tableDefIds">Таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task PrefetchAsync(IReadOnlyCollection<RowExclusionVersion> versions, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
        => Task.CompletedTask;
}

/// <summary>
/// ✎ R3 F2: розв'язане правило таблиці (<see cref="Domain.ValueObjects.TableRowExclusion"/>) над Id колонки статусу версії.
/// </summary>
public sealed class TableRowExclusionRule : RowExclusionRule
{
    private readonly int[] _columns;

    /// <summary>Правило над колонкою статусу.</summary>
    /// <param name="rule">Збережене правило.</param>
    /// <param name="statusColumnDefId">Колонка статусу цієї версії.</param>
    public TableRowExclusionRule(Domain.ValueObjects.TableRowExclusion rule, int statusColumnDefId)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Rule = rule;
        StatusColumnDefId = statusColumnDefId;
        _columns = [statusColumnDefId];
    }

    /// <summary>Збережене правило.</summary>
    public Domain.ValueObjects.TableRowExclusion Rule { get; }

    /// <summary>Колонка статусу.</summary>
    public int StatusColumnDefId { get; }

    /// <summary>AC-6: статус обов'язковий у рядку з даними.</summary>
    public bool StatusRequired => Rule.StatusRequired;

    /// <inheritdoc />
    public override bool HasActivity => true;

    /// <inheritdoc />
    public override IReadOnlyList<int> ColumnIds => _columns;

    /// <inheritdoc />
    public override RowExclusionOutcome Classify(Func<int, string?> valueOf)
    {
        ArgumentNullException.ThrowIfNull(valueOf);
        return Rule.ExcludedBecauseEmpty(valueOf(StatusColumnDefId)) switch
        {
            null => RowExclusionOutcome.Included,
            true => RowExclusionOutcome.ExcludedEmpty,
            false => RowExclusionOutcome.ExcludedInactive,
        };
    }
}

/// <summary>Версія методології для <see cref="IRowExclusion"/>.</summary>
/// <param name="MethodologyVersionId">Версія.</param>
/// <param name="MethodologyId">Методологія; <c>0</c> — невідома (legacy-прапорець читається за версією).</param>
/// <param name="Engine">Рушій версії; <c>null</c> — провайдер визначить сам (за збереженим скриптом).</param>
public sealed record RowExclusionVersion(int MethodologyVersionId, int MethodologyId = 0, MethodologyEngine? Engine = null);

/// <summary>Чи рахується рядок методологією.</summary>
public enum RowExclusionOutcome
{
    /// <summary>Рядок рахується (активний і, для скрипта, збігся з <c>where</c>).</summary>
    Included = 0,

    /// <summary>Рядок виключено умовою активності: статус заповнено, але не активний.</summary>
    ExcludedInactive = 1,

    /// <summary>Рядок виключено умовою активності: колонка статусу порожня.</summary>
    ExcludedEmpty = 2,

    /// <summary>Рядок активний, але не збігся з жодним <c>where</c> скрипта («no rule», не неактивність).</summary>
    NotMatched = 3,
}

/// <summary>Розв'язане правило виключення рядків однієї версії методології на одній таблиці.</summary>
public abstract class RowExclusionRule
{
    /// <summary>Умови немає: кожен рядок <see cref="RowExclusionOutcome.Included"/>.</summary>
    public static RowExclusionRule None { get; } = new NoneRule();

    /// <summary>Умова активності діє на цій таблиці (є що перевіряти).</summary>
    public abstract bool HasActivity { get; }

    /// <summary>
    /// Умову заявлено, але на таблиці вона не діє (legacy: прапорець є, колонки статусу в таблиці немає) — для діагностики
    /// прогону (<c>FilterInert</c>).
    /// </summary>
    public virtual bool IsInert => false;

    /// <summary>Колонки (<c>ColumnDefId</c> версії шаблону), значення яких потрібні для <c>Classify</c>.</summary>
    public abstract IReadOnlyList<int> ColumnIds { get; }

    /// <summary>Класифікує рядок за значеннями його колонок.</summary>
    /// <param name="valueOf">Текст значення колонки за <c>ColumnDefId</c> (<c>MethodologyRuleMatcher.Text</c>); <c>null</c> — порожньо.</param>
    public abstract RowExclusionOutcome Classify(Func<int, string?> valueOf);

    /// <summary>
    /// ✎ B27-UX: те саме для рядка з відомим ключем — умова скрипта <c>row.key</c> (службові рядки, напр. <c>S3_9</c>) читає його.
    /// Правила без умов на ключ (legacy, статус таблиці) ключа не потребують — звичайний <see cref="Classify(Func{int, string?})"/>.
    /// </summary>
    /// <param name="valueOf">Текст значення колонки за <c>ColumnDefId</c>; <c>null</c> — порожньо.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    public virtual RowExclusionOutcome ClassifyRow(Func<int, string?> valueOf, string rowKey) => Classify(valueOf);

    /// <summary>
    /// ✎ R3 F1 (Q1 координатора): те саме для рядка, значення якого прочитано БЕЗ дефолтів (обов'язкові входи, PATCH, подання,
    /// нагляд R4): колонка без збереженої комірки отримує дефолт рядка/колонки (C-5, B175 — напр. статус RUNNING) рівно так, як
    /// його підставляє читання зрізу розрахунку (<c>ColumnDefaultSet.Complete</c>). Явна порожнеча (запис є) дефолту не має.
    /// </summary>
    /// <param name="valueOf">Текст збереженого значення колонки; <c>null</c> — порожньо або запису немає.</param>
    /// <param name="rowKey">Ключ рядка (дефолти фіксованого рядка).</param>
    /// <param name="isStored">Чи є запис комірки (зокрема явна порожнеча).</param>
    public RowExclusionOutcome Classify(Func<int, string?> valueOf, string rowKey, Func<int, bool> isStored)
    {
        ArgumentNullException.ThrowIfNull(valueOf);
        ArgumentNullException.ThrowIfNull(isStored);
        return ClassifyRow(WithRowDefaults(valueOf, rowKey, isStored), rowKey ?? string.Empty);
    }

    /// <summary>
    /// ✎ selector-required: рядок, якого правило не вибрало (<see cref="RowExclusionOutcome.NotMatched"/>), виключено ЯВНО умовою
    /// на <c>row.key</c> («за задумом», а не «немає правила») — тим самим обчисленням, що прогін (<c>ScriptRowSelector</c>).
    /// Дефолти незаписаних комірок — як у <c>Classify(valueOf, rowKey, isStored)</c>.
    /// </summary>
    /// <param name="valueOf">Текст збереженого значення колонки; <c>null</c> — порожньо або запису немає.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="isStored">Чи є запис комірки; <c>null</c> — без дефолтів.</param>
    public bool ExcludedByKey(Func<int, string?> valueOf, string rowKey, Func<int, bool>? isStored)
    {
        ArgumentNullException.ThrowIfNull(valueOf);
        return ExcludedByKeyCore(isStored is null ? valueOf : WithRowDefaults(valueOf, rowKey, isStored), rowKey ?? string.Empty);
    }

    /// <summary>Чи рядок виключено умовою на ключ (лише версія-скрипт); типово — ні.</summary>
    /// <param name="valueOf">Текст значення колонки за <c>ColumnDefId</c>.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    protected virtual bool ExcludedByKeyCore(Func<int, string?> valueOf, string rowKey) => false;

    private Func<int, string?> WithRowDefaults(Func<int, string?> valueOf, string? rowKey, Func<int, bool> isStored)
    {
        if (_defaults is null || _defaults.IsEmpty)
        {
            return valueOf;
        }

        var rowDefaults = _defaults.OfRow(_tableDefId, rowKey ?? string.Empty);
        return column => valueOf(column) ?? (isStored(column) ? null : DefaultText(rowDefaults, column));
    }

    private Recalculation.ColumnDefaultSet? _defaults;
    private int _tableDefId;

    /// <summary>
    /// ✎ R3 F2 (AC-10): чи може дефолт (C-5/B175) підставитися в незаписану комірку колонок правила — тоді споживачам, що
    /// читають зведені комбінації (матриця покриття), потрібні ознака «записано» і ключі рядків з власними дефолтами.
    /// </summary>
    public bool HasDefaults => _defaults is { IsEmpty: false } d
                               && (d.Of(_tableDefId).Any(x => ColumnIds.Contains(x.ColumnDefId)) || d.RowKeysOf(_tableDefId).Count > 0);

    /// <summary>✎ R3 F2 (AC-10): ключі фіксованих рядків таблиці з власними дефолтами (B175); решта рядків — дефолти колонок.</summary>
    public IReadOnlyCollection<string> DefaultedRowKeys => _defaults?.RowKeysOf(_tableDefId) ?? [];

    /// <summary>Провайдер прикріплює дефолти версії шаблону до правила таблиці (до кешування правила).</summary>
    internal RowExclusionRule WithDefaults(Recalculation.ColumnDefaultSet defaults, int tableDefId)
    {
        if (ReferenceEquals(this, None))
        {
            return this;
        }

        _defaults = defaults;
        _tableDefId = tableDefId;
        return this;
    }

    private static string? DefaultText(IReadOnlyList<(int ColumnDefId, Domain.ValueObjects.CellValueData Value)> defaults, int column)
    {
        foreach (var (columnDefId, value) in defaults)
        {
            if (columnDefId == column)
            {
                return Domain.Entities.Calculations.MethodologyRuleMatcher.Text(value);
            }
        }

        return null;
    }
    /// <summary>Рядок виключено умовою активності (неактивний або порожній статус).</summary>
    /// <param name="outcome">Результат <c>Classify</c>.</param>
    public static bool IsExcluded(RowExclusionOutcome outcome)
        => outcome is RowExclusionOutcome.ExcludedInactive or RowExclusionOutcome.ExcludedEmpty;

    private sealed class NoneRule : RowExclusionRule
    {
        public override bool HasActivity => false;

        public override IReadOnlyList<int> ColumnIds => [];

        public override RowExclusionOutcome Classify(Func<int, string?> valueOf) => RowExclusionOutcome.Included;
    }
}
