// src/Ecr.Application/Calculations/MethodologyQueryHandlers.cs
using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Перелік методологій із версіями (ФВ-13.2).
/// </summary>
/// <remarks>
/// Три осі версійності не змішуються: версія визначення, вікно дії і версія
/// даних. Останньої тут немає взагалі — вона живе в довідниках.
/// </remarks>
public sealed class ListMethodologiesHandler(
    Ports.IMethodologyDraftStore methodologies,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Право на читання методологій (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Читає перелік.</summary>
    /// <param name="methodologyIds">
    /// Методології, які цікавлять; порожній перелік — УСІ активні (перелік
    /// адміністрування, а не побудова конкретного розрахунку).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Знайдено живим прогоном (не сценарієм — жоден не проходив без
    /// заданих `ids`): порожній `methodologyIds` віддавав ПОРОЖНІЙ перелік
    /// назавжди, а не «всі». Сторінка конфігуратора кличе цей маршрут БЕЗ
    /// параметра, тож щойно заведена через `POST /methodologies` методологія
    /// була недосяжна з переліку — єдиного місця, звідки на неї можна
    /// перейти. Другий шар тієї самої тиші: методологія без ЖОДНОЇ
    /// ОПУБЛІКОВАНОЇ версії відкидалася цілком — тобто щойно заведена, без
    /// версій, зникала так само.
    ///
    /// ⛔ <b>Рядок <c>RD-06</c>: один запит, а не <c>1 + N</c>.</b> Доти тут
    /// стояв <c>ListActiveIdsAsync</c>, а далі <c>FindAsync</c> у ЦИКЛІ по
    /// кожному ідентифікатору — тобто відкриття екрана коштувало стільки
    /// звернень до бази, скільки в корпусі активних методологій. Замінено на
    /// <see cref="Ports.IMethodologyDraftStore.ListWithVersionsAsync"/>: число
    /// звернень тепер не залежить від довжини переліку взагалі.
    ///
    /// ⚠ Другий наслідок тієї ж заміни — <c>AsNoTracking</c>. <c>FindAsync</c>
    /// віддає агрегат ВІДСТЕЖУВАНИМ, і документовано навмисно: через нього
    /// правлять чернетки. Переліку відстеження не потрібне ніколи, а з ним
    /// кожне відкриття екрана складало в <c>ChangeTracker</c> усі методології
    /// корпусу разом з усіма версіями.
    /// </remarks>
    public async Task<IReadOnlyList<MethodologyDto>> HandleAsync(
        IReadOnlyList<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        await Templates.ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var found = await methodologies
            .ListWithVersionsAsync(methodologyIds, ct)
            .ConfigureAwait(false);

        if (methodologyIds.Count == 0)
        {
            // Порожній запит — усі активні, вже впорядковані за кодом.
            return found.Select(Map).ToList();
        }

        // ⚠ Порядок ВІДПОВІДІ — той, у якому методології попросили, а не той,
        // у якому їх віддала база. Клієнт конфігуратора передає ids саме тоді,
        // коли сам знає, у якій послідовності їх показувати, і мовчазне
        // пересортування за кодом переставило б рядки в нього на екрані.
        //
        // ⚠ Дублі в запиті теж зберігаються — рівно як у циклі до цього.
        var byId = new Dictionary<int, Methodology>(found.Count);
        foreach (var methodology in found)
        {
            byId[methodology.Id] = methodology;
        }

        var result = new List<MethodologyDto>(methodologyIds.Count);

        foreach (var id in methodologyIds)
        {
            // Неіснуючий ідентифікатор мовчки пропускається — та сама
            // поведінка, що давав `FindAsync is null → continue`.
            if (byId.TryGetValue(id, out var methodology))
            {
                result.Add(Map(methodology));
            }
        }

        return result;
    }

    /// <summary>Складає DTO методології — код, назва й група з САМОЇ методології, не з версії.</summary>
    private static MethodologyDto Map(Methodology methodology)
    {
        var ordered = methodology.Versions
            .Where(v => v.Status == Domain.Enums.TemplateVersionStatus.Published && v.EffectiveFrom is not null)
            .OrderBy(v => v.EffectiveFrom)
            .ToList();

        var mapped = new List<MethodologyVersionDto>(ordered.Count);

        for (var i = 0; i < ordered.Count; i++)
        {
            // ⚠ EffectiveTo ОБЧИСЛЮЄТЬСЯ, а не зберігається: версія чинна до
            // початку наступної (`calc`-частина `Q-027`). Друге поле в базі
            // дозволяло б задати і дірку між версіями, і накладку, і жодна
            // перевірка при публікації не встигла б за руками, що правлять їх
            // окремо. Клієнту межа потрібна — тож він її отримує обчисленою.
            var next = i + 1 < ordered.Count ? ordered[i + 1].EffectiveFrom : null;

            mapped.Add(new MethodologyVersionDto(
                ordered[i].Id,
                ordered[i].Version,
                ordered[i].Status,
                ordered[i].Level,
                ordered[i].EffectiveFrom!.Value,
                next?.AddDays(-1),
                ordered[i].NumericMode,
                ordered[i].CalendarMode,
                ordered[i].TraceLevel,
                ordered[i].Engine));
        }

        // ⛔ Порожній `mapped` — ЛЕГІТИМНИЙ стан (щойно заведена методологія
        // або та, у якої лише чернетка), а не привід прибрати рядок цілком:
        // без нього нема як перейти з переліку до єдиного місця, де версію
        // можна завести.
        return new MethodologyDto(methodology.Id, methodology.Code, methodology.NameL10n, methodology.Group, mapped);
    }
}

/// <summary>
/// Прогін методології **без запису результату** (ФВ-13.5): подивитися, що
/// вийде, до публікації.
/// </summary>
public sealed class SimulateMethodologyHandler(
    ICalculationModule module,
    IMethodologyStore methodologies,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IPeriodStore periods,
    IEnumerable<ICalculationModule>? modules = null)
{
    /// <summary>
    /// Право на симуляцію — <b>перегляд</b>, не публікація.
    /// </summary>
    /// <remarks>
    /// Симуляція нічого не зберігає, тож вимагати від неї право публікації
    /// означало б зробити недоступною саме ту перевірку, яку роблять ПЕРЕД
    /// публікацією (ФВ-13.5).
    /// </remarks>
    public const string Permission = "Calculation.View";

    /// <summary>Проганяє версію на золотому наборі.</summary>
    /// <param name="methodologyVersionId">Версія, яку проганяємо.</param>
    /// <param name="periodKey">Період, на даних якого проганяємо.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    public async Task<SimulationResultDto> HandleAsync(
        int methodologyVersionId, int periodKey, CancellationToken ct)
    {
        await Templates.ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ V-17(c): ключ періоду перевіряється ДО будь-чого іншого. Доти `0`
        // падав у `new DateOnly(0, …)` — 500, — а `202613` мовчки ставав
        // груднем (`Math.Clamp`), тобто симуляція порівнювала з версією,
        // чинною не на той період, про який питали.
        RequireValidPeriodKey(periodKey);

        var methodology = await methodologies
            .FindByVersionAsync(methodologyVersionId, ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        var version = methodology.Versions.Single(v => v.Id == methodologyVersionId);
        var testCases = await methodologies.GetTestCasesAsync(methodologyVersionId, ct).ConfigureAwait(false);

        var outputs = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var diff = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var trace = new List<string>();
        var verdicts = new List<TestCaseVerdict>();

        foreach (var testCase in testCases)
        {
            // Порівнюємо з версією, чинною на дату періоду, а не з «останньою»:
            // саме її числа зараз у звітах (ФВ-9.3).
            // ⛔ Аудит L7-11: дата — КІНЕЦЬ ПЕРІОДУ за календарем проєкту документа
            // тесту, тим самим правилом, що й у продуктиві (`CalculationOrchestrator`,
            // D-112). Ключ як місяць робив з кварталу 202602 28 лютого замість
            // 30 червня — і diff порівнював не з тією версією.
            //
            // ⛔ Аудит L7-11: немає такого періоду в проєкті документа тесту — ЯВНА відмова
            // (422 `ECR-PRD-0404`, ключ каталогу `periodForDocument`, той самий, що в оркестраторі), а не
            // запасне «ключ — це місяць». Те читання знову ставило б базою diff версію, чинну не на той
            // день, який рахує продуктив (квартал 202602 → 28 лютого замість 30 червня), і мовчки.
            var bounds = await periods
                .FindPeriodBoundsAsync(testCase.Input.DocumentId, periodKey, ct)
                .ConfigureAwait(false)
                ?? throw new BusinessRuleException(
                    "ECR-PRD-0404",
                    $"Періоду {periodKey} для документа {testCase.Input.DocumentId} (тест «{testCase.Code}») не існує: "
                    + "дату, на яку чинна версія для порівняння, обчислити нема з чого.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-PRD-0404.periodForDocument",
                        ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                        ["documentId"] = testCase.Input.DocumentId.ToString(CultureInfo.InvariantCulture),
                    });
            var published = methodology.VersionOn(bounds.PeriodEnd);

            // ⚠ Трейс завжди Full незалежно від TraceLevel версії: сенс
            // симуляції саме в тому, щоб побачити кроки. Її результат нікуди
            // не пишеться, тож обсяг трейсу нічого не коштує.
            var input = testCase.Input with
            {
                Methodology = Descriptor(methodology, version, Domain.Enums.TraceLevel.Full),
            };

            var simulated = await ModuleFor(input.Methodology).ExecuteAsync(input, ct).ConfigureAwait(false);

            // ⛔ Звірка з очікуваннями — ТИМ САМИМ правилом, яким публікація
            // вирішує, чи набір зелений (`GoldenSet`). Доти прогін проганяв
            // тести і мовчав про результат: числа показував, а «зійшлося чи
            // ні» — ні. Саме на це питання людина й дивиться перед публікацією.
            verdicts.Add(GoldenSet.Judge(testCase, simulated));

            foreach (var value in simulated.Values)
            {
                outputs[value.OutputCode] = value.Value;
            }

            trace.AddRange(simulated.Trace.Select(Describe));

            if (published is null || published.Id == version.Id)
            {
                continue;
            }

            var baseline = await ModuleFor(Descriptor(methodology, published, Domain.Enums.TraceLevel.Off))
                .ExecuteAsync(
                    testCase.Input with
                    {
                        Methodology = Descriptor(methodology, published, Domain.Enums.TraceLevel.Off),
                    },
                    ct)
                .ConfigureAwait(false);

            foreach (var value in simulated.Values)
            {
                var old = baseline.Values.FirstOrDefault(v => v.OutputCode == value.OutputCode);
                if (old is not null && old.Value != value.Value)
                {
                    diff[value.OutputCode] = value.Value - old.Value;
                }
            }
        }

        // ⛔ Жодного запису: ні в calc.CalculationResult, ні CalculationRun.
        // Інакше симуляція засмітила б історію прогонів, за якою відновлюють
        // числа, і питання «яким прогоном пораховано цей звіт» отримало б
        // відповіді, яких ніхто не запускав.
        return new SimulationResultDto(outputs, diff, trace, verdicts, GoldenSet.IsGreen(verdicts, testCases));
    }

    /// <summary>Крок трейсу рядком — разом із причиною, чому значення таке.</summary>
    /// <param name="step">Крок, який видав рушій.</param>
    /// <returns>Рядок для екрана прогону.</returns>
    /// <remarks>
    /// ⛔ Причина маскування дописується, а не лишається в базі. Замаскований
    /// нуль — це число, ЯКЕ НЕ ВІДРІЗНИТИ від порахованого (<c>H-24d-1</c>):
    /// рядок «<c>3. EMISSION = 0</c>» виглядає як звичайний результат ділення, і
    /// саме тому <c>MaskedZeroReason</c> взагалі існує. Доти трейс прогону
    /// показував значення й мовчав про причину — тобто те єдине, заради чого
    /// маскування записують.
    ///
    /// ⚠ Дописується СУФІКСОМ, а не новим форматом: перша половина рядка
    /// лишається тією самою, якою її вже читають на екрані прогону.
    /// </remarks>
    internal static string Describe(CalculationTraceStep step)
    {
        // F118: the number as formulas write it, not in the language of the server.
        var line = string.Create(CultureInfo.InvariantCulture, $"{step.StepOrder}. {step.StepCode} = {step.Value}");

        // ⚠ `TraceJson` тут несе КОД ПОМИЛКИ-значення: саме його кладе туди
        // `GenericCalculationModule` (`s.Error` у п'ятій позиції). Ім'я поля
        // ширше за вміст, але вміст саме такий.
        if (!string.IsNullOrWhiteSpace(step.TraceJson))
        {
            line += $" [{step.TraceJson}]";
        }

        return step.Masked == Domain.Enums.MaskedZeroReason.None
            ? line
            : $"{line} [masked: {step.Masked}]";
    }

    /// <summary>
    /// Модуль версії: для скрипта — перший зареєстрований, що <c>CanHandle</c> її дескриптор (MS, план 4.6);
    /// для формул — той самий єдиний модуль, що й до MS.
    /// </summary>
    private ICalculationModule ModuleFor(MethodologyDescriptor descriptor)
    {
        if (descriptor.Engine != Domain.Enums.MethodologyEngine.Script)
        {
            return module;
        }

        return modules?.FirstOrDefault(m => m.CanHandle(descriptor))
               ?? throw new BusinessRuleException(
                   "ECR-CALC-0422",
                   $"Версія {descriptor.VersionNumber}: серед модулів розрахунку немає того, що рахує скрипти.",
                   new Dictionary<string, object?>
                   {
                       ["messageKey"] = "err.ECR-CALC-0422.scriptModuleMissing",
                       ["version"] = descriptor.VersionNumber,
                   });
    }

    private static MethodologyDescriptor Descriptor(
        Methodology methodology, MethodologyVersion version, Domain.Enums.TraceLevel trace)
        => new(
            methodology.Id,
            version.Id,
            methodology.Code,
            version.Version,
            version.Level,
            version.NumericMode,
            version.CalendarMode,
            trace,
            version.Engine);

    /// <summary>Відхиляє ключ періоду, який не є ні періодом, ні номером 1..12.</summary>
    /// <param name="periodKey">Ключ періоду з запиту.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-0422</c> — ключ не є місяцем <c>РРРРММ</c>.
    /// </exception>
    /// <remarks>
    /// ⚠ Лише перевірка форми ключа: дата, на яку обирається версія для порівняння, — межі періоду документа
    /// тесту (L7-11), а коли такого періоду в документа немає, симуляція відмовляє (`ECR-PRD-0404`), а не читає
    /// ключ як місяць. Номер поза 1..12 — відмова з назвою формату, а не тихе «приведення» до грудня.
    /// </remarks>
    private static void RequireValidPeriodKey(int periodKey)
    {
        // PeriodKey = Year*100 + Sequence (R-A6).
        var key = new PeriodKey(periodKey);

        if (!key.IsValid || key.Sequence > 12)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Ключ періоду {periodKey} не є місяцем: очікується РРРРММ, напр. 202609.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.simulatePeriodInvalid",
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

    }
}
