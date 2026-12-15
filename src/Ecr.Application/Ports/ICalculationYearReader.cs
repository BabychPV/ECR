// src/Ecr.Application/Ports/ICalculationYearReader.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Сирі факти для огляду «Calculation results — усі місяці року» (CALC-RESULTS.md §3): числа актуальних прогонів
/// і розраховані комірки формул шаблону за кілька періодів документа одним набором запитів.
/// </summary>
/// <remarks>
/// ⛔ Набір запитів на ДОКУМЕНТ × РІК (або документ × рік × таблицю), а не на місяць і не на рядок.
/// Вибір актуального прогону — те саме правило, що й у <see cref="ICalculationResultStore.ReadCurrentAsync"/>
/// (власний документний прогін періоду має перевагу над проєктним), застосоване до кожного періоду окремо.
/// <para>
/// ✎ project-window §10.4 (P6): періоди, перенесені в архів (<c>itg.ArchiveRun</c>), читають рядки, підписи й комірки
/// формул з <c>arc.*</c>, а періоди з маркером знімка (<c>arc.CalcSnapshotPeriod</c>) — прогони й числа знімка (до P6 —
/// лише гаряча схема: огляд архівного року був без підписів рядків і без формул шаблону).
/// </para>
/// </remarks>
public interface ICalculationYearReader
{
    /// <summary>Читає факти року.</summary>
    /// <exception cref="Errors.BusinessRuleException">
    /// <c>ECR-CALC-0422</c>: чисел понад стелю — показати їх частково означало б показати хибні суми.
    /// </exception>
    public Task<CalculationYearFacts> ReadYearAsync(CalculationYearReadRequest request, CancellationToken ct);

    /// <summary>Рядки екземплярів таблиць (ключ, порядок) — господарі чисел до D-401 у режимі однієї таблиці.</summary>
    /// <param name="periodKeys">Періоди (відсікання партицій).</param>
    /// <param name="tableInstanceIds">Екземпляри.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<YearRow>> ReadRowsAsync(
        IReadOnlyList<int> periodKeys, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct);

    /// <summary>
    /// Екземпляри таблиць документа за всі <paramref name="periodKeys"/> одним запитом — те саме, що
    /// <see cref="IRowStore.GetTableInstancesAsync"/> по кожному періоду (включно з архівним фолбеком F-13 для періоду
    /// без гарячих екземплярів), у порядку періодів, усередині — оригінали перед копіями аркушів, далі за Id.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди (відсікання партицій).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<TableInstanceRef>> ReadTableInstancesAsync(
        long documentId, IReadOnlyList<int> periodKeys, CancellationToken ct);
}

/// <summary>Що читати.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKeys">Періоди року (місяці), для відсікання партицій.</param>
/// <param name="TableInstanceIds">
/// Екземпляри таблиць, з яких читаються рядки, підписи й комірки формул; у режимі <paramref name="SliceResults"/> — ще
/// й числа методологій (плюс числа без екземпляра, до D-401).
/// </param>
/// <param name="LabelColumnIds">Колонки підпису динамічного рядка (назва, код); порожньо — підписи не читаються.</param>
/// <param name="IncludeRows">Чи читати рядки екземплярів (порядок обладнання, господарі чисел до D-401).</param>
/// <param name="SliceResults">Числа методологій — лише екземплярів <paramref name="TableInstanceIds"/> (і без екземпляра).</param>
/// <param name="Aggregate">
/// Лише наявність числа в місяці, без значень (зведення): SQL групує числа й комірки формул до виходу з маскою місяців
/// замість тисяч рядків на кожен місяць; <c>Value</c> у фактах тоді = 0 і в відповідь не йде.
/// </param>
public sealed record CalculationYearReadRequest(
    long DocumentId,
    IReadOnlyList<int> PeriodKeys,
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<int> LabelColumnIds,
    bool IncludeRows,
    bool SliceResults,
    bool Aggregate);

/// <summary>Факти року.</summary>
/// <param name="Runs">Актуальний прогін кожного періоду, що має числа документа (власний документний або проєктний).</param>
/// <param name="ResultKeys">
/// Ключі чисел методологій УСЬОГО документа (без значень і рядків): для стану прогону місяця вузькому читачу — він не
/// залежить від того, яку таблицю читає запит.
/// </param>
/// <param name="Results">Числа методологій актуальних прогонів (лише виходи, без проміжних).</param>
/// <param name="FormulaCells">Розраховані комірки формул шаблону (<c>IsCalculated = 1</c>, числові).</param>
/// <param name="Rows">Рядки екземплярів таблиць (ключ, визначення, порядок).</param>
/// <param name="LabelCells">Значення колонок-підписів рядків.</param>
/// <param name="Entries">Записи довідників, на які посилаються речовини й підписи.</param>
/// <param name="Versions">Версії методологій, що дали числа.</param>
public sealed record CalculationYearFacts(
    IReadOnlyList<YearRun> Runs,
    IReadOnlyList<YearResultKey> ResultKeys,
    IReadOnlyList<YearResult> Results,
    IReadOnlyList<YearFormulaCell> FormulaCells,
    IReadOnlyList<YearRow> Rows,
    IReadOnlyList<YearLabelCell> LabelCells,
    IReadOnlyList<YearEntry> Entries,
    IReadOnlyList<YearMethodologyVersion> Versions)
{
    /// <summary>Порожні факти.</summary>
    public static CalculationYearFacts Empty { get; } = new([], [], [], [], [], [], [], []);

    /// <summary>
    /// Лише зведення (<see cref="CalculationYearReadRequest.Aggregate"/>): виходи методологій з екземпляром — один рядок
    /// на вихід із маскою місяців (біт 0 — січень), у порядку, у якому їх розгортало б читання по місяцях; значення 0.
    /// <see cref="Results"/> тоді несе лише числа без екземпляра (до D-401).
    /// </summary>
    /// <remarks>
    /// CRY04: розгортання маски в рядок на місяць (240 тис. фактів на синтетиці) і прохід будівника по них займали до
    /// секунди; будівник розгортає маску сам, не створюючи фактів.
    /// </remarks>
    public IReadOnlyList<YearResultMonths> ResultMonths { get; init; } = [];

    /// <summary>
    /// Лише зведення: комірки формул — один рядок на (таблиця, рядок, колонка) з маскою місяців, значення 0.
    /// <see cref="FormulaCells"/> тоді порожній.
    /// </summary>
    public IReadOnlyList<YearFormulaCellMonths> FormulaCellMonths { get; init; } = [];
}

/// <summary>Вихід методології зведення з маскою місяців (біт <c>m − 1</c> — місяць <c>m</c>).</summary>
/// <param name="Months">Маска місяців.</param>
/// <param name="MethodologyVersionId">Версія методології.</param>
/// <param name="TableInstanceId">Екземпляр-представник таблиці; <c>-1</c> — екземпляр поза переліком запиту.</param>
/// <param name="SourceRowKey">Ключ рядка.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="SubstanceEntryId">Речовина.</param>
/// <param name="UnitId">Одиниця.</param>
public sealed record YearResultMonths(
    int Months, int MethodologyVersionId, long TableInstanceId, string? SourceRowKey, string OutputCode, long? SubstanceEntryId, int UnitId);

/// <summary>Комірка формули зведення з маскою місяців.</summary>
/// <param name="Months">Маска місяців.</param>
/// <param name="TableInstanceId">Екземпляр-представник таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnDefId">Колонка.</param>
public sealed record YearFormulaCellMonths(int Months, long TableInstanceId, string RowKey, int ColumnDefId);

/// <summary>Актуальний прогін періоду.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="RunId">Прогін.</param>
/// <param name="FinishedAt">Коли завершився (UTC).</param>
public sealed record YearRun(int PeriodKey, long RunId, DateTime? FinishedAt);

/// <summary>Ключ чисел методології (період, екземпляр, версія, вихід) — те, від чого залежить звуження доступу.</summary>
public sealed record YearResultKey(int PeriodKey, long? TableInstanceId, int MethodologyVersionId, string OutputCode);

/// <summary>Число методології.</summary>
public sealed record YearResult(
    int PeriodKey,
    int MethodologyVersionId,
    long? TableInstanceId,
    string? SourceRowKey,
    string OutputCode,
    long? SubstanceEntryId,
    int UnitId,
    decimal Value);

/// <summary>Розрахована комірка формули шаблону.</summary>
public sealed record YearFormulaCell(int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, decimal Value);

/// <summary>Рядок екземпляра таблиці.</summary>
public sealed record YearRow(long TableInstanceId, string RowKey, int? RowDefId, int Ordinal);

/// <summary>Значення колонки-підпису рядка.</summary>
public sealed record YearLabelCell(
    int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, string? Text, long? EntryId, decimal? Number);

/// <summary>Запис довідника.</summary>
public sealed record YearEntry(long Id, string Code, LocalizedText DisplayL10n);

/// <summary>Версія методології.</summary>
public sealed record YearMethodologyVersion(
    int MethodologyVersionId, int MethodologyId, string MethodologyCode, LocalizedText NameL10n, string Version);
