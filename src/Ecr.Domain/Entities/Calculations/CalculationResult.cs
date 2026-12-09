// src/Ecr.Domain/Entities/Calculations/CalculationResult.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Результат розрахунку. **Не потрапляє в `doc.CellValue`** (ФВ-9.12, D-69):
/// у документ він приходить посиланням через <c>cfg.CalculationBinding</c>.
/// </summary>
/// <remarks>
/// Тип — <c>decimal(34,16)</c>, ніколи <c>float</c> (ФВ-9.11): на мільйонах
/// рядків подвійна точність дає розбіжність, яку неможливо пояснити методологу.
/// </remarks>
public sealed class CalculationResult : Entity<long>
{
    private CalculationResult() { }

    /// <summary>Створює результат.</summary>
    /// <param name="runId">Прогін, що його порахував.</param>
    /// <param name="methodologyVersionId">Версія, що дала число.</param>
    /// <param name="periodKey">Період; він же ключ партиції.</param>
    /// <param name="documentId">Документ, до якого належить результат.</param>
    /// <param name="sourceRowKey">Рядок документа; <c>null</c> — рівень таблиці.</param>
    /// <param name="outputCode">Код виходу методології.</param>
    /// <param name="value">Значення. <c>float</c> заборонений (D-30).</param>
    /// <param name="unitId">Одиниця результату — обов'язкова (ФВ-16.6).</param>
    /// <param name="kind">
    /// Вихід чи проміжне значення (<c>D-175</c>); типове — вихід, як до появи поля.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">Вид поза переліком.</exception>
    public CalculationResult(
        long runId,
        int methodologyVersionId,
        int periodKey,
        long documentId,
        string? sourceRowKey,
        string outputCode,
        decimal value,
        int unitId,
        CalculationResultKind kind = CalculationResultKind.Output)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Невідомий вид результату.");
        }

        Kind = kind;
        CalculationRunId = runId;
        MethodologyVersionId = methodologyVersionId;
        PeriodKey = periodKey;
        DocumentId = documentId;
        SourceRowKey = sourceRowKey;
        OutputCode = outputCode;
        Value = value;
        UnitId = unitId;
    }

    /// <summary>Результат розрахунку-суб'єкта (без документа): прогін <paramref name="runId"/> суб'єкта <paramref name="calcSubjectId"/>.</summary>
    /// <param name="runId">Прогін суб'єкта.</param>
    /// <param name="calcSubjectId">Суб'єкт розрахунку.</param>
    /// <param name="methodologyVersionId">Версія, що дала число.</param>
    /// <param name="periodKey">Період; він же ключ партиції.</param>
    /// <param name="sourceRowKey">Ключ рядка джерела (EFID, EFID;DataForJoin…).</param>
    /// <param name="outputCode">Код виходу методології.</param>
    /// <param name="value">Значення.</param>
    /// <param name="unitId">Одиниця результату.</param>
    /// <param name="kind">Вихід чи проміжне значення.</param>
    /// <returns>Результат без документа.</returns>
    public static CalculationResult ForSubject(
        long runId,
        int calcSubjectId,
        int methodologyVersionId,
        int periodKey,
        string? sourceRowKey,
        string outputCode,
        decimal value,
        int unitId,
        CalculationResultKind kind = CalculationResultKind.Output)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(calcSubjectId);
        var result = new CalculationResult(runId, methodologyVersionId, periodKey, 0, sourceRowKey, outputCode, value, unitId, kind)
        {
            DocumentId = null,
            CalcSubjectId = calcSubjectId,
        };
        return result;
    }

    public long CalculationRunId { get; private set; }

    /// <summary>Версія, що дала число. Без неї результат неможливо пояснити.</summary>
    public int MethodologyVersionId { get; private set; }

    public int PeriodKey { get; private set; }

    /// <summary>Документ результату; <c>null</c> — результат розрахунку-суб'єкта (<see cref="CalcSubjectId"/>).</summary>
    /// <remarks>
    /// ⛔ Рівно один власник (CHECK <c>CK_CRes_Owner</c>): документ АБО суб'єкт розрахунку (DESIGN-pi-composition-methodology
    /// §4, людина 09.12 Q4 «окремі сутності»). Документні читачі фільтрують <c>DocumentId = @doc</c> і рядків суб'єкта не бачать.
    /// </remarks>
    public long? DocumentId { get; private set; }

    /// <summary>Суб'єкт розрахунку (<c>calc.CalcSubject</c>), що дав число; <c>null</c> — результат документа.</summary>
    public int? CalcSubjectId { get; private set; }

    /// <summary>
    /// Рядок документа за КЛЮЧЕМ, а не за <c>Id</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме <c>RowKey</c> (`calc`-частина `Q-027`): він переживає
    /// перестворення рядка і перенесення між періодами, а <c>TableRow.Id</c> —
    /// ні. Результат, що вказує на зниклий <c>Id</c>, неможливо ні пояснити,
    /// ні звірити.
    /// </remarks>
    public string? SourceRowKey { get; private set; }

    public string OutputCode { get; private set; } = null!;
    public decimal Value { get; private set; }
    public int UnitId { get; private set; }
    public long? SubstanceEntryId { get; private set; }

    /// <summary>
    /// Вихід методології чи значення видимої формули (<c>D-175</c>, V-6).
    /// </summary>
    /// <remarks>
    /// ⛔ Зрізи <c>rpt.*</c> беруть лише <see cref="CalculationResultKind.Output"/>:
    /// проміжне значення в зрізі змінило б його <c>ContentHash</c> (D-53). Для
    /// проміжного <see cref="OutputCode"/> — код формули, а не виходу.
    /// </remarks>
    public CalculationResultKind Kind { get; private set; }

    // ⚠ Прапорця IsCurrent тут НЕМАЄ, хоча ФВ-9.11 його називає. Він живе на
    // ПРОГОНІ (`calc.CalculationRun.Status`): інакше «перемикання актуального
    // прогону однією транзакцією» означало б оновити десятки мільйонів рядків,
    // і вимога перетворилася б на блокування партиції на хвилини. Результат
    // актуальний тоді, коли актуальний його прогін.
    /// <summary>Задає речовину результату.</summary>
    /// <param name="substanceEntryId">Запис довідника речовин; <c>null</c> — вихід без речовини.</param>
    public void SetSubstance(long? substanceEntryId) => SubstanceEntryId = substanceEntryId;

    /// <summary>
    /// Екземпляр таблиці документа (<c>doc.TableInstance.Id</c>), що дав число (D-401); 
    /// <c>null</c> — результат, записаний до D-401.
    /// </summary>
    /// <remarks>
    /// ⚠ <see cref="SourceRowKey"/> унікальний лише в межах екземпляра таблиці: без цього поля рядки двох таблиць
    /// документа з однаковим ключем неможливо розрізнити. Без FK: <c>arc.usp_ArchiveYear</c> робить 
    /// <c>TRUNCATE doc.TableInstance</c>, а посилання лишається стабільним (Id зберігається при відновленні).
    /// </remarks>
    public long? TableInstanceId { get; private set; }

    /// <summary>Задає екземпляр таблиці результату (D-401).</summary>
    /// <param name="tableInstanceId">Екземпляр таблиці; <c>null</c> — невідомий.</param>
    public void SetTable(long? tableInstanceId) => TableInstanceId = tableInstanceId;
}
