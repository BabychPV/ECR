// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Переносить зібрані точки <c>ext.RawDataPoint</c> у комірки документів
/// (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⛔ Запис іде через <b>той самий</b> <c>PatchCellsHandler</c>, що й правка
/// людини, під технічним записом <c>svc-integration</c>. Окремий «швидкий»
/// шлях запису не заводиться навмисно: другий шлях запису в комірки і є те,
/// що дало `A7-27` — там мапа колонок будувалася інакше, ніж на основному
/// шляху, і адресація розійшлася.
///
/// ⚠ Задача окрема і ставиться ПІСЛЯ успішного збору інтервалу — не при
/// відкритті документа (бюджет 400 мс) і не при поданні (запізно).
///
/// ⚠ Правила з `D-118`, і кожне з них про те, щоб не втратити дані мовчки:
/// <list type="table">
/// <item><term>період <c>Open</c>/<c>Grace</c></term><description>записати</description></item>
/// <item><term>період <c>Scheduled</c></term><description><b>не</b> писати і <b>не</b> журналювати: ще не відкритий, точки згорне перший прогін після відкриття</description></item>
/// <item><term>період закритий</term><description><b>не</b> писати; рядок у журналі покриття зі статусом <c>SkippedPeriodClosed</c></description></item>
/// <item><term>комірка правлена людиною</term><description><b>не</b> перезаписувати; <c>ConflictKeptManual</c></description></item>
/// <item><term>рядок змінювали під час запису, повтори вичерпано</term><description><c>SkippedWriteConflict</c></description></item>
/// <item><term>правило періоду вимагає підтвердження</term><description><b>не</b> писати; <c>SkippedNeedsConfirmation</c></description></item>
/// <item><term>обробник відхилив значення (коміркове правило <c>Error</c> тощо, F1-03)</term><description><b>не</b> писати цю комірку, решту — писати; <c>SkippedWriteConflict</c> з <c>coverageEvents.cellRejected</c></description></item>
/// <item><term>комірка порожня або від інтеграції</term><description>записати</description></item>
/// <item><term>період скінчився, згортка за часом покрила менше <see cref="MinPercentGood"/></term><description>записати (HU-13 Q2, варіант A) і подія <c>PartialCoverage</c> з часткою покриття</description></item>
/// <item><term>період скінчився, придатних точок поля немає</term><description><b>не</b> писати і <b>не</b> очищати; подія <c>SkippedNoData</c></description></item>
/// </list>
///
/// ⚠ HSE301 A4: записане (<c>Applied &gt; 0</c>) ставить автоперерахунок документа
/// за період (<see cref="ICalculationTrigger"/>) — один раз на прогін, у кінці.
/// <c>recalculation</c> необов'язковий лише для прямого конструювання в тестах
/// запису; контейнер його завжди передає (<c>// HSE301:A4</c> у <c>DependencyInjection</c>).
/// </remarks>
public sealed partial class MaterializeCollectedDataJob(
    EcrDbContext db,
    ICellPatcher patcher,
    ICoverageJournal coverage,
    IntegrationActor actor,
    ICalculationTrigger? recalculation = null,
    IClock? clock = null,
    ILogger<MaterializeCollectedDataJob>? logger = null,

    // Whether the installation keeps the values of ALL tables with months in columns once a year (the old flag).
    IMonthColumnRouter? monthRouter = null,

    // Values held back by an approved month: this job settles the cells it looked at and has nothing to write to.
    Application.Documents.Waiting.WaitingValueRecorder? waiting = null,

    // The same job again after a conflict at every attempt. `null` (a direct constructor in tests) — only the journal tells.
    IBackgroundJobScheduler? jobs = null,

    // What the newest folds came to. `null` (a direct constructor in tests) - a refresh folds each time.
    SourceFoldMarks? marks = null,

    // Numbers typed into a cell while another process did not know its binding. `null` (a direct constructor in tests) - not looked for.
    IFieldMapConversionStore? typedNumbers = null) : IMaterializeCollectedDataJob
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    // Of ONE run: the job is scoped, a new one for each run.
    private long? _mark;
    private bool _conflicts;

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "MaterializeCollectedDataJob: мапінг {MapId} (колонка {ColumnDefId}) не має колонки у версії періоду {PeriodKey} екземпляра {TableInstanceId} (B2, перенос «з місяця»): поле цьому періоду не пишеться.")]
    private static partial void LogColumnNotInPeriodVersion(ILogger logger, int mapId, int columnDefId, long tableInstanceId, int periodKey);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "MaterializeCollectedDataJob: сутність {SourceEntityId}, екземпляр {TableInstanceId}, період {PeriodKey}: проєкт в архіві або період перенесено в архів — запис пропущено (P6b).")]
    private static partial void LogArchivedPeriodSkipped(ILogger logger, int sourceEntityId, long tableInstanceId, int periodKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MaterializeCollectedDataJob: після збою пакета запису постановка перерахунку {Count} записаних документо-періодів теж не вдалась; кидається первинний збій.")]
    private static partial void LogRecalculationAfterFailure(ILogger logger, Exception exception, int count);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "MaterializeCollectedDataJob: values of source entity {SourceEntityId} were not written into document {DocumentId}, period {PeriodKey}; the other documents are written, and the job fails at the end")]
    private static partial void LogInstanceFailed(
        ILogger logger, Exception exception, int sourceEntityId, long documentId, int periodKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MaterializeCollectedDataJob: a batch of {Count} documents failed as a whole; they are written one by one")]
    private static partial void LogBatchFailed(ILogger logger, Exception exception, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MaterializeCollectedDataJob: source entity {SourceEntityId}: the documents that were not written could not be named in the coverage journal")]
    private static partial void LogNamesNotRead(ILogger logger, Exception exception, int sourceEntityId);

    private void LogArchivedPeriodSkipped(int sourceEntityId, long tableInstanceId, int periodKey)
        => LogArchivedPeriodSkipped(_logger, sourceEntityId, tableInstanceId, periodKey);

    private void LogColumnNotInPeriodVersion(int mapId, int columnDefId, long tableInstanceId, int periodKey)
        => LogColumnNotInPeriodVersion(_logger, mapId, columnDefId, tableInstanceId, periodKey);

    /// <summary>
    /// Поріг частки покриття згортки за часом, нижче якого значення неповне
    /// (HSE301 §4.1/§4.4: «частка покриття… дає статус <c>Partial</c>»).
    /// </summary>
    /// <remarks>
    /// ⚠ Той самий дефолт, що <c>ext.RowWindowMap.MinPercentGood</c> (95): окремої
    /// колонки порогу в мапінгу поля немає, а міграцію заради неї ця правка не робить.
    /// </remarks>
    public const decimal MinPercentGood = 95m;

    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "materialize-collected";

    /// <summary>
    /// Стеля точок на одне поле за період.
    /// </summary>
    /// <remarks>
    /// Півмільйона на поле — це вже не «період збору», а наслідок помилки
    /// конфігурації; переносити їх усі означало б покласти запис документів на
    /// час, коли з ними працюють.
    /// <para>
    /// ⛔ D16-03: стеля — на ПОЛЕ, не на сутність, і досягнута стеля НЕ обрізає
    /// хвіст мовчки. Раніше спільний <c>Take</c> за зростанням часу відрізав
    /// останні точки: <c>Last</c> брав не останню, <c>Sum</c> був занижений, і
    /// ніде про це не лишалося сліду. Тепер поле, що перевищило стелю, у комірку
    /// не пишеться зовсім (часткова сума — хибне число, а не «приблизне»), а в
    /// журналі покриття з'являється рядок <see cref="PointCeilingStatus"/>.
    /// </para>
    /// </remarks>
    // ✎ D-462: 600 000 — понад рік хвилинних точок (527 040 у високосний рік): річний період збору з хвилинним
    // тегом у не-місячній колонці не мусить упиратися в стелю. Пам'ять обмежена: рядок точки ~64 Б, ~40 МБ на поле,
    // поля згортаються по черзі; колонки місяців читають лише свій місяць.
    public const int MaxPoints = 600_000;

    /// <summary>Статус рядка журналу покриття, коли поле перевищило стелю точок.</summary>
    public const string PointCeilingStatus = CollectionCoverage.SkippedPointCeiling;

    /// <summary>Стеля точок на поле; змінюється лише тестами.</summary>
    /// <remarks>
    /// ⚠ Властивість, а не параметр конструктора: контейнер створює задачу за
    /// конструктором, і примітив у ньому або не розв'язався б, або вимагав би
    /// реєстрації заради тестів.
    /// </remarks>
    public int PointCeilingPerField { get; init; } = MaxPoints;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var task = MaterializePayload.Parse(payload);
        var periodKey = new PeriodKey(task.PeriodKey);

        // ⛔ P0: задача пише ВІД ІМЕНІ `svc-integration` (`IntegrationActor`).
        // Без цього входу `PatchCellsHandler` у фоні бачив анонімного
        // користувача (HTTP-запиту немає) і відмовляв `ECR-AUTH-0401` — у
        // проді матеріалізація не записувала жодної комірки.
        using var author = await actor.EnterAsync(ct).ConfigureAwait(false);

        // ⛔ Стан періоду перевіряється ОДИН раз і до роботи. Пізній збір за
        // закритий період не втрачається тихо: він лишається сирим, а в
        // журналі покриття з'являється причина.
        //
        // ⛔ D16-03: разом зі станом читаються МЕЖІ періоду і пояс проєкту —
        // згортка йде за періодом екземпляра, а не за вікном збору.
        //
        // ✎ P6b (project-window §7a #5): запит піднято ДО читання мапінгів (ті беруть таблицю з гарячого doc.TableInstance, і
        // для перенесеного періоду задача мовчки закінчувалась «мапінгів немає»); перевірки стану періоду — на своїх місцях
        // нижче. Тим самим запитом — чи проєкт архівовано/архівується або період ПЕРЕНЕСЕНО в архів
        // (останній завершений itg.ArchiveRun проєкту, що його покрив, — ToArchive). Відколи резолв екземпляра знаходить
        // архівні екземпляри, запис інтеграції за такий період уже не падає з 404 — пропуск тут явний: журнал + покриття.
        var period = await (
                from p in db.Periods.AsNoTracking()
                join project in db.Projects.AsNoTracking() on p.ProjectId equals project.Id
                where p.ProjectId == task.ProjectId && p.PeriodKeyValue == task.PeriodKey
                select new
                {
                    p.State,
                    p.PeriodStart,
                    p.PeriodEnd,
                    project.TimeZoneId,
                    project.Status,
                    project.IsArchiving,
                    LastArchiveDirection = db.ArchiveRuns
                        .Where(r => r.ProjectId == project.Id && r.Status == "Completed"
                                    && r.FromPeriodKey <= task.PeriodKey && r.ToPeriodKey >= task.PeriodKey)
                        .OrderByDescending(r => r.StartedAt)
                        .Select(r => r.Direction)
                        .FirstOrDefault(),
                    Waits = db.WaitingCellValues.Any(w => w.SourceEntityId == task.SourceEntityId),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var state = period?.State;

        // F425: a closed month may be open for some documents of the project; the others stay as they are.
        var openFor = state == PeriodState.Closed ? await DocumentsOpenForAsync(task.ProjectId, [task.PeriodKey], ct).ConfigureAwait(false) : null;

        if (period is not null
            && Application.Calculations.RecalculationWritePolicy.CheckProject(
                period.Status, period.IsArchiving, period.LastArchiveDirection == ArchiveRun.ToArchive)
            != Application.Calculations.RecalculationWriteDenial.None)
        {
            LogArchivedPeriodSkipped(task.SourceEntityId, task.TableInstanceId, task.PeriodKey);
            await coverage
                .RecordAsync(task.SourceEntityId, periodKey, CollectionCoverage.SkippedPeriodClosed,
                    CoverageDetails.PeriodNotOpen(PeriodState.Closed), ct)
                .ConfigureAwait(false);

            await progress.ReportKeyAsync(100, "jobs.materializePeriodClosed", ct).ConfigureAwait(false);
            return;
        }

        // Before any point is read: what another run finds waiting from now on, this run does not remove.
        _mark = period is { Waits: true } && waiting is not null ? await waiting.BeginAsync(ct).ConfigureAwait(false) : null;

        // One job for all documents of the table: which there are is read now, not when the job was enqueued. The first one
        // stands for the table below; the fold is the same for all of them.
        List<BoundInstance>? instances = null;
        if (task.TableDefId is { } wholeTable)
        {
            instances = await InstancesOfTableAsync(task, wholeTable, ct).ConfigureAwait(false);
            if (instances.Count == 0)
            {
                await progress.ReportKeyAsync(100, "jobs.materializeNoMappings", ct).ConfigureAwait(false);
                return;
            }

            task = task with { DocumentId = instances[0].DocumentId, TableInstanceId = instances[0].Id };
        }

        // ✎ D-603: прив'язки комірок до PI — власним шляхом і ДО мапінгів: таблиця може мати лише прив'язки (якір —
        // «сирий» мапінг без адресата), і ранні виходи гілки мапінгів нижче їх не мають зупиняти. Відмова за одиницями
        // прив'язок — разом із відмовою мапінгів (`ThrowIfUnitFailures`), після запису решти.
        _conflicts = false;
        var bound = period is null
            ? CellBindingRun.None
            : await MaterializeCellBindingsAsync(
                    task, period.State, period.PeriodStart, period.PeriodEnd, period.TimeZoneId, period.Waits, ct)
                .ConfigureAwait(false);

        await ComeAgainAfterConflictAsync(task, ct).ConfigureAwait(false);
        await progress.ReportKeyAsync(10, "jobs.materializeReadingMappings", ct).ConfigureAwait(false);

        // ⚠ Беруться лише МАТЕРІАЛІЗОВАНІ мапінги: `TargetRowKey IS NULL`
        // означає «точки лишаються сирими для звірки», і це легальний стан.
        //
        // ⛔ Суміжне D16-03: лише мапінги ТАБЛИЦІ цього екземпляра. Сутність
        // може живити кілька таблиць, і кожна отримує власну задачу
        // (`CollectionJob`); без звуження задача таблиці A несла й колонки
        // таблиці B, патчер повертав їх у `KeptManual`, і журнал покриття
        // щопрогону отримував хибний `ConflictKeptManual` «правка людини».
        // Видалені колонки своєї таблиці НЕ відсіюються тут навмисно: це
        // справжня помилка конфігурації, і патчер про неї звітує.
        // RS (Q5): задача, що вказує на екземпляр КОПІЇ аркуша, мапінгів не отримує — нічого не пише.
        var instanceTable = db.TableInstances
            .OriginalOnly()
            .Where(t => t.Id == task.TableInstanceId && t.PeriodKeyValue == task.PeriodKey)
            .Select(t => t.TableDefId);

        // ⛔ B2 (знахідка 16): екземпляр періоду «до X» живе на таблиці СТАРОЇ версії, а мапінг після переносу «з місяця X»
        // — на колонці нової. Такий мапінг теж належить екземпляру (та сама таблиця іншої версії, а версія мапінгу в шкалі
        // проєкту починається пізніше за період) — тією самою командою; колонку версії екземпляра дає MappingTargetResolver.
        var correspondences = MappingTargetResolver.Correspondences(db);
        var rows = await (
                from m in db.EntityFieldMaps.AsNoTracking()
                where m.SourceEntityId == task.SourceEntityId
                      && m.IsActive
                      && m.TargetRowKey != null
                      && m.TargetColumnDefId != null
                from c in db.ColumnDefs.AsNoTracking()
                where c.Id == m.TargetColumnDefId
                from table in instanceTable
                where c.TableDefId == table
                      || correspondences.Any(k => k.MapTableDefId == c.TableDefId
                                                  && k.TableDefId == table
                                                  && db.ProjectTemplateVersions.Any(v => v.ProjectId == task.ProjectId
                                                                                         && v.TemplateVersionId == k.MapVersionId
                                                                                         && v.FromPeriodKey > task.PeriodKey))
                select new { Map = m, ColumnTable = c.TableDefId, InstanceTable = table })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Пара таблиць може знайтися і шляхом, і перейменуванням — мапінг один.
        rows = [.. rows.DistinctBy(r => r.Map.Id)];
        var maps = rows.Select(r => r.Map).ToList();
        if (maps.Count == 0)
        {
            ThrowIfFailed(bound.Failure, bound.UnitFailures);
            await progress.ReportKeyAsync(100, "jobs.materializeNoMappings", ct).ConfigureAwait(false);
            return;
        }

        // Колонка-ціль кожного мапінгу в ТАБЛИЦІ ЕКЗЕМПЛЯРА: на звичайному шляху — сама колонка мапінгу (без звернень).
        var targets = maps.ToDictionary(m => m.Id, m => m.TargetColumnDefId!.Value);
        var foreign = rows.Where(r => r.ColumnTable != r.InstanceTable).ToList();
        if (foreign.Count > 0)
        {
            var resolved = await new MappingTargetResolver(db)
                .MapColumnsAsync([.. foreign.Select(r => r.Map.TargetColumnDefId!.Value)], foreign[0].InstanceTable, task.DocumentId, ct)
                .ConfigureAwait(false);
            foreach (var row in foreign)
            {
                if (resolved.TryGetValue(row.Map.TargetColumnDefId!.Value, out var column))
                {
                    targets[row.Map.Id] = column.ColumnDefId;
                }
                else
                {
                    // Колонки немає у версії періоду (додана новою версією): поле цьому екземпляру не пишеться — не помилка.
                    targets.Remove(row.Map.Id);
                    maps.Remove(row.Map);
                    LogColumnNotInPeriodVersion(row.Map.Id, row.Map.TargetColumnDefId!.Value, task.TableInstanceId, task.PeriodKey);
                }
            }

            if (maps.Count == 0)
            {
                ThrowIfFailed(bound.Failure, bound.UnitFailures);
                await progress.ReportKeyAsync(100, "jobs.materializeNoMappings", ct).ConfigureAwait(false);
                return;
            }
        }

        // ⛔ Суміжне D16-03: `Scheduled` — не «закритий». Період ще не відкрито
        // (`OpenOffsetDays > 0` або задача станів ще не пройшла), збір не
        // пізній, і нічого не втрачається: точки лежать у `ext.RawDataPoint`,
        // а згортка йде за межами ПЕРІОДУ, тож перший прогін після відкриття
        // згорне їх усі. Тут стояв `SkippedPeriodClosed` «пізній збір
        // лишається сирим» — хибний рядок у журналі покриття щопрогону.
        if (state is PeriodState.Scheduled)
        {
            ThrowIfFailed(bound.Failure, bound.UnitFailures);
            await progress
                .ReportKeyAsync(
                    100,
                    "jobs.materializeDone",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["applied"] = "0",
                        ["keptManual"] = "0",
                        ["overCeiling"] = "0",
                    },
                    ct)
                .ConfigureAwait(false);
            return;
        }

        if (openFor?.GetValueOrDefault(task.PeriodKey) is { } documents)
        {
            var open = (instances ?? [new BoundInstance(task.TableInstanceId, task.DocumentId, task.PeriodKey)]).FindAll(i => documents.Contains(i.DocumentId));
            if (open.Count > 0)
            {
                state = DocumentPeriodReopenRule.Apply(PeriodState.Closed, documentReopened: true);
                instances = instances is null ? null : open;
                task = task with { DocumentId = open[0].DocumentId, TableInstanceId = open[0].Id };
            }
        }

        if (period is null || !MonthsOpenForDocument.TakesNumbers(state))
        {
            // ✎ D-603: рядок за цей період уже лишила гілка прив'язок — другий був би дублем.
            if (!bound.PeriodClosedRecorded)
            {
                await coverage
                    .RecordAsync(task.SourceEntityId, periodKey, CollectionCoverage.SkippedPeriodClosed,
                        CoverageDetails.PeriodNotOpen(state), ct)
                    .ConfigureAwait(false);
            }

            ThrowIfFailed(bound.Failure, bound.UnitFailures);
            await progress.ReportKeyAsync(100, "jobs.materializePeriodClosed", ct).ConfigureAwait(false);
            return;
        }

        await progress.ReportKeyAsync(30, "jobs.materializeFolding", ct).ConfigureAwait(false);

        var zone = SiteTimeZone.Create(period.TimeZoneId).ToTimeZoneInfo();

        // ⛔ D-462 (річні періоди з місяцями в колонках): колонка місяця m згортає точки лише МІСЯЦЯ m усередині
        // періоду, а не всього періоду. Доти мапінг на `M3` річного періоду отримував суму за рік. Місяць поза
        // періодом (колонка M11 місячного екземпляра жовтня) — не комірка цього періоду: не пишеться й не
        // очищується (з Q-17 її пише період-власник). Один запит на всі колонки-адресати.
        var targetIds = targets.Values.Distinct().ToList();
        var months = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => targetIds.Contains(c.Id) && c.IsMonthColumn && c.MonthNumber != null)
            .Select(c => new { c.Id, c.MonthNumber })
            .ToDictionaryAsync(c => c.Id, c => (int)c.MonthNumber!.Value, ct)
            .ConfigureAwait(false);

        // ⛔ D-463: правило вікна — `Period.FoldBounds`, те саме, яким «Звідки це значення» показує точки комірки.
        Domain.Entities.Documents.Period.UtcRange? RangeOf(EntityFieldMap map)
            => Domain.Entities.Documents.Period.FoldBounds(
                period.PeriodStart,
                period.PeriodEnd,
                months.TryGetValue(targets[map.Id], out var month) ? month : null,
                zone);

        // ⛔ D2-02: неповне покриття й «немає даних» сигналізуються лише ПІСЛЯ
        // кінця періоду — у відкритому місяці хвіст без точок природний, і подія
        // щопрогону була б шумом. Без годинника (пряме конструювання в старих
        // тестах) кінець невідомий — подій немає; контейнер годинник завжди дає.
        var now = clock?.UtcNow;

        var folded = await AggregateAsync(task, maps, targets, RangeOf, now, ct).ConfigureAwait(false);
        await NameDoubleMappingsAsync(task, folded.Doubles, ct).ConfigureAwait(false);
        var shares = await SharedByDocumentAsync(
                task, instances ?? [new BoundInstance(task.TableInstanceId, task.DocumentId, task.PeriodKey)],
                folded, maps, targets, months, zone, ct)
            .ConfigureAwait(false);
        var (_, overCeiling, unitFailures, _, noData, _) = folded;
        List<PartialField> partial = [.. shares.SelectMany(s => s.Folded.Partial).DistinctBy(p => p.MapId)];

        // ⛔ D2-02 (HU-13 Q2, варіант A): часткове число ЗАПИСАНО, але не мовчки —
        // подія з часткою покриття; поле без придатних точок НЕ записано й не
        // очищено (HSE301 §4.1: «даних не було» ≠ 0) — подія, що в комірці може
        // лишатися значення попереднього прогону.
        if (partial.Count > 0 || noData.Count > 0)
        {
            await coverage
                .RecordManyAsync(
                    [
                        .. partial.Select(p => new CoverageEvent(
                            task.SourceEntityId, periodKey, CollectionCoverage.PartialCoverage,
                            CoverageDetails.PartialCoverage(p.Field, p.MapId, p.PercentGood, MinPercentGood))),
                        .. noData.Select(n => new CoverageEvent(
                            task.SourceEntityId, periodKey, CollectionCoverage.SkippedNoData,
                            CoverageDetails.NoData(n.Field, n.MapId))),
                    ],
                    ct)
                .ConfigureAwait(false);
        }

        if (period.Waits)
        {
            await SettleNoDataAsync(
                    task,
                    instances ?? [new BoundInstance(task.TableInstanceId, task.DocumentId, task.PeriodKey)],
                    [.. maps.Where(m => noData.Any(n => n.MapId == m.Id)).Select(m => (m, targets[m.Id]))],
                    zone,
                    ct)
                .ConfigureAwait(false);
        }

        // ⛔ Перевищена стеля — не мовчки: рядок у журнал покриття, як і решта
        // причин «зібрано, але не записано» (`D-118`).
        if (overCeiling.Count > 0)
        {
            await coverage
                .RecordManyAsync(
                    [.. overCeiling.Select(field => new CoverageEvent(
                        task.SourceEntityId, periodKey, PointCeilingStatus,
                        CoverageDetails.PointCeiling(field, PointCeilingPerField)))],
                    ct)
                .ConfigureAwait(false);
        }

        if (shares.TrueForAll(s => s.Folded.Values.Count == 0))
        {
            ThrowIfFailed(bound.Failure, [.. unitFailures, .. bound.UnitFailures]);
            await progress.ReportKeyAsync(100, "jobs.materializeNoPoints", ct).ConfigureAwait(false);
            return;
        }

        await progress.ReportKeyAsync(60, "jobs.materializeWriting", ct).ConfigureAwait(false);

        var source = await SourceCodeAsync(task.SourceEntityId, ct).ConfigureAwait(false);   // named in the journal of changes, in every document
        shares = [.. shares.Select(s => (s.Instances, s.Folded with { Values = [.. s.Folded.Values.Select(c => c with { Source = source, Waiting = c.Waiting is { } brings ? brings with { Mark = _mark } : null })] }))];

        _conflicts = false;
        if (instances is { Count: > 1 })
        {
            await WriteTableAsync(
                    task, shares, bound.Failure, [.. unitFailures, .. bound.UnitFailures], overCeiling.Count, progress, ct)
                .ConfigureAwait(false);
            return;
        }

        IntegrationWriteResult written;
        List<RejectedCell> rejected;
        try
        {
            (written, rejected) = await WriteAsync(task, periodKey, shares[0].Folded.Values, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (instances is not null && !ct.IsCancellationRequested)
        {
            throw await NotWrittenAsync(task, [(instances[0], ex)], ct).ConfigureAwait(false);
        }

        _conflicts = written.WriteConflicts is { Count: > 0 };
        if (_conflicts)
        {
            _busy.Add(task.TableInstanceId);
        }

        await ComeAgainAfterConflictAsync(task, ct).ConfigureAwait(false);

        // ⛔ Конфлікт із правкою людини НЕ мовчазний: людина виправила навмисно,
        // і інтеграція не має права це стерти — але й приховати факт теж.
        //
        // ⛔ Q-170 (аудит фази 2, продуктивність): ОДИН пакетний запис на всі
        // конфлікти замість `RecordAsync` (власний `SaveChangesAsync`) у
        // циклі на кожен.
        //
        // ⛔ Три причини «не записано» — три РІЗНІ статуси. Доти вичерпані
        // повтори і комірки під підтвердженням теж ішли як `ConflictKeptManual`
        // «має правку людини» — неправда в журналі, людина їх не правила; до
        // того ж `ConflictKeptManual` свідомо поза зведенням сповіщень, тож
        // незаписані дані губилися й там.
        // • `ConflictKeptManual` — лише справжня правка людини; дії не треба.
        // • `SkippedWriteConflict` — рядок змінювали під час запису, повтори
        //   вичерпано; наступний прогін спробує знову.
        // • `SkippedNeedsConfirmation` — правило періоду `AllowWithConfirmation`
        //   (`ФВ-2.16`): підтвердження — дія людини, інтеграція його не дає.
        var events = new List<CoverageEvent>();

        if (written.KeptManual.Count > 0)
        {
            events.Add(new CoverageEvent(
                task.SourceEntityId, periodKey, CollectionCoverage.ConflictKeptManual, CoverageDetails.KeptManual(written.KeptManual)));
        }

        events.AddRange((written.WriteConflicts ?? []).Select(cell => new CoverageEvent(
            task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict,
            CoverageDetails.WriteConflict(cell))));

        events.AddRange((written.AwaitingConfirmation ?? []).Select(cell => new CoverageEvent(
            task.SourceEntityId, periodKey, CollectionCoverage.SkippedNeedsConfirmation,
            CoverageDetails.NeedsConfirmation(cell))));

        // ⛔ F1-03 (аудит 9): значення, яке обробник відхилив (коміркове правило `Error`,
        // ECR-CELL-0422 validationBlocked тощо), — не мовчки і не аварія задачі: людина
        // його не правила, наступний прогін спробує знову — той самий статус, яким синк
        // подій журналює відхилену подію (`SourceEventSyncJob`, `EventWriteFailed`).
        // ⛔ D-462 (Q-17, варіант A): комірки колонок закритого періоду-власника (якоря року) не записано, решту —
        // записано; кожна — подія `SkippedPeriodClosed` з коміркою й періодом, без значення.
        events.AddRange((written.SkippedClosedPeriod ?? []).Select(cell => new CoverageEvent(
            task.SourceEntityId, periodKey, CollectionCoverage.SkippedPeriodClosed,
            CoverageDetails.OwnerPeriodClosed(cell))));

        // fx-integration-approved-month: a shared value of a year with an approved month is not written, and not silently.
        events.AddRange((written.SkippedApprovedMonth ?? []).Select(skip => new CoverageEvent(
            task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict, CoverageDetails.ApprovedMonth(skip))));

        events.AddRange(rejected.Select(cell => new CoverageEvent(
            task.SourceEntityId, periodKey, CollectionCoverage.SkippedWriteConflict,
            CoverageDetails.CellRejected(cell.Cell, cell.Code))));

        if (events.Count > 0)
        {
            await coverage.RecordManyAsync(events, ct).ConfigureAwait(false);
        }

        // ⛔ HSE301 A4 (V-5): нові числа в комірках — перерахунок методологій.
        // ОДИН виклик на прогін, після всього запису, і ДО відмови за одиницями:
        // записані поля вже в документі, і відмова задачі за іншим мапінгом не
        // скасовує того, що їх треба перерахувати. Нуль записаного — нуль задач.
        // Закритий період сюди не доходить (гілка стану вище), а тригер
        // перевіряє правило вдруге (`RecalculationWritePolicy`).
        if (written.Applied > 0 && recalculation is not null)
        {
            var taken = await SourceDocumentChangeHook
                .MonthsTakenAsync(db, [.. shares[0].Folded.Values.Where(c => c.Value is null).Select(c => c.ColumnDefId)], ct).ConfigureAwait(false);
            await recalculation.RequestAsync(task.DocumentId, periodKey, taken, ct).ConfigureAwait(false);
            await patcher.RecalculationQueuedAsync(ct).ConfigureAwait(false);
        }
        else if (written.Applied == 0)
        {
            await RequestOwedAsync(task.ProjectId, [new CalculationTarget(task.DocumentId, periodKey)], ct).ConfigureAwait(false);
        }

        // ⛔ Після запису решти: несумісна одиниця одного мапінгу не зупиняє
        // перенесення інших полів, але й не губиться — задача завершується
        // відмовою з переліком (журнал задач, сповіщення `JobFailed`).
        ThrowIfFailed(bound.Failure, [.. unitFailures, .. bound.UnitFailures]);

        await progress
            .ReportKeyAsync(
                100,
                "jobs.materializeDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["applied"] = written.Applied.ToString(CultureInfo.InvariantCulture),
                    ["keptManual"] = written.KeptManual.Count.ToString(CultureInfo.InvariantCulture),
                    ["overCeiling"] = overCeiling.Count.ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>The documents for which closed months are open, by month; a month without any is not there.</summary>
    private async Task<Dictionary<int, HashSet<long>>> DocumentsOpenForAsync(int projectId, List<int> closed, CancellationToken ct)
        => closed.Count == 0
            ? []
            : (await db.OpenForDocument((clock ?? new SystemClock()).UtcNow)
                .Where(x => closed.Contains(x.PeriodKeyValue) && db.Documents.Any(d => d.Id == x.DocumentId && d.ProjectId == projectId))
                .Select(x => new { x.PeriodKeyValue, x.DocumentId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(x => x.PeriodKeyValue)
            .ToDictionary(g => g.Key, g => g.Select(x => x.DocumentId).ToHashSet());

    /// <summary>Table instances of all documents of the project and period, sheet originals only (RS, Q5).</summary>
    private async Task<List<BoundInstance>> InstancesOfTableAsync(MaterializeTask task, int tableDefId, CancellationToken ct)
        => await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.TableDefId == tableDefId && t.PeriodKeyValue == task.PeriodKey
                join d in db.Documents.AsNoTracking() on t.DocumentId equals d.Id
                where d.ProjectId == task.ProjectId
                orderby t.Id
                select new BoundInstance(t.Id, t.DocumentId, t.PeriodKeyValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Writes the folded values into every document of the table, one document independently of another.</summary>
    /// <remarks>
    /// The same write and the same events as for the cell bindings (<see cref="WriteInstancesAsync"/>): a refusal belongs to
    /// its document, the recalculation is asked for the documents that got new numbers. A failure of one document does not
    /// lose the others: the job fails at its end with the documents named, and the queue tries again.
    /// </remarks>
    private async Task WriteTableAsync(
        MaterializeTask task,
        List<(IReadOnlyList<BoundInstance> Instances, Aggregation Folded)> shares,
        Exception? bindingsFailure,
        IReadOnlyList<string> unitFailures,
        int overCeiling,
        IJobProgress progress,
        CancellationToken ct)
    {
        var (applied, kept, failure) = await WriteInstancesAsync(
                task,
                [.. shares.Where(s => s.Folded.Values.Count > 0)
                    .SelectMany(s => s.Instances.Select(i => new InstanceCells(i, s.Folded.Values)))],
                ct,
                [.. shares.Where(s => s.Folded.Values.Count == 0)
                    .SelectMany(s => s.Instances.Select(i => new CalculationTarget(i.DocumentId, new PeriodKey(i.PeriodKey))))])
            .ConfigureAwait(false);

        await ComeAgainAfterConflictAsync(task, ct).ConfigureAwait(false);
        ThrowIfFailed(failure ?? bindingsFailure, unitFailures);

        await progress
            .ReportKeyAsync(
                100,
                "jobs.materializeDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["applied"] = applied.ToString(CultureInfo.InvariantCulture),
                    ["keptManual"] = kept.ToString(CultureInfo.InvariantCulture),
                    ["overCeiling"] = overCeiling.ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Пише згорнуті значення одним батчем; якщо обробник відхилив батч ЦІЛКОМ вердиктом про
    /// дані, — розводить по одній комірці й повертає відхилені окремо.
    /// </summary>
    /// <remarks>
    /// ⛔ F1-03 (аудит 9): <c>PatchCellsHandler</c> відхиляє весь запит, якщо хоч одна комірка
    /// не проходить коміркове правило <c>Error</c> (<c>ECR-CELL-0422</c> <c>validationBlocked</c>).
    /// Матеріалізація шле в одному батчі ВСІ поля сутності в таблиці, тож один сплеск датчика
    /// понад правило зупиняв запис решти полів, а задача падала без повтору й без подій
    /// покриття. Той самий прийом, що <c>RowWindowFetchJob.WriteOneByOneAsync</c> (L3-02) і
    /// <c>SourceEventSyncJob.WriteGroupAsync</c>: решта полів лягає, винне — у журнал покриття.
    ///
    /// ⚠ Не розводяться: <see cref="AccessDeniedException"/> (період закрили між перевіркою й
    /// записом — повторювати поштучно нема чого) і транзієнтні коди
    /// (<see cref="JobRetryPolicy.TransientRuleCodes"/>, напр. архівування): задача падає й
    /// повторюється, як і раніше, а не записує «відхилено» для кожного поля.
    /// </remarks>
    private async Task<(IntegrationWriteResult Written, List<RejectedCell> Rejected)> WriteAsync(
        MaterializeTask task, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, CancellationToken ct)
    {
        try
        {
            var whole = await patcher
                .ApplyIntegrationAsync(task.DocumentId, task.TableInstanceId, periodKey, cells, ct)
                .ConfigureAwait(false);
            return (whole, []);
        }
        catch (Exception ex) when (IsRefusalOfCells(ex))
        {
            return await AfterRefusalAsync(task, periodKey, cells, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Відмова запису, яку задача розбирає сама (вердикт про дані або поданий аркуш), а не збій.</summary>
    private static bool IsRefusalOfCells(Exception ex)
        => IsCellVerdict(ex) || (ex is AccessDeniedException denied && IsSheetLocked(denied));

    /// <summary>
    /// Наслідок відмови запису екземпляра (<see cref="IsRefusalOfCells"/>): поданий аркуш — усі комірки відхилено;
    /// вердикт про дані — комірки по одній. Спільне для поштучного й пакетного запису (D-603).
    /// </summary>
    private async Task<(IntegrationWriteResult Written, List<RejectedCell> Rejected)> AfterRefusalAsync(
        MaterializeTask task, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, Exception refusal, CancellationToken ct)
    {
        if (!IsCellVerdict(refusal) && refusal is AccessDeniedException locked)
        {
            // ⛔ D-462: аркуш подано / затверджено — запис інтеграції відхиляється ЦІЛКОМ, і це не збій задачі (доти
            // задача падала й повторювалась із листом JobFailed на кожен збір). Кожна комірка — подія
            // `cellRejected` із кодом; комірки наздоженуть сирий шар, коли аркуш повернуть у роботу
            // (`SheetMaterializationTrigger`). Перерахунку немає: нічого не записано.
            return (new IntegrationWriteResult(0, []), [.. cells.Select(c => new RejectedCell(
                $"{c.RowKey}:{c.ColumnDefId.ToString(CultureInfo.InvariantCulture)}", locked.ErrorCode))]);
        }

        var applied = 0;
        var kept = new List<string>();
        var awaiting = new List<string>();
        var conflicts = new List<string>();
        var closed = new List<string>();
        var approved = new List<ApprovedMonthSkip>();
        var refused = new List<(IntegrationCellValue Cell, string Code)>();

        foreach (var cell in cells)
        {
            try
            {
                var one = await patcher
                    .ApplyIntegrationAsync(task.DocumentId, task.TableInstanceId, periodKey, [cell], ct)
                    .ConfigureAwait(false);

                applied += one.Applied;
                kept.AddRange(one.KeptManual);
                awaiting.AddRange(one.AwaitingConfirmation ?? []);
                conflicts.AddRange(one.WriteConflicts ?? []);
                closed.AddRange(one.SkippedClosedPeriod ?? []);
                approved.AddRange(one.SkippedApprovedMonth ?? []);
            }
            catch (Exception ex) when (IsCellVerdict(ex))
            {
                refused.Add((cell, JobRetryPolicy.ErrorCodeOf(ex)));
            }
        }

        // Комірка в журналі — `rowKey:columnCode`, як у решти подій патчера.
        var columnIds = refused.Select(r => r.Cell.ColumnDefId).Distinct().ToList();
        var codes = columnIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.ColumnDefs
                .AsNoTracking()
                .Where(c => columnIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Code })
                .ToDictionaryAsync(c => c.Id, c => c.Code, ct)
                .ConfigureAwait(false);

        var rejected = refused
            .Select(r => new RejectedCell(
                $"{r.Cell.RowKey}:{codes.GetValueOrDefault(r.Cell.ColumnDefId, r.Cell.ColumnDefId.ToString(CultureInfo.InvariantCulture))}",
                r.Code))
            .ToList();

        return (new IntegrationWriteResult(applied, kept, awaiting, conflicts, SkippedClosedPeriod: closed, SkippedApprovedMonth: approved), rejected);
    }

    /// <summary>Відмова через затверджений аркуш (причина відмови в подробицях — ім'я причини обробника).</summary>
    private static bool IsSheetLocked(AccessDeniedException ex)
        => ex.Details?.GetValueOrDefault("reason") is "DocumentSubmitted" or "DocumentApproved";

    /// <summary>Вердикт обробника про дані, а не збій чи «зараз недоступно».</summary>
    private static bool IsCellVerdict(Exception ex)
        => ex is DomainException
           || (ex is BusinessRuleException rule && !JobRetryPolicy.TransientRuleCodes.Contains(rule.ErrorCode));

    /// <summary>Значення, яке обробник відхилив і яке не записано.</summary>
    /// <param name="Cell"><c>rowKey:columnCode</c>.</param>
    /// <param name="Code">Код відмови з каталогу.</param>
    private sealed record RejectedCell(string Cell, string Code);

    /// <summary>
    /// Причина відмови мапінгу, чий період містить точки в іншій одиниці джерела, ніж оголошує мапінг (X3-02):
    /// зібрати період заново (ручний збір з початку періоду). Мовонейтральний код (Y4-05).
    /// </summary>
    public const string MixedSourceUnitsReason = "mixedSourceUnits";

    /// <summary>Fails the job after everything else is written: documents not written first, then units that do not convert.</summary>
    private static void ThrowIfFailed(Exception? failure, IReadOnlyList<string> unitFailures)
    {
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        ThrowIfUnitFailures(unitFailures);
    }

    /// <summary>Відмова задачі, якщо значення хоч одного мапінгу не переводиться в цільову одиницю.</summary>
    /// <param name="unitFailures">Опис кожного такого мапінгу.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-UOM-0422</c> <c>boundaryConversionFailed</c>.</exception>
    private static void ThrowIfUnitFailures(IReadOnlyList<string> unitFailures)
    {
        if (unitFailures.Count == 0)
        {
            return;
        }

        var list = string.Join("; ", unitFailures);
        var details = list.Length > CollectionCoverage.MaxDetailsLength ? list[..CollectionCoverage.MaxDetailsLength] : list;

        throw new BusinessRuleException(
            ErrorCodes.UnitDimensionMismatch,
            $"Значення {unitFailures.Count.ToString(CultureInfo.InvariantCulture)} мапінгів не переведено "
            + $"в цільову одиницю й не записано: {details}",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-UOM-0422.boundaryConversionFailed",
                ["count"] = unitFailures.Count.ToString(CultureInfo.InvariantCulture),
                ["fields"] = details,
            });
    }

    /// <summary>Code of the source, for the journal of changes.</summary>
    private Task<string?> SourceCodeAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities.AsNoTracking().Where(e => e.Id == sourceEntityId).Select(e => e.Code).FirstOrDefaultAsync(ct);

    /// <summary>Згортає сирі точки ПЕРІОДУ екземпляра в одне значення на мапінг.</summary>
    /// <param name="task">Завдання.</param>
    /// <param name="maps">Матеріалізовані мапінги сутності.</param>
    /// <param name="targets">Мапінг → колонка-ціль у таблиці екземпляра (B2: для періоду «до X» — колонка старої версії).</param>
    /// <param name="rangeOf">
    /// Діапазон згортки мапінгу в UTC, <c>[початок, кінець)</c>: період екземпляра або місяць колонки місяця всередині
    /// нього (D-462); <c>null</c> — колонка не належить цьому періоду.
    /// </param>
    /// <param name="now">Годинник; діапазон, що скінчився, дає події неповного покриття й відсутності даних (D2-02).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Значення для запису, поля понад стелю точок, неповне покриття і поля без даних.</returns>
    /// <remarks>
    /// ⛔ D16-03: точки беруться за межами ПЕРІОДУ — усі, що є в
    /// <c>ext.RawDataPoint</c>, — а не за вікном збору <c>task.FromUtc/ToUtc</c>.
    /// Вікно лише вирішує, які періоди зачеплено (<c>CollectionJob</c>). Згортка
    /// за вікном давала «Sum за місяць» = сума останніх 7 діб, одне й те саме
    /// число в кожен відкритий період і точки сусіднього місяця через межу.
    ///
    /// ⚠ Окремий запит на кожне поле: стеля — на поле, і спільний <c>Take</c>
    /// на всі поля віддав би один щільний тег за рахунок решти.
    /// </remarks>
    private async Task<Aggregation> AggregateAsync(
        MaterializeTask task,
        List<EntityFieldMap> maps,
        Dictionary<int, int> targets,
        Func<EntityFieldMap, Domain.Entities.Documents.Period.UtcRange?> rangeOf,
        DateTime? now,
        CancellationToken ct)
    {
        var result = new CellWinners(maps.Count);
        var partial = new List<PartialField>();
        var noData = new List<NoDataField>();
        var overCeiling = new List<string>();
        var unitFailures = new List<string>();
        var ceiling = PointCeilingPerField;
        UnitCatalogSnapshot? units = null;

        // ⚠ Згортка — на пару «поле + діапазон»: колонки місяців річного періоду мають власні діапазони (D-462).
        foreach (var group in maps.GroupBy(m => (Field: m.SourceField, Range: rangeOf(m))))
        {
            if (group.Key.Range is not { } period)
            {
                continue;
            }

            var field = group.Key.Field;
            var fieldMaps = group.ToList();

            // ⛔ D2-02: неповне покриття й «немає даних» — лише ПІСЛЯ кінця діапазону (див. ExecuteAsync).
            var ended = now is { } at && at >= period.EndUtc;

            // ⚠ Згортка за часом бачить і точки без числа (погана якість, текст):
            // вони роблять прогалиною відрізки, що на них спираються. Згортки
            // точок бачать лише точки з числом (непридатні за якістю відсіює
            // `PeriodFold`), тож і стеля для них та сама.
            var needsTime = fieldMaps.Any(m => CollectedFold.IsTimeFold(m.Aggregation));

            // ⚠ `Take(ceiling + 1)`: зайва точка — єдиний дешевий спосіб знати,
            // що ряд ДОВШИЙ за стелю, а не рівно такий.
            // ⛔ D-463: читання, межі й згортка — `CollectedFold`, ті самі, що в «Звідки це значення».
            var inside = await CollectedFold
                .LoadInsideAsync(db, task.SourceEntityId, field, period, needsTime, ceiling + 1, ct)
                .ConfigureAwait(false);

            if (inside.Count > ceiling)
            {
                overCeiling.Add(field);
                continue;
            }

            // ⛔ HSE301 §4.1: значення на межах періоду інтерполюються з останньої
            // точки ДО нього й першої НА чи ПІСЛЯ кінця.
            var bounds = needsTime
                ? await CollectedFold.LoadBoundsAsync(db, task.SourceEntityId, field, period, ct).ConfigureAwait(false)
                : default;

            // ⛔ Y1-01: межова точка старої одиниці джерела переводиться в оголошену — для
            // цього потрібен довідник, навіть коли самій згортці він не потрібен.
            if (fieldMaps.Any(m => CollectedFold.IsTimeFold(m.Aggregation) && CollectedFold.HasForeignEdge(bounds, m.SourceUnitId)))
            {
                units ??= await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false);
            }

            // ✎ Аудит 31.10 (G4): порожнє вікно очищує комірку лише тоді, коли його точки справді видаляли (D-462);
            // запит — лише для порожнього вікна.
            var removed = inside.Count == 0
                && await CollectedFold.RemovedInWindowAsync(db, task.SourceEntityId, field, period, ct).ConfigureAwait(false);

            foreach (var map in fieldMaps)
            {
                // ⚠ `Aggregation` не може бути null: пара «рядок + агрегація»
                // нерозривна і на рівні домену, і обмеженням у базі.
                var kind = map.Aggregation
                    ?? throw new InvalidOperationException(
                        $"Mapping {map.Id} names no aggregation method: the configuration is incomplete.");

                var label = $"{field} (map {map.Id.ToString(CultureInfo.InvariantCulture)})";

                var outcome = CollectedFold.FoldMap(kind, map.IsStep, map.SourceUnitId, inside, bounds, period, units, removed);

                if (outcome.Kind == FoldOutcomeKind.MixedUnits)
                {
                    // ⛔ Y4-05: причина — мовонейтральний код (`boundaryConversionFailed` локалізує).
                    unitFailures.Add($"{label}: {MixedSourceUnitsReason}");
                    continue;
                }

                if (outcome.Kind == FoldOutcomeKind.Clear)
                {
                    // ⛔ D-462: комірку ОЧИЩУЄМО тим самим патчером (порожньо, не 0).
                    result.Add(map, targets[map.Id], null);
                    continue;
                }

                if (outcome.Folded is not { } folded)
                {
                    // ⛔ D2-02: не мовчки — після кінця періоду подія «немає даних».
                    if (ended)
                    {
                        noData.Add(new NoDataField(field, map.Id));
                    }

                    continue;
                }

                // ⛔ D2-02: число ЗАПИСУЄТЬСЯ (HU-13 Q2, варіант A), але з подією `PartialCoverage`.
                if (ended && outcome.PercentGood is { } good && good < MinPercentGood)
                {
                    partial.Add(new PartialField(field, map.Id, good));
                }

                units ??= CollectedFold.NeedsCatalog(kind, map.SourceUnitId, map.TargetUnitId)
                    ? await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false)
                    : null;

                var (storable, failure) = CollectedFold.ToStorable(kind, folded, map.SourceUnitId, map.TargetUnitId, units);
                if (failure is not null)
                {
                    // ⛔ Несумісні одиниці — НЕ тихе число: задача відмовляє після запису решти полів.
                    unitFailures.Add($"{label}: {failure}");
                    continue;
                }

                result.Add(map, targets[map.Id], storable);
            }
        }

        return new Aggregation(result.Values, overCeiling, unitFailures, partial, noData, result.Doubles);
    }

    /// <summary>Результат згортки періоду.</summary>
    /// <param name="Values">Значення для запису.</param>
    /// <param name="OverCeiling">Поля, що перевищили стелю точок.</param>
    /// <param name="UnitFailures">Мапінги, чиє значення не переводиться в цільову одиницю.</param>
    /// <param name="Partial">Записані значення з покриттям нижче <see cref="MinPercentGood"/>.</param>
    /// <param name="NoData">Мапінги без придатних точок у періоді — не записано.</param>
    /// <param name="Doubles">Cells that more than one mapping has a value for; the mappings in the order of their numbers.</param>
    private sealed record Aggregation(
        IReadOnlyList<IntegrationCellValue> Values,
        IReadOnlyList<string> OverCeiling,
        IReadOnlyList<string> UnitFailures,
        IReadOnlyList<PartialField> Partial,
        IReadOnlyList<NoDataField> NoData,
        IReadOnlyList<DoubleMapped> Doubles);

    /// <summary>Мапінг, записаний із неповним покриттям.</summary>
    private sealed record PartialField(string Field, int MapId, decimal PercentGood);

    /// <summary>Мапінг без придатних точок у періоді.</summary>
    private sealed record NoDataField(string Field, int MapId);
}

/// <summary>Розбір завдання матеріалізації.</summary>
internal static class MaterializePayload
{
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги.</summary>
    public static MaterializeTask Parse(object? payload)
    {
        if (payload is MaterializeTask typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        return System.Text.Json.JsonSerializer.Deserialize<MaterializeTask>(json, Options)
               ?? throw new InvalidOperationException(
                   "Materialization job cannot be parsed: unknown payload shape.");
    }
}

/// <summary>Завдання перенесення точок у комірки.</summary>
/// <param name="SourceEntityId">Сутність джерела, з якої зібрано.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="FromUtc">Початок інтервалу збору (довідково: згортка йде за межами періоду, D16-03).</param>
/// <param name="ToUtc">Кінець інтервалу збору, виключно (довідково, як і <c>FromUtc</c>).</param>
/// <param name="CellBindings">
/// ✎ D-603: задача згортає й прив'язки комірок (<c>ext.CellSourceBinding</c>) таблиці свого екземпляра — для ВСІХ
/// документів проєкту за період (і сусідні періоди, у вікна яких лягає інтервал збору). Постановка
/// (<see cref="MaterializationTargets.EnqueueAsync"/>) дає <c>true</c> одній задачі на (сутність, проєкт, період,
/// таблицю), решті — <c>false</c>: інакше N задач документів згортали б прив'язки N разів кожна (N²). Payload без поля
/// (поставлений до D-603) — <c>true</c>: прив'язок тоді ще не було, тож це нуль роботи.
/// </param>
/// <param name="TableDefId">
/// The job writes into this table of EVERY document of the project for the period; <paramref name="DocumentId"/> and
/// <paramref name="TableInstanceId"/> only name the one it was enqueued by. <c>null</c> (also a job enqueued before this
/// field) - into its own table instance only.
/// </param>
public sealed record MaterializeTask(
    int SourceEntityId,
    int ProjectId,
    long DocumentId,
    long TableInstanceId,
    int PeriodKey,
    DateTime FromUtc,
    DateTime ToUtc,
    bool CellBindings = true,
    int? TableDefId = null)
{
    /// <summary>Which repeat after a row that was changed at every attempt this is; 0 - none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int Repeat { get; init; }

    /// <summary>
    /// The bound cells are folded only when they are not done with a reading that ended then; <c>null</c> - always. For a refresh: the job after
    /// a collection has new values and always folds.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? SettledSince { get; init; }
}
