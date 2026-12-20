using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ICalculationResultStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// Пише **тільки** в <c>calc.CalculationResult</c>, <c>calc.CalculationStep</c> і (з HSE301
/// A3b) <c>calc.CalculationInput</c>.
/// У <c>doc.CellValue</c> результати методологій не потрапляють ніколи (D-69).
/// </remarks>
public sealed partial class CalculationResultStore(
    EcrDbContext db,
    IClock clock,
    StaleCountsEpoch? staleEpoch = null,
    int? readCeiling = null,
    IConfiguration? configuration = null,
    SupersededPurgeOptions? purgeOptions = null,
    ILogger<CalculationResultStore>? logger = null,
    CalculationYearResultsCache? yearCache = null,
    int? bulkThreshold = null,
    int? stepBulkThreshold = null)
    : ICalculationResultStore, ICurrentResultFilterReader
{
    /// <summary>Прибирання рядків неактуальних прогонів: явні налаштування (тести) або з конфігурації (вимкнено за замовчуванням).</summary>
    private readonly SupersededPurgeOptions purge = purgeOptions ?? SupersededPurgeOptions.Read(configuration);

    /// <summary>
    /// Резервує діапазон ідентифікаторів із <c>calc.CalculationResultSeq</c>
    /// одним викликом <c>sp_sequence_get_range</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Діапазон береться ОДНИМ викликом на весь пакет, а не по одному
    /// значенню: <c>Id</c> потрібні ДО вставки, щоб завантажити результати і
    /// трейс одним проходом. Звернення до послідовності на кожен рядок
    /// коштувало б мільйонів round-trip на річному перерахунку.
    /// <para>
    /// ⛔ Директива №11, T10 #50: був публічним членом <c>ICalculationResultStore</c>
    /// без жодного зовнішнього викликача через порт (тільки внутрішній
    /// виклик із <see cref="WriteResultsAsync"/>) — той самий шаблон, що й
    /// приватний <see cref="ReserveStepIdRangeAsync"/> поруч. Прибрано з порту, а не
    /// видалено: логіка жива й потрібна, просто ніхто, крім цього класу, її
    /// не викликає.
    /// </para>
    /// </remarks>
    private async Task<long> ReserveResultIdRangeAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        // sp_sequence_get_range недоступний поза SQL Server, тому провайдер
        // визначає спосіб. Обидва дають безперервний діапазон, і саме це
        // важливо.
        //
        // ⚠ «У тестах — SQLite» звідси прибрано: другого провайдера в дереві
        // немає, тести з базою йдуть на справжньому SQL Server. Гілка нижче —
        // запас на провайдера без послідовностей, а не описання чинного
        // прогону.
        if (!db.Database.IsSqlServer())
        {
            var last = await db.CalculationResults
                .AsNoTracking()
                .Select(r => (long?)r.Id)
                .MaxAsync(ct)
                .ConfigureAwait(false);

            return (last ?? 0) + 1;
        }

        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Резервує <paramref name="size"/> послідовних значень із
    /// <c>calc.CalculationResultSeq</c> і повертає перше.
    /// </summary>
    /// <remarks>
    /// Резервування атомарне й поза транзакцією викликача: два паралельні
    /// записувачі ніколи не отримають спільного значення, хоч би коли кожен із
    /// них потім закомітив.
    /// </remarks>
    private async Task<long> SequenceRangeAsync(long size, CancellationToken ct)
    {
        var range = await db.Database
            .SqlQuery<long>($"""
                DECLARE @first sql_variant;
                EXEC sys.sp_sequence_get_range
                    @sequence_name = N'calc.CalculationResultSeq',
                    @range_size = {size},
                    @range_first_value = @first OUTPUT;
                SELECT CONVERT(bigint, @first) AS Value;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return range[0];
    }

    /// <inheritdoc />
    public async Task WriteResultsAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        var values = outputs.SelectMany(o => o.Values.Select(v => (Output: o, Value: v))).ToList();
        if (values.Count == 0)
        {
            return;
        }

        var run = await db.CalculationRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var nextId = await ReserveResultIdRangeAsync(values.Count, ct).ConfigureAwait(false);

        // ⚠ PeriodKey прогону, а не рядка: результат живе в партиції свого
        // періоду, і повний рік розкладається по дванадцятьох партиціях
        // окремими прогонами.
        var periodKey = run.PeriodKey ?? 0;
        var bulk = UseBulk(values.Count, bulkThreshold);
        var rows = bulk ? new List<CalculationResult>(values.Count) : null;
        bulkPending = null;

        foreach (var (output, value) in values)
        {
            // ✎ integ-calc-subject: прогін суб'єкта розрахунку пише результати без документа (CK_CRes_Owner).
            var result = run.CalcSubjectId is { } subjectId
                ? CalculationResult.ForSubject(
                    calculationRunId,
                    subjectId,
                    value.MethodologyVersionId,
                    periodKey,
                    output.SourceRowKey,
                    value.OutputCode,
                    value.Value,
                    value.UnitId,
                    value.Kind)
                : new CalculationResult(
                    calculationRunId,
                    value.MethodologyVersionId,
                    periodKey,
                    output.DocumentId,
                    output.SourceRowKey,
                    value.OutputCode,
                    value.Value,
                    value.UnitId,

                    // ⛔ HSE301 A3a (D-175): вид іде з модуля як є. Без нього проміжне
                    // значення лягло б як вихід і потрапило б у зріз `rpt.*`.
                    value.Kind);

            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(result, nextId++);

            result.SetSubstance(value.SubstanceEntryId);
            result.SetTable(output.TableInstanceId);
            if (rows is not null)
            {
                rows.Add(result);
            }
            else
            {
                db.CalculationResults.Add(result);
            }
        }

        if (rows is not null)
        {
            await BulkInsertResultsAsync(calculationRunId, rows, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task WriteTraceAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs,
        TraceLevel traceLevel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        // ⛔ Off не пише нічого. Керуємо тим, ЩО пишемо, а не скільки
        // зберігаємо: політика — «нічого не затирається» (ЗБР-1, ЗБР-3).
        if (traceLevel == TraceLevel.Off)
        {
            return;
        }

        var steps = outputs.SelectMany(o => o.Trace.Select(s => (Output: o, Step: s))).ToList();
        var inputs = outputs
            .SelectMany(o => (o.Inputs ?? [])
                .DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)
                .Select(a => (Output: o, Argument: a)))
            .ToList();

        if (steps.Count == 0 && inputs.Count == 0)
        {
            return;
        }

        var run = await db.CalculationRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var periodKey = run.PeriodKey ?? 0;

        if (steps.Count > 0)
        {
            await WriteStepsAsync(calculationRunId, periodKey, steps, ct).ConfigureAwait(false);
        }

        if (inputs.Count > 0)
        {
            await WriteInputsAsync(calculationRunId, periodKey, inputs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Кроки трейсу з адресою й результатом.</summary>
    private async Task WriteStepsAsync(
        long calculationRunId,
        int periodKey,
        List<(CalculationOutput Output, CalculationTraceStep Step)> steps,
        CancellationToken ct)
    {
        var nextId = await ReserveStepIdRangeAsync(periodKey, steps.Count, ct).ConfigureAwait(false);
        var results = PendingResults(calculationRunId);

        // ✎ D-565 (PERF-03): у транзакції записувача — ОДИН масовий запис замість EF-пакетів MERGE (стенд Land:
        // ~715 походів до сервера на прогін). Ті самі рядки, Id, адреса й прив'язка до результату; TraceJson — стиснений.
        if (UseStepBulk(steps.Count))
        {
            await BulkInsertStepsAsync(calculationRunId, periodKey, steps, nextId, results, ct).ConfigureAwait(false);
            return;
        }

        foreach (var (output, step) in steps)
        {
            var entity = new CalculationStep(calculationRunId, periodKey, step.StepOrder, step.StepCode);
            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(entity, nextId++);

            // ⛔ HSE301 A3b (Д-5): адреса кроку — документ, рядок і речовина, як у його
            // результату. Без неї трейс знаходили лише за прогоном, тобто ніяк із комірки.
            entity.SetAddress(output.DocumentId, output.SourceRowKey, step.SubstanceEntryId);
            entity.SetTable(output.TableInstanceId);

            // У колонку — `TraceJson` v1 (§7.2), коли модуль його дав; інакше голий код
            // помилки, як до кроку.
            entity.Describe(
                step.Expression, step.Value, step.Detail ?? step.TraceJson, ResultIdOf(results, output, step), step.Masked);
            db.CalculationSteps.Add(entity);
        }
    }

    /// <summary>
    /// Входи рядків — <c>calc.CalculationInput</c>: «з яких чисел вийшло це число»
    /// (HSE301 A3b, ФВ-9.13, дефект Д-5).
    /// </summary>
    /// <remarks>
    /// ⛔ До кроку таблицю лише видаляли (<c>DocumentDeletionStore</c>), а не писали ніде:
    /// перерахунок через рік дав би інше число без жодного способу з'ясувати, чому.
    /// Значення — в одиниці ДЖЕРЕЛА, як його бачила формула (ФВ-16.10).
    /// <para>
    /// ⚠ <c>Lookup</c>-аргумент версії <c>Strict</c> формула читала як id запису
    /// (<c>EntryId</c>, D-161) — тож і вхід зберігає id: саме з ним звірятиметься поточна
    /// комірка (§7.3, «змінилося після розрахунку»).
    /// </para>
    /// </remarks>
    private async Task WriteInputsAsync(
        long calculationRunId,
        int periodKey,
        List<(CalculationOutput Output, CalculationArgument Argument)> inputs,
        CancellationToken ct)
    {
        var nextId = await ReserveInputIdRangeAsync(inputs.Count, ct).ConfigureAwait(false);

        foreach (var (output, argument) in inputs)
        {
            var row = new CalculationInputRow(
                calculationRunId, periodKey, output.DocumentId, output.SourceRowKey, argument.ArgumentCode);
            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(row, nextId++);

            // ⚠ Колонка — nvarchar(400). Довший текст обрізається тут, а не валить
            // SaveChanges: у тому самому наборі змін — результати прогону, і вхід-пояснення
            // не має права забрати їх із собою.
            var text = argument.ValueString is { Length: > MaxInputText } full
                ? full[..MaxInputText]
                : argument.ValueString;

            row.SetValue(argument.Value ?? argument.EntryId, text, argument.UnitId);
            row.SetTable(output.TableInstanceId);
            db.CalculationInputs.Add(row);
        }
    }

    /// <summary>Довжина <c>calc.CalculationInput.ValueString</c>.</summary>
    private const int MaxInputText = 400;

    /// <summary>
    /// Резервує безперервний діапазон ідентифікаторів входів і повертає перший.
    /// </summary>
    /// <remarks>
    /// Та сама спільна <c>calc.CalculationResultSeq</c>, що й для кроків, і з тієї самої
    /// причини: гілки пакета пишуть паралельно, кожна своїм контекстом, а власної
    /// послідовності в таблиці немає (нова — це міграція). Ключ —
    /// <c>(PeriodKey, Id)</c> у своїй таблиці, перетин значень з іншими таблицями нічого
    /// не ламає. Старих Id з <c>MAX+1</c> тут не буває: до кроку A3b таблицю не писав ніхто.
    /// </remarks>
    private async Task<long> ReserveInputIdRangeAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        // Запас на провайдера без послідовностей — як у ReserveResultIdRangeAsync.
        if (!db.Database.IsSqlServer())
        {
            var last = await db.CalculationInputs
                .AsNoTracking()
                .Select(i => (long?)i.Id)
                .MaxAsync(ct)
                .ConfigureAwait(false);

            return (last ?? 0) + 1;
        }

        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Результати прогону, які <see cref="WriteResultsAsync"/> уже поставив у цей контекст:
    /// ключ результату → його Id.
    /// </summary>
    /// <remarks>
    /// ⛔ D-401: ключ містить екземпляр таблиці — RowKey унікальний лише в межах екземпляра, і без нього крок
    /// прив'язувався б до результату ЧУЖОЇ таблиці з тим самим ключем (TryAdd лишав перший).
    /// <para/>
    /// ⚠ Id результату відомий ДО <c>SaveChanges</c> — його резервує послідовність, — тому
    /// крок прив'язується в тому самому наборі змін, без повторного читання бази.
    /// <c>CalculationOutputWriter</c> кличе запис результатів раніше за трейс саме для цього.
    /// </remarks>
    private Dictionary<(long, long?, string?, int, string, long?), long> PendingResults(long calculationRunId)
    {
        var found = new Dictionary<(long, long?, string?, int, string, long?), long>();

        foreach (var entry in db.ChangeTracker.Entries<CalculationResult>())
        {
            var result = entry.Entity;
            if (result.CalculationRunId == calculationRunId)
            {
                found.TryAdd(
                    (result.DocumentId ?? 0, result.TableInstanceId, result.SourceRowKey, result.MethodologyVersionId,
                     result.OutputCode.ToUpperInvariant(), result.SubstanceEntryId),
                    result.Id);
            }
        }

        // B85: результати, що пішли SqlBulkCopy, у трекері не живуть — їхні Id тримає останній масовий запис.
        if (bulkPending is { RunId: var bulkRunId, Ids: var bulkIds } && bulkRunId == calculationRunId)
        {
            foreach (var (key, id) in bulkIds)
            {
                found.TryAdd(key, id);
            }
        }

        return found;
    }

    /// <summary>Результат, який дав крок: той самий рядок, код і речовина.</summary>
    /// <remarks>
    /// Версію методології крок не несе — її дає значення рядка з тим самим кодом і
    /// речовиною. Кроку без такого значення (проміжна невидима формула, вихід, що не
    /// порахувався) результату немає, і <c>ResultId</c> лишається <c>null</c>.
    /// </remarks>
    private static long? ResultIdOf(
        Dictionary<(long, long?, string?, int, string, long?), long> results,
        CalculationOutput output,
        CalculationTraceStep step)
    {
        var value = output.Values.FirstOrDefault(v =>
            string.Equals(v.OutputCode, step.StepCode, StringComparison.OrdinalIgnoreCase)
            && v.SubstanceEntryId == step.SubstanceEntryId);

        return value is not null
               && results.TryGetValue(
                   (output.DocumentId, output.TableInstanceId, output.SourceRowKey, value.MethodologyVersionId,
                    value.OutputCode.ToUpperInvariant(), value.SubstanceEntryId),
                   out var id)
            ? id
            : null;
    }

    /// <summary>Стан прогону, що ще рахується (рядок, як у DDL).</summary>
    private const string RunningStatus = "Running";

    /// <summary>Скільки ключів витіснених прогонів в одному UPDATE перемикання (стеля параметрів SQL Server — 2100).</summary>
    private const int SupersedeChunkSize = 1_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(
        long calculationRunId, string modulesProfileJson, CancellationToken ct)
    {
        var run = await db.CalculationRuns
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        // ⛔ D-560: статус — З БАЗИ і під UPDLOCK до коміту перемикання. Відстежуваний екземпляр задачі може пам'ятати
        // `Running`, а `AbandonedWorkSweeper` уже закрив прогін як `Failed` (живий довгий прогін), і прибирання могло
        // прибрати його рядки. Такий прогін актуальним не стає: відмова, попередній лишається актуальним. Замок рядка
        // тримає і зустрічне `UPDATE … SET Status = 'Failed'` прибиральника до нашого коміту — перевірка атомарна.
        var storedStatus = await db.Database
            .SqlQuery<string>(
                $"SELECT Status AS Value FROM calc.CalculationRun WITH (UPDLOCK, ROWLOCK) WHERE Id = {calculationRunId}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        // Повторне перемикання вже актуального прогону — ідемпотентне (нічого не повертає з небуття); решта — відмова.
        if (!string.Equals(storedStatus, RunningStatus, StringComparison.Ordinal)
            && !string.Equals(storedStatus, CalculationRun.CurrentStatus, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Run {calculationRunId} is no longer running (state '{storedStatus ?? "none"}'): it was closed as abandoned "
                + "or removed. It will not become current; the previous result stays current.");
        }

        // Новий актуальний прогін змінює "застарілість результатів" (кеш лічильників скидається після коміту).
        //
        // ⛔ R2-04 / Z5-02 (AN-108): ЛИШЕ свого періоду. Застарілість періоду P рахується з прогонів ТОГО Ж періоду
        // (`StaleResultsQuery`: `r0.PeriodKey = P`), а `Invalidate(db)` без періоду піднімав ГЛОБАЛЬНУ епоху - кеш
        // лічильників УСІХ періодів і проєктів скидався після кожного завершеного перерахунку. Прогін без періоду
        // (повний, `PeriodKey = null`) лишає глобальний підйом: його вплив на конкретні періоди не відомий.
        //
        // AN-155b: відомий період - `InvalidateRunSwitch`: кеш лічильників скидається як і раніше, а карта застарілості
        // (`StaleResultsMapCache`) бачить зміну набору актуальних прогонів і лікує лише документи цих прогонів.
        if (run.PeriodKey is { } periodKey)
        {
            staleEpoch?.InvalidateRunSwitch(db, periodKey);
        }
        else
        {
            staleEpoch?.Invalidate(db, null);
        }

        // ⚠ Обидві половини — в одній транзакції (ФВ-9.11; відкриває її
        // `RunCalculationHandler.CompleteAsync`). Між зняттям актуальності зі старого прогону і
        // встановленням новому існує стан, у якому актуальних прогонів нуль
        // або два; звіт, побудований у цю мить, не має правильної відповіді.
        //
        // ⛔ Одного цього НЕ ДОСИТЬ, і попередня версія помилялася саме тут:
        // «одна транзакція» захищає лише від напівзастосованого перемикання
        // ВСЕРЕДИНІ одного виклику. Вибірка нижче бачить ЗНІМОК, прочитаний на
        // початку цієї транзакції, тож два одночасні виклики для того самого
        // проєкту й періоду одне одного не бачать, обидва нікого не знімають з
        // актуальності — і комітяться обидва. Інваріант тримає БАЗА
        // (`UX_CalculationRun_Current`): переможений гонитви падає на
        // унікальному індексі замість того, щоб мовчки додати другий
        // актуальний прогін, з якого `ReadCurrentAsync` зібрала б кожне число
        // документа двічі.
        var previousQuery = db.CalculationRuns
            .Where(r => r.ProjectId == run.ProjectId
                        && r.PeriodKey == run.PeriodKey
                        && r.Id != calculationRunId
                        && r.Status == CalculationRun.CurrentStatus);

        // ⛔ «CalculationRun ховає результати сусідніх документів» (третя
        // хвиля UX-PASS R4). Прогін ОДНОГО документа (`run.DocumentId`
        // задано) знімає актуальність ЛИШЕ з прогонів ТОГО САМОГО документа —
        // не з прогону всього проєкту й не з прогонів інших документів: він
        // порахував наново тільки свій документ, тож чужа актуальність
        // лишається чинною. Прогін УСЬОГО проєкту (`run.DocumentId == null`)
        // і далі знімає актуальність з УСІХ прогонів області, як і раніше —
        // він рахує кожен документ проєкту заново, тож усе попереднє (і
        // проєктне, і документне) застаріло разом.
        if (run.DocumentId is { } documentId)
        {
            previousQuery = previousQuery.Where(r => r.DocumentId == documentId);
        }

        // ⛔ СТАРІШИЙ прогін не перекриває НОВІШИЙ (борг P4). «Новіший» — більший
        // `Id`: його видає база при створенні прогону, він унікальний і монотонний,
        // а `StartedAt` двох прогонів може збігтися. Прогін, що стартував раніше,
        // рахував зі старіших входів; зробити його актуальним після новішого
        // означало б тихо повернути старі числа. Тому — відмова станом
        // `Superseded` із причиною-конвертом, а не виняток бази: доти тут
        // летів `DbUpdateException` на `UX_CalculationRun_Current` (EF шле UPDATE
        // за зростанням ключа: «свій → Current» раніше за «новіший → Superseded»),
        // і задача позначала `Failed` усі свої прогони. Область відмови —
        // прогони ТІЄЇ Ж осі (`DocumentId` той самий, зокрема обидва `null`):
        // новіший прогін документа не відміняє старішого прогону проєкту, той
        // рахує й інші документи (`RunCalculationOutOfOrderCompletionTests`).
        var newer = await previousQuery
            .Where(r => r.Id > calculationRunId && r.DocumentId == run.DocumentId)
            .OrderByDescending(r => r.Id)
            .Select(r => (long?)r.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (newer is { } newerRunId)
        {
            run.Complete(
                CalculationRun.SupersededStatus,
                clock.UtcNow,
                modulesProfileJson,
                errorMessage: JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    SupersededByNewerKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["runId"] = newerRunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    })));

            // Q-17: відмовлений прогін сам став неактуальним - його рядки теж підлягають прибиранню.
            return [new SupersededRun(run.Id, run.PeriodKey ?? 0, run.DocumentId)];
        }

        // Q-17: які прогони цей виклик знімає з актуальності - для прибирання їхніх рядків ПІСЛЯ коміту.
        var superseded = await previousQuery
            .Where(r => r.Id < calculationRunId)
            .Select(r => new SupersededRun(r.Id, r.PeriodKey ?? 0, r.DocumentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ Порядок ЯВНИЙ: спершу зняти актуальність зі старіших — окремим
        // UPDATE, що виконується одразу (у транзакції викликача,
        // `RunCalculationHandler.CompleteAsync`), — і лише потім зробити свій
        // прогін актуальним наступним `SaveChanges`. Доти обидві половини йшли
        // одним `SaveChanges`, і правильність трималася на випадковому порядку
        // UPDATE за ключем. Лише СТАРІШІ (`Id <` свого): новіші прогони іншої
        // осі (документні — для прогону проєкту) лишаються актуальними, бо
        // рахують свій документ пізніше.
        //
        // ⛔ Fan-out 21.11 (дедлок 1205 двох документів одного проєкту й періоду): UPDATE — ЛИШЕ за ключами прогонів,
        // які щойно вибрано (`superseded`), а не предикатом області. Ціль UPDATE під RCSI читається ЗАМКАМИ (U на кожен
        // переглянутий рядок, не версією), а план предиката області (скан PK чи пошук за проєктом із дочитуванням
        // `DocumentId` по ключу) проходить і рядки ЧУЖИХ документів: прогін документа B, який B тримає U-замком перевірки
        // статусу вище (D-560), чи старий актуальний прогін B, який B щойно взяв X-замком цього ж UPDATE. B робить те
        // саме з рядками A — цикл, жертва 1205 (system_health 21.11: обидва процеси — цей UPDATE, обидва чекають U на
        // ключах `PK_CalculationRun`, якими володіє інший; задача — «Database stalled … deferred»). Який план, вирішує
        // оптимізатор за обсягом таблиці — звідси «падає лише в повному прогоні». Пошук за `Id` торкається тільки своїх
        // старіших актуальних рядків; решта предиката лишається й перевіряється вже під замком (рядок, який тим часом
        // витіснив інший виклик, не чіпається). Порожньо — UPDATE не потрібен зовсім (перший прогін документа й періоду).
        // Тест: `CalculationRunSwitchLockScopeTests`.
        foreach (var chunk in superseded.Select(s => s.RunId).Chunk(SupersedeChunkSize))
        {
            await previousQuery
                .Where(r => chunk.Contains(r.Id))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(r => r.Status, CalculationRun.SupersededStatus), ct)
                .ConfigureAwait(false);
        }

        // integ-data-integrity-invariants G2: a PROJECT run (DocumentId NULL) keeps calculating a document that was deleted
        // meanwhile - document deletion removes the rows it can see and only the document's own runs, so rows this run wrote
        // after it would become current numbers of a document that no longer exists. They go in the same transaction as the
        // switch. Seek on IX_CalculationResult_Run (PeriodKey, CalculationRunId); rows are written to `PeriodKey ?? 0`.
        //
        // Race (L review): under RCSI a plain NOT EXISTS sees the COMMITTED document while a deletion transaction is still
        // open, so a run switching between that deletion's result delete and its commit kept the rows it wrote meanwhile.
        // Hence the document rows are locked first (UPDLOCK, HOLDLOCK - the deletion holds UPDLOCK on its document from
        // its start, DocumentDeletionStore.DeleteAsync), and only then are result rows touched: a statement that U-locks a
        // result row and then waits for the document would deadlock with the deletion's own result DELETE. Documents are
        // locked in Id order (OPENJSON keeps array order, LOOP JOIN + FORCE ORDER) so two project switches never cross.
        if (run.DocumentId is null && run.ProjectId is not null)
        {
            var key = run.PeriodKey ?? 0;
            var documentIds = await db.CalculationResults.AsNoTracking()
                .Where(r => r.PeriodKey == key && r.CalculationRunId == calculationRunId && r.DocumentId != null)
                .Select(r => r.DocumentId!.Value)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (documentIds.Count > 0)
            {
                documentIds.Sort();
                var ids = System.Text.Json.JsonSerializer.Serialize(documentIds);
                await db.Database.ExecuteSqlAsync(
                        $"""
                         DECLARE @locked int;
                         SELECT @locked = COUNT(d.Id)
                           FROM OPENJSON({ids}) WITH (Id bigint '$') AS j
                           INNER LOOP JOIN doc.Document AS d WITH (UPDLOCK, HOLDLOCK, ROWLOCK) ON d.Id = j.Id
                         OPTION (FORCE ORDER);
                         """,
                        ct)
                    .ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                        $"""
                         DELETE cr FROM calc.CalculationResult AS cr
                          WHERE cr.PeriodKey = {key} AND cr.CalculationRunId = {calculationRunId} AND cr.DocumentId IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM doc.Document AS d WITH (UPDLOCK, HOLDLOCK) WHERE d.Id = cr.DocumentId)
                         """,
                        ct)
                    .ConfigureAwait(false);
            }
        }

        run.Complete(CalculationRun.CurrentStatus, clock.UtcNow, modulesProfileJson, errorMessage: null);
        run.MakeCurrent();
        return superseded;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Поза транзакцією викликача й ПІСЛЯ її коміту (див. порт). Помилка не кидається: перемикання вже правильне,
    /// решту доїсть <c>SupersededResultsSweepJob</c>. Скасування проходить нагору.
    /// </remarks>
    public async Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (!purge.Enabled || runs.Count == 0)
        {
            return 0;
        }

        try
        {
            var purger = new SupersededResultsPurger(
                db, purge, clock, logger ?? NullLogger<CalculationResultStore>.Instance);
            return await purger.PurgeRunsAsync(runs, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPurgeFailed(logger ?? NullLogger<CalculationResultStore>.Instance, ex, runs.Count);
            return 0;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прибирання результатів неактуальних прогонів ({Runs} прогонів) не вдалося; прогін актуальний, "
            + "решту доїсть нічна задача SupersededResultsSweepJob.")]
    private static partial void LogPurgeFailed(ILogger logger, Exception exception, int runs);

    /// <inheritdoc />
    public async Task<int> CarryOverResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct,
        IReadOnlyCollection<long>? tableInstanceIds = null)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return 0;
        }

        // ⚠ ВІДСТЕЖУВАНИЙ запит: нижче прогону знижується `InputsAsOfUtc` (N2-03), а зберігає викликач одним
        // `SaveChanges` разом із рядками переносу й перемиканням актуальності (`SwitchCurrentRunAsync` читає
        // той самий відстежуваний екземпляр).
        var run = await db.CalculationRuns
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var periodKey = run.PeriodKey ?? 0;
        var methodologies = methodologyIds.ToList();

        var versionIds = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => methodologies.Contains(v.MethodologyId))
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versionIds.Count == 0)
        {
            return 0;
        }

        // ⚠ Та сама вибірка «що зараз актуальне», що й у ReadCurrentAsync (перевага документного прогону
        // над проєктним); сам новий прогін ще не актуальний, тож у вибірку не потрапляє.
        // ⛔ R5-Q1-02: ідентифікатори актуальних прогонів — окремо, далі seek по кожному
        // (`IX_CalculationResult_DocRun`), а не lookup на кожен результат усіх минулих прогонів.
        var currentRunIds = await LockCurrentSourceRunsAsync(documentId, periodKey, calculationRunId, ct)
            .ConfigureAwait(false);
        if (currentRunIds.Count == 0)
        {
            return 0;
        }

        var sourceQuery = db.CalculationResults
            .AsNoTracking()
            .Where(r => r.PeriodKey == periodKey
                        && r.DocumentId == documentId
                        && currentRunIds.Contains(r.CalculationRunId)
                        && versionIds.Contains(r.MethodologyVersionId));

        // ✎ D-557: спільна методологія — переносяться лише результати затверджених екземплярів.
        if (tableInstanceIds is not null)
        {
            var instanceIds = tableInstanceIds.ToList();
            sourceQuery = sourceQuery.Where(r => r.TableInstanceId != null && instanceIds.Contains(r.TableInstanceId.Value));
        }

        // ⛔ N2-04: понад стелю — відмова, а не мовчазне обрізання. Раніше `Take(MaxResults)` губив хвіст:
        // прогін ставав актуальним, а частина чисел перенесених аркушів зникала з читання без жодної ознаки.
        // Відмова валить прогін (`Failed`, текст власного винятку лягає в `ErrorMessage`), а попередній
        // прогін лишається актуальним: перемикання (`SwitchCurrentRunAsync`) іде після переносу.
        var total = await sourceQuery.CountAsync(ct).ConfigureAwait(false);
        if (total > CarryOverMaxResults)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Перенос результатів документа {documentId} за період {periodKey} перевищує стелю: {total} рядків, дозволено {CarryOverMaxResults}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.carryOverTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["count"] = total,
                    ["max"] = CarryOverMaxResults,
                });
        }

        if (total == 0)
        {
            return 0;
        }

        // ⛔ N2-03 / stale-for-B (D-324): перенесені числа лишаються на даних прогону-джерела, тож момент входів
        // нового прогону не може бути пізнішим за момент входів джерела — інакше правка довідника між ними
        // гасила б позначку застарілості. Береться `COALESCE(InputsAsOfUtc, StartedAt)` саме ДЖЕРЕЛА (а не лише
        // його StartedAt): ланцюжок переносів A → B → C не губить найдавніший момент.
        var sourceRunIds = await sourceQuery.Select(r => r.CalculationRunId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var sourceRuns = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => sourceRunIds.Contains(r.Id))
            .Select(r => new { r.StartedAt, r.InputsAsOfUtc })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var sourceRun in sourceRuns)
        {
            run.LimitInputsAsOf(sourceRun.InputsAsOfUtc ?? sourceRun.StartedAt);
        }

        var nextId = await ReserveResultIdRangeAsync(total, ct).ConfigureAwait(false);

        // ✎ CALC-ENGINE-PERF 18.12 (крок 2, аудит #9): копія — ОДИН INSERT … SELECT на сервері в транзакції завершення, а не
        // поштучні EF-вставки (до 50 тис. рядків з reflection на кожен Id) під X-блокуванням прогону. Id — той самий
        // зарезервований діапазон у порядку Id джерела; вибірка — та сама, що підрахунок вище (прогони заблоковані UPDLOCK).
        // `LOOP JOIN`: перевірки FK (прогін, версія, одиниця) — пошуком ключа, без скану чужих рядків під блокуваннями.
        var runs = JsonSerializer.Serialize(currentRunIds);
        var versions = JsonSerializer.Serialize(versionIds);
        var allInstances = tableInstanceIds is null ? 1 : 0;
        var instances = JsonSerializer.Serialize(tableInstanceIds?.Distinct() ?? []);
        var copied = await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO calc.CalculationResult
                       (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, CalcSubjectId, SourceRowKey, OutputCode,
                        Value, UnitId, SubstanceEntryId, Kind, TableInstanceId)
                SELECT {periodKey}, {nextId} - 1 + ROW_NUMBER() OVER (ORDER BY r.Id), {calculationRunId}, r.MethodologyVersionId,
                       r.DocumentId, NULL, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.Kind, r.TableInstanceId
                FROM   calc.CalculationResult AS r
                WHERE  r.PeriodKey = {periodKey} AND r.DocumentId = {documentId}
                  AND  r.CalculationRunId IN (SELECT CAST(o.[value] AS bigint) FROM OPENJSON({runs}) AS o)
                  AND  r.MethodologyVersionId IN (SELECT CAST(v.[value] AS int) FROM OPENJSON({versions}) AS v)
                  AND  ({allInstances} = 1
                        OR r.TableInstanceId IN (SELECT CAST(t.[value] AS bigint) FROM OPENJSON({instances}) AS t))
                OPTION (LOOP JOIN);
                """,
                ct)
            .ConfigureAwait(false);

        return copied;
    }

    /// <summary>Скільки разів повторити вибір і блокування прогонів-джерел, якщо актуальність змінилась між ними.</summary>
    private const int SourceLockAttempts = 5;

    /// <summary>
    /// Q-17: актуальні прогони-джерела переносу ЗАБЛОКОВАНІ (<c>UPDLOCK</c>) до коміту транзакції викликача.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього перемикання паралельного прогону могло зняти актуальність із джерела й (після коміту) прибрати його
    /// рядки між підрахунком і завантаженням: у новий прогін перенеслася б неповна множина - тиха втрата чисел.
    /// Блокування рядка <c>calc.CalculationRun</c> тримає чужий <c>UPDATE Status</c> (перемикання) до нашого коміту; а
    /// прибирання йде лише після коміту того перемикання. Після блокування вибір повторюється: якщо актуальність
    /// встигла змінитися ДО блокування (і прибирання вже могло відпрацювати), беремо нову множину й блокуємо її.
    /// Поза транзакцією (прямий виклик у тесті) замок знімається одразу - гарантії немає, лише перевірка.
    /// </remarks>
    private async Task<List<long>> LockCurrentSourceRunsAsync(
        long documentId, int periodKey, long excludeRunId, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= SourceLockAttempts; attempt++)
        {
            var runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId, ct).ConfigureAwait(false);
            if (runIds.Count == 0)
            {
                return runIds;
            }

            // По одному й за зростанням Id: єдиний порядок захоплення замків для всіх переносів (менше взаємних блокувань).
            foreach (var runId in runIds.Order())
            {
                await db.Database
                    .ExecuteSqlAsync(
                        $"SELECT Id FROM calc.CalculationRun WITH (UPDLOCK, ROWLOCK) WHERE Id = {runId}",
                        ct)
                    .ConfigureAwait(false);
            }

            var after = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId, ct).ConfigureAwait(false);
            if (runIds.Order().SequenceEqual(after.Order()))
            {
                return runIds;
            }
        }

        throw new InvalidOperationException(
            $"Current runs of document {documentId} for period {periodKey} change faster than they can be "
            + "locked for transfer; the run will end with an error, the previous one stays current.");
    }

    /// <summary>Стеля результатів, що переносяться (<c>CarryOver</c>), на один документ і період; понад неї — відмова.</summary>
    /// <remarks>Рядків стільки, скільки виходів × речовин × рядків таблиці; десятки тисяч — ознака хибної прив'язки.</remarks>
    public const int CarryOverMaxResults = 50_000;

    /// <summary>Ключ каталогу причини: прогін не став актуальним, бо новіший уже актуальний.</summary>
    public const string SupersededByNewerKey = "jobs.calculationRunSupersededByNewer";

    /// <summary>Стеля вибірки результатів на один документ і період; понад неї — відмова (D2-05).</summary>
    /// <remarks>
    /// Рядків стільки, скільки виходів × речовин × рядків таблиці; десятки
    /// тисяч — уже ознака того, що прив'язку поставили на не ту таблицю.
    /// </remarks>
    public const int MaxResults = 50_000;

    /// <summary>Стеля читання актуальних результатів документа-періоду: <see cref="MaxResults"/>; тест знижує її через <c>readCeiling</c>, щоб не лити 50 тис. рядків у спільну тестову базу.</summary>
    private int Ceiling => readCeiling ?? MaxResults;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Прогін добирається за <c>Status = Current</c>, а не за максимальним
    /// <c>Id</c>. Прогін, який упав, лишає по собі частину рядків, і «останній
    /// за часом» показав би суміш: половина чисел від нової версії методології,
    /// половина від старої, і жодної ознаки на екрані.
    ///
    /// ⚠ Актуальні прогони беруться ОКРЕМИМ запитом (<see cref="CurrentRunIdsAsync"/>),
    /// а результати — за їхніми ідентифікаторами: прогонів на період може бути
    /// кілька (кожен документ перераховується окремо), тож «актуальний прогін
    /// періоду» — не одне число. Доти тут був <c>EXISTS</c> по кожному рядку, і
    /// він платив key lookup за кожен результат кожного минулого прогону (R5-Q1-02).
    /// Між двома запитами прогін може змінити актуальність — тоді читаються
    /// ПОВНІ результати попереднього прогону (результати не видаляються), а не суміш.
    ///
    /// ⛔ Перевага ДОКУМЕНТНОГО прогону над ПРОЄКТНИМ (третя хвиля UX-PASS R4,
    /// «CalculationRun ховає результати сусідніх документів»): відколи
    /// <c>CalculationRun.DocumentId</c> розрізняє область прогону,
    /// <c>SwitchCurrentRunAsync</c> документного прогону НЕ знімає
    /// актуальність із прогону всього проєкту (той рахує й ІНШІ документи,
    /// чию актуальність гасити не можна) — тож обидва можуть бути
    /// <c>Current</c> ОДНОЧАСНО для того самого документа. Без переваги нижче
    /// результати документа читалися б із ДВОХ прогонів разом — те саме
    /// подвоєння, від якого захищає <c>UX_CalculationRun_Current</c>. Коли для
    /// документа є ВЛАСНИЙ актуальний прогін, читаємо ЛИШЕ з нього; інакше —
    /// з актуального прогону всього проєкту, як і раніше (документ, що ще
    /// ніколи не мав власного прогону, — типовий і сьогоднішній випадок).
    ///
    /// ⛔ D2-05: понад <see cref="MaxResults"/> — ВІДМОВА (<c>ECR-CALC-0422</c>
    /// <c>resultsTooLarge</c>), а не мовчазне обрізання. Доти <c>Take(MaxResults)</c>
    /// віддавав перші 50 000 за <c>SourceRowKey</c>: хвіст рядків зникав із сітки
    /// (<c>CalculatedCellOverlay</c>), експорту Excel і сторінки результатів, а суми
    /// за кодом виходу ставали заниженими — без жодної ознаки. Симетрично до
    /// переносу (N2-04, <see cref="CarryOverMaxResults"/>). <c>Take(MaxResults + 1)</c> —
    /// найдешевший спосіб знати, що рядків БІЛЬШЕ за стелю, а не рівно стільки.
    /// </remarks>
    /// <exception cref="BusinessRuleException">Результатів документа за період більше за <see cref="MaxResults"/>.</exception>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CancellationToken ct)
        => ReadCurrentCoreAsync(documentId, periodKey, filter: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Q-17: той самий запит, що й <see cref="ReadCurrentAsync"/>, із трьома додатковими предикатами (екземпляр, код
    /// виходу, версія методології) на покриваючому індексі <c>IX_CalculationResult_DocRun</c> — вони лише відсікають
    /// рядки, ключ пошуку (<c>PeriodKey</c>, <c>DocumentId</c>, <c>CalculationRunId</c>) той самий. Код виходу
    /// порівнює CI-колація бази (<c>Latin1_General_100_CI_AS_SC</c>), як <c>ToUpperInvariant</c> у накладенні;
    /// накладення все одно повторює точну умову у памʼяті.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(
        long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return ReadCurrentCoreAsync(documentId, periodKey, filter, ct);
    }

    private async Task<IReadOnlyList<CalculationResultRow>> ReadCurrentCoreAsync(
        long documentId, int periodKey, CurrentResultFilter? filter, CancellationToken ct)
    {
        // ⛔ R5-Q1-02: спершу ідентифікатори актуальних прогонів (одиниці), далі seek
        // `IX_CalculationResult_DocRun (PeriodKey, DocumentId, CalculationRunId)` по кожному.
        // Доти `EXISTS` по прогону робив key lookup на КОЖЕН результат документа-періоду за ВСІ
        // минулі (Superseded) прогони: `IX_CalculationResult_Lookup` не містить `CalculationRunId`,
        // а ретенції результатів немає (ЗБР-1) — вартість GET зрізу росла з кожним перерахунком.
        if (filter is not null && (filter.OutputCodes.Count == 0 || filter.MethodologyVersionIds.Count == 0))
        {
            return [];
        }

        // ⛔ Q-17 (прибирання результатів неактуальних прогонів): прогони й рядки читаються ДВОМА запитами, і між
        // ними перемикання + прибирання могли б залишити читачу порожню або неповну множину (раніше рядки старого
        // прогону просто лишалися). Тому ідентифікатори актуальних прогонів перечитуються ПІСЛЯ рядків: збіглися -
        // рядки узгоджені з тією самою множиною; ні - ще до `ReadAttempts` спроб з новою множиною. Остання спроба
        // повертає прочитане як є (3 перемикання підряд за мілісекунди - не штатний режим).
        List<long> runIds = [];
        List<ResultProjection> rows = [];
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
            if (runIds.Count == 0)
            {
                return [];
            }

            rows = await ReadRowsAsync(documentId, periodKey, runIds, filter, ct).ConfigureAwait(false);

            var after = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
            if (runIds.Order().SequenceEqual(after.Order()))
            {
                break;
            }
        }

        if (rows.Count > Ceiling)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Результатів документа {documentId} за період {periodKey} більше за {Ceiling}: показати їх частково означало б показати хибні суми.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["max"] = Ceiling,
                });
        }

        return rows.ConvertAll(r => new CalculationResultRow(
            r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.TableInstanceId));
    }

    /// <summary>Скільки разів повторити читання актуальних результатів, якщо множина актуальних прогонів змінилась під час читання.</summary>
    private const int ReadAttempts = 3;

    private sealed record ResultProjection(
        int MethodologyVersionId,
        string? SourceRowKey,
        string OutputCode,
        decimal Value,
        int UnitId,
        long? SubstanceEntryId,
        long? TableInstanceId);

    private async Task<List<ResultProjection>> ReadRowsAsync(
        long documentId, int periodKey, List<long> runIds, CurrentResultFilter? filter, CancellationToken ct)
    {
        var query = db.CalculationResults
            .AsNoTracking()
            .Where(r => r.PeriodKey == periodKey
                        && r.DocumentId == documentId
                        && runIds.Contains(r.CalculationRunId));

        if (filter is not null)
        {
            var instanceIds = filter.TableInstanceIds.ToList();
            var outputs = filter.OutputCodes.ToList();
            var versions = filter.MethodologyVersionIds.ToList();
            query = query.Where(r => versions.Contains(r.MethodologyVersionId)
                                     && outputs.Contains(r.OutputCode)
                                     && (r.TableInstanceId == null || instanceIds.Contains(r.TableInstanceId.Value)));
        }

        return await query
            .OrderBy(r => r.SourceRowKey)
            .ThenBy(r => r.OutputCode)
            .ThenBy(r => r.TableInstanceId)
            .ThenBy(r => r.SubstanceEntryId)
            .Take(Ceiling + 1)
            .Select(r => new ResultProjection(
                r.MethodologyVersionId,
                r.SourceRowKey,
                r.OutputCode,
                r.Value,
                r.UnitId,
                r.SubstanceEntryId,
                r.TableInstanceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Один запит за прогоном без перевірки «актуальності»: прогін ще не став актуальним (його перемикають
    /// після всіх методологій), а читач — інша методологія цього ж прогону.
    /// </remarks>
    public async Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(
        long calculationRunId, long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.OutputCodes.Count == 0 || filter.MethodologyVersionIds.Count == 0)
        {
            return [];
        }

        var rows = await ReadRowsAsync(documentId, periodKey, [calculationRunId], filter, ct).ConfigureAwait(false);
        if (rows.Count > Ceiling)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Результатів прогону {calculationRunId} документа {documentId} за період {periodKey} більше за {Ceiling}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["max"] = Ceiling,
                });
        }

        return rows.ConvertAll(r => new CalculationResultRow(
            r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.TableInstanceId));
    }

    /// <inheritdoc />
    public async Task<CurrentRunProfile?> ReadCurrentRunProfileAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        var runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
        if (runIds.Count == 0)
        {
            return null;
        }

        var run = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => runIds.Contains(r.Id) && (r.PeriodKey ?? 0) == periodKey)
            .OrderByDescending(r => r.DocumentId != null)
            .ThenByDescending(r => r.Id)
            .Select(r => new { r.Id, r.FinishedAt, r.ModulesProfileJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return run is null ? null : new CurrentRunProfile(run.Id, run.FinishedAt, run.ModulesProfileJson);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: актуальні прогони документа — ОДИН запит на всі періоди (правило вибору — те саме, що й у
    /// <see cref="ReadCurrentRunProfileAsync"/>, у пам'яті на період), далі ОДИН запит профілів. Профіль періоду — прогін
    /// першим за тим самим порядком (документний, далі найбільший Id) серед прогонів, що належать саме цьому періоду.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, CurrentRunProfile>> ReadCurrentRunProfilesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, CurrentRunProfile>();
        var periods = periodKeys.Distinct().ToList();
        if (periods.Count == 0)
        {
            return result;
        }

        var current = await CurrentRunsOfDocumentAsync(documentId, ct).ConfigureAwait(false);
        var idsByPeriod = periods.ToDictionary(p => p, p => EffectiveRuns(current, documentId, p).Select(r => r.Id).ToList());
        var allIds = idsByPeriod.Values.SelectMany(x => x).Distinct().ToList();
        if (allIds.Count == 0)
        {
            return result;
        }

        var runs = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => allIds.Contains(r.Id))
            .Select(r => new { r.Id, r.DocumentId, PeriodKey = r.PeriodKey ?? 0, r.FinishedAt, r.ModulesProfileJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var period in periods)
        {
            var ids = idsByPeriod[period];
            var run = runs
                .Where(r => ids.Contains(r.Id) && r.PeriodKey == period)
                .OrderByDescending(r => r.DocumentId != null)
                .ThenByDescending(r => r.Id)
                .FirstOrDefault();
            if (run is not null)
            {
                result[period] = new CurrentRunProfile(run.Id, run.FinishedAt, run.ModulesProfileJson);
            }
        }

        return result;
    }

    /// <summary>
    /// Актуальні прогони, з яких читаються результати документа за період: ВЛАСНИЙ документний,
    /// а коли його для цього періоду немає — ще й прогін усього проєкту (UX-PASS R4).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період результатів.</param>
    /// <param name="excludeRunId">Прогін, який не вважається актуальним (новий прогін у переносі).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ R5-Q1-02: та сама вибірка, що доти жила в <c>EXISTS</c> по кожному рядку результатів, але
    /// окремим дешевим запитом: <c>UX_CalculationRun_Current</c> фільтрований за <c>Status = 'Current'</c>
    /// і веде <c>ProjectId</c>, тож прогонів тут одиниці. Прогін документа належить проєкту документа,
    /// а прогони без <c>DocumentId</c> інших проєктів результатів цього документа не мають — звуження
    /// до проєкту семантики не змінює.
    /// </remarks>
    private async Task<List<long>> CurrentRunIdsAsync(
        long documentId, int periodKey, long? excludeRunId, CancellationToken ct)
    {
        // Q-17: проєкт документа і актуальні прогони - ОДИН запит (док. не існує - прогонів нема, порожньо).
        var current = await CurrentRunsOfDocumentAsync(documentId, ct).ConfigureAwait(false);

        if (excludeRunId is { } excluded)
        {
            current.RemoveAll(r => r.Id == excluded);
        }

        return [.. EffectiveRuns(current, documentId, periodKey).Select(r => r.Id)];
    }

    /// <summary>Актуальні прогони проєкту документа: власні документні та прогони всього проєкту (усіх періодів).</summary>
    private Task<List<CurrentRunRow>> CurrentRunsOfDocumentAsync(long documentId, CancellationToken ct)
        => CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct);

    /// <summary>Правило вибору актуальних прогонів періоду — єдине в <see cref="CurrentRunSelection"/>.</summary>
    private static IEnumerable<CurrentRunRow> EffectiveRuns(
        IReadOnlyList<CurrentRunRow> current, long documentId, int periodKey)
        => CurrentRunSelection.Effective(current, documentId, periodKey);

    /// <summary>
    /// Резервує безперервний діапазон ідентифікаторів кроків трейсу й
    /// повертає перший.
    /// </summary>
    /// <remarks>
    /// ⛔ Тут стояло <c>MAX(Id)+1</c> без блокування, а вставка відбувається аж
    /// на <c>SaveChanges</c> у <c>CalculationOutputWriter</c>.
    /// <c>CalculationOrchestrator</c> виконує методології пакета паралельно,
    /// кожну — зі своїм <c>EcrDbContext</c>, і всі пишуть трейс того самого
    /// прогону в той самий <c>PeriodKey</c>: гілки читали однаковий MAX, і всі,
    /// крім першої, падали на <c>PK_CalculationStep</c> — разом із
    /// результатами своєї методології (<c>CalculationStepIdRaceTests</c>).
    /// <para>
    /// Власної послідовності в кроків немає, а нова — це міграція. Тому Id
    /// береться зі спільної <c>calc.CalculationResultSeq</c>: ключ кроку —
    /// <c>(PeriodKey, Id)</c> у своїй таблиці, і перетин значень із
    /// <c>calc.CalculationResult</c> нічого не ламає — потрібна лише
    /// унікальність серед кроків.
    /// </para>
    /// <para>
    /// ⚠ Кроки, записані до цієї зміни, мають Id від 1 (старий MAX+1), і
    /// послідовність про них не знає. MAX читається ДО резервування: усе, що
    /// видала послідовність раніше, менше за наш діапазон, тож
    /// «перше &gt; MAX» означає, що старих Id попереду немає. Інакше значення
    /// до MAX спалюються одним резервуванням — один раз на базу, далі
    /// послідовність завжди попереду.
    /// </para>
    /// <para>
    /// ⛔ D2-06: MAX — лише в партиції ПЕРІОДУ запису (<c>WHERE PeriodKey = @p</c>). Доти
    /// <c>MAX(Id)</c> ішов по всій <c>calc.CalculationStep</c>: <c>Id</c> не провідна колонка
    /// жодного індексу (<c>PK (PeriodKey, Id)</c>, таблиця партиціонована за <c>PeriodKey</c>), тож
    /// кожен запис трейсу (прив'язка × документ × період, з кожної гілки оркестратора) сканував
    /// усі партиції. Звуження коректне, бо унікальність потрібна лише в межах ключа
    /// <c>(PeriodKey, Id)</c>: старий Id іншого періоду з нашим не зіткнеться. Тепер це один
    /// seek у кінець діапазону PK. Міграції немає.
    /// </para>
    /// </remarks>
    /// <param name="periodKey">Період (партиція), у яку пишуться кроки.</param>
    /// <param name="count">Скільки Id потрібно.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<long> ReserveStepIdRangeAsync(int periodKey, int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        var legacyMax = await db.CalculationSteps
            .AsNoTracking()
            .Where(s => s.PeriodKey == periodKey)
            .Select(s => (long?)s.Id)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0;

        // Запас на провайдера без послідовностей — як у ReserveResultIdRangeAsync.
        if (!db.Database.IsSqlServer())
        {
            return legacyMax + 1;
        }

        var first = await SequenceRangeAsync(count, ct).ConfigureAwait(false);
        if (first > legacyMax)
        {
            return first;
        }

        await SequenceRangeAsync(legacyMax - first + 1, ct).ConfigureAwait(false);
        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }
}
