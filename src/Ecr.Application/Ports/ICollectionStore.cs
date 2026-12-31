// src/Ecr.Application/Ports/ICollectionStore.cs

using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// State and results of collection from external sources.
/// </summary>
/// <remarks>
/// ⚠ <b>The port was introduced by decision Q-018 (option B).</b> Before that,
/// <c>Ecr.Adapters.PiAf.CollectionRunner</c> and <c>CatchUpPlanner</c> were
/// typed directly against <c>EcrDbContext</c>, although <c>05-skeleton.md</c> §4
/// allows adapters to know only <c>Domain</c> and <c>Application</c>.
///
/// The source of truth about which intervals already have data is
/// <c>itg.CollectionCoverage</c>, not the <c>Watermark</c> in the schedule:
/// the watermark is an optimization, not state, and losing it must not cost data
/// (ER-I-03).
/// </remarks>
public interface ICollectionStore
{
    /// <summary>Source entity; <c>null</c> if there is none or it is disabled.</summary>
    public Task<SourceEntity?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// Source entity, active or disabled — TRACKED; <c>null</c> — there is none. Only for enabling/disabling
    /// (fx-source-entity-active-toggle): all other actions do not see a disabled entity (<see cref="FindSourceEntityAsync"/>).
    /// </summary>
    public Task<SourceEntity?> FindSourceEntityAnyStateAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// PI-FLOW-C2 self-review: whether there are already records matched by the key of this entity — foreign keys of records
    /// of the bound registry in its connection, or event links of its event mappings.
    /// </summary>
    public Task<bool> HasSyncedKeysAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// Whether a collection of this entity would read nothing: a template or a view without a registry, an active event map and mapped
    /// columns (F391). A calculation stream reads such a view by its own synchronisation.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> CollectsNothingAsync(SourceEntity entity, CancellationToken ct);

    /// <summary>Source — it determines the transport. The transport choice is a setting, not a code branch (FR-11.2).</summary>
    public Task<DataSource?> FindDataSourceAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Creates <c>itg.CollectionRun</c> and returns its identifier.</summary>
    public Task<long> StartRunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc,
        bool isCatchUp, int? triggeredByUserId, CancellationToken ct);

    /// <summary>Completes a run. A source refusal is also a completion, with a status and a code.</summary>
    public Task FinishRunAsync(
        long collectionRunId, string status, int pointsRetrieved,
        string? errorMessage, CancellationToken ct);

    /// <summary>
    /// Upsert точок за природним ключем <c>(SourceEntityId, SourcePath, Timestamp)</c> —
    /// повторний запуск того самого діапазону не дублює даних (ФВ-11.3).
    /// Значення зберігаються <b>в одиниці джерела</b> (ФВ-16.9).
    /// </summary>
    /// <returns>
    /// Скільки точок батча прийнято (без дублів ключа в самому батчі) — і нових, і наявних. ⚠ D-462: наявна
    /// точка з тим самим значенням, одиницею і якістю НЕ переписується, але в число входить.
    /// </returns>
    public Task<int> UpsertRawPointsAsync(
        long collectionRunId, int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points, CancellationToken ct);

    /// <summary>
    /// Видаляє сирі точки атрибута за <c>[fromUtc, toUtc)</c>, чиїх міток немає серед <paramref name="present"/>
    /// — тих, що джерело віддало за цей інтервал (D-462).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourcePath">Атрибут.</param>
    /// <param name="fromUtc">Початок інтервалу, включно.</param>
    /// <param name="toUtc">Кінець інтервалу, виключно.</param>
    /// <param name="present">Мітки, які джерело віддало за інтервал (точність — до мілісекунд сховища).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки точок видалено.</returns>
    /// <remarks>
    /// ⛔ Викликач гарантує, що інтервал прочитано ПОВНІСТЮ й без відмов: сховище не знає, чи відповідь джерела
    /// повна, і видалить усе, чого немає в переліку. Порожній перелік (джерело успішно віддало нуль точок) —
    /// видаляються всі точки атрибута в інтервалі.
    /// </remarks>
    public Task<int> DeleteMissingRawPointsAsync(
        int sourceEntityId, string sourcePath, DateTime fromUtc, DateTime toUtc,
        IReadOnlyCollection<DateTime> present, CancellationToken ct);

    /// <summary>Writes covered intervals to <c>itg.CollectionCoverage</c>.</summary>
    public Task WriteCoverageAsync(
        long collectionRunId, int sourceEntityId,
        IReadOnlyList<TimeInterval> covered, CancellationToken ct);

    /// <summary>
    /// Writes to the coverage log an EVENT with a status about an interval that collection
    /// could not read (<c>CollectionCoverage.SourceDataRefused</c>).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourcePath">Атрибут, що відмовив; <c>null</c> — уся сутність.</param>
    /// <param name="fromUtc">Початок непрочитаного інтервалу.</param>
    /// <param name="toUtc">Кінець непрочитаного інтервалу.</param>
    /// <param name="status">Статус події з <c>CollectionCoverage.KnownStatuses</c>.</param>
    /// <param name="errorCode">Код відмови — частина ключа дедуплікації.</param>
    /// <param name="reason">Пояснення конвертом (<c>Q-326</c>) — лягає в <c>Details</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — подію записано; <c>false</c> — така сама вже є.</returns>
    /// <remarks>
    /// ⛔ Подія НЕ є покриттям: рядок має статус, а острови покриття й
    /// наздоганяння читають лише <c>Status IS NULL</c> — інтервал лишається
    /// прогалиною і після запису події.
    /// <para>
    /// ⚠ Idempotent: the same (entity, attribute, interval, status, code) on
    /// each subsequent run does not produce a new event — otherwise hourly
    /// catch-up would flood the log with copies of one refusal.
    /// </para>
    /// </remarks>
    public Task<bool> RecordCoverageEventAsync(
        int sourceEntityId, string? sourcePath, DateTime fromUtc, DateTime toUtc,
        string status, string errorCode, JobProgressMessageEnvelope reason, CancellationToken ct);

    /// <summary>
    /// Covered intervals starting from <paramref name="notBefore"/> — the basis for finding
    /// gaps. The integration health signal is the coverage log, not silence (INT-3.3).
    /// </summary>
    public Task<IReadOnlyList<TimeInterval>> GetCoverageAsync(
        int sourceEntityId, DateTime notBefore, CancellationToken ct);

    /// <summary>
    /// Мапінги полів сутності — саме вони несуть <b>оголошену</b> одиницю
    /// джерела.
    /// </summary>
    /// <remarks>
    /// ⚠ Without this the collector has nothing to compare the UOM that the source actually
    /// returned against — and the requirement "a change of attribute UOM stops collection" (FR-16.9,
    /// <c>ECR-INT-0422</c>) would stay written but owned by no one.
    /// </remarks>
    public Task<IReadOnlyList<EntityFieldMap>> GetFieldMapsAsync(
        int sourceEntityId, CancellationToken ct);

    /// <summary>
    /// Creates a source field mapping (<c>ext.EntityFieldMap</c>) and returns it
    /// with the assigned <c>Id</c> (Gap 1 of the parity directive: before this
    /// port there was no WRITE path at all — only static domain factories and a
    /// READ-ONLY view).
    /// </summary>
    public Task<EntityFieldMap> AddFieldMapAsync(EntityFieldMap map, CancellationToken ct);

    /// <summary>
    /// Whether a mapping of the (entity, source field) pair already exists — any, a paused one too: the
    /// <c>UQ_EntityFieldMap</c> index does not look at <c>IsActive</c> (D-3 of acceptance #8).
    /// </summary>
    /// <remarks>Порівняння - колацією бази, як і в індексі: «Flare» і «flare» - та сама пара.</remarks>
    public Task<bool> FieldMapExistsAsync(int sourceEntityId, string sourceField, CancellationToken ct);

    /// <summary>
    /// Mapping by identifier — <b>tracked</b>; <c>null</c> if
    /// there is none (<c>BE-27</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Exactly tracked. An untracked copy would accept
    /// <c>Pause()</c>/<c>Resume()</c>/<c>AcceptSourceUnitChange()</c> and would
    /// write nothing: the action would "succeed" and vanish.
    ///
    /// ⚠ Paused ones get here too — otherwise restoring a mapping would be
    /// impossible. The <c>IsActive</c> filter is in
    /// <see cref="GetFieldMapsAsync"/>, i.e. on the COLLECTION path, not on the
    /// management path.
    /// </remarks>
    public Task<EntityFieldMap?> FindFieldMapAsync(int fieldMapId, CancellationToken ct);

    /// <summary>
    /// Pauses a mapping with the mark "the source changed the unit"
    /// (<c>FR-16.9</c>); the mark time is the store's clock.
    /// </summary>
    /// <param name="fieldMapId">Мапінг.</param>
    /// <param name="actualUnitCode">Одиниця, яку віддає джерело.</param>
    /// <param name="actualUnitId">Її id у довіднику; <c>null</c> — немає.</param>
    /// <param name="ct">Скасування.</param>
    public Task PauseForSourceUnitChangeAsync(
        int fieldMapId, string actualUnitCode, int? actualUnitId, CancellationToken ct);

    /// <summary>Deletes a mapping permanently (<c>BE-27</c>).</summary>
    /// <remarks>
    /// ⚠ The deletion is physical, and that is safe precisely because the caller lets
    /// through only a mapping WITHOUT collected data (<see cref="CountCollectedAsync"/>):
    /// <c>ext.RawDataPoint</c> does not reference the mapping by a foreign key —
    /// points are addressed by the pair "entity + path" — so a soft deletion would give
    /// a third state ("deleted but visible") where a pause already exists.
    /// </remarks>
    public Task RemoveFieldMapAsync(EntityFieldMap map, CancellationToken ct);

    /// <summary>
    /// Скільки точок джерело вже віддало за полем цього мапінгу і коли —
    /// наслідок видалення (<c>BE-27</c>).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourceField">Поле в джерелі (воно ж <c>SourcePath</c> точки).</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Рахується за парою «сутність + шлях», а не за посиланням на мапінг:
    /// саме цією парою (разом із міткою часу) адресується <c>ext.RawDataPoint</c>.
    /// </remarks>
    public Task<CollectedFieldStats> CountCollectedAsync(
        int sourceEntityId, string sourceField, CancellationToken ct);

    /// <summary>
    /// ✎ integ-pi-binding-next: which of the mappings <paramref name="fieldMapIds"/> already have collected points — the set
    /// variant of <see cref="CountCollectedAsync"/> (the same "entity + path" predicate), in ONE query.
    /// </summary>
    /// <param name="fieldMapIds">Mappings.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Ids of the mappings that have at least one point.</returns>
    /// <remarks>
    /// ⚡ A semi-join <c>EXISTS</c> per mapping — a seek on the <c>UQ_RawDataPoint</c> prefix (SourceEntityId, SourcePath)
    /// that stops at the first point; no COUNT/MIN/MAX over the tag's whole history and no N queries.
    /// </remarks>
    public Task<IReadOnlyList<int>> MapsWithCollectedDataAsync(IReadOnlyCollection<int> fieldMapIds, CancellationToken ct);

    /// <summary>Registry unit code; <c>null</c> if there is none.</summary>
    /// <remarks>
    /// ⚠ Needed by the security log: in a year the question will be "from which unit to
    /// which", and a numeric identifier does not answer it — the registry may by
    /// then no longer have this row.
    /// </remarks>
    public Task<string?> FindUnitCodeAsync(int unitId, CancellationToken ct);

    /// <summary>The target column exists and is not soft-deleted.</summary>
    public Task<bool> ColumnDefExistsAsync(int columnDefId, CancellationToken ct);

    /// <summary>
    /// Одиниця, у якій колонка зберігає значення (<c>ColumnDef.UnitId</c>, ФВ-16.1); <c>null</c> — колонка
    /// без одиниці або її немає.
    /// </summary>
    public Task<int?> FindColumnUnitIdAsync(int columnDefId, CancellationToken ct);

    /// <summary>
    /// Unit of the row (<c>RowDef.UnitId</c>) for a number of this column; <c>null</c> - the row has none, or the column does not hold numbers.
    /// The unit of the column goes before it.
    /// </summary>
    /// <param name="columnDefId">Column; the row is of its table.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int?> FindRowUnitIdAsync(int columnDefId, string rowKey, CancellationToken ct);

    /// <summary>
    /// Projects a mapping to this column can write to (S3 of the security audit).
    /// </summary>
    /// <remarks>
    /// ⛔ Обидва шляхи в ОДНОМУ запиті: проєкти з екземплярами таблиці колонки
    /// (наявні документи, зокрема на старих версіях шаблону) і проєкти, чия
    /// поточна версія шаблону цю колонку містить (документи, яких ще немає).
    /// Колонки — ідентифікатори версії шаблону, а версію ділять проєкти, тож
    /// один мапінг пише в кожен із них.
    /// </remarks>
    /// <param name="columnDefId">Target column.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Project identifiers without duplicates; empty — nobody uses the column.</returns>
    public Task<IReadOnlyList<int>> FindProjectIdsUsingColumnAsync(int columnDefId, CancellationToken ct);

    /// <summary>Integration boundary unit (FR-16.9) exists.</summary>
    public Task<bool> UnitExistsAsync(int unitId, CancellationToken ct);

    /// <summary>
    /// List of collection entities with health indicators.
    /// </summary>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Перелік потрібен конфігуратору: імена сутностей джерела <b>обираються
    /// зі списку</b>, а не вводяться руками (ФВ-13.13). Друкарська помилка в
    /// шляху AF виявляється не при налаштуванні, а через місяць порожнім
    /// збором.
    /// <para>
    /// ⚠ Разом із кожною сутністю віддається <b>найстаріша непокрита
    /// прогалина</b>. Ознака здоров'я інтеграції — журнал покриття, а не тиша
    /// (ІНТ-3.3): джерело, яке щоночі успішно віддає нуль точок, і джерело,
    /// яке віддає дані, у переліку останніх прогонів виглядають однаково.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityStatus>> ListSourceEntitiesAsync(CancellationToken ct);

    /// <summary>Where the collection entities write, by entity: an external calculation or a registry (F294).</summary>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Apart from the list: the health probe reads the list too and does not need the names. Two queries whatever the number.</remarks>
    public Task<IReadOnlyDictionary<int, SourceEntityTarget>> ListSourceEntityTargetsAsync(CancellationToken ct);

    /// <summary>
    /// Collection entity of this kind with this code in a connection — active or disabled
    /// (unique index <c>UQ_SourceEntity</c> — <c>(DataSourceId, Kind, Code)</c>, without <c>IsActive</c>, D-597).
    /// </summary>
    /// <returns>Identifier; <c>null</c> — there is none.</returns>
    public Task<int?> FindSourceEntityIdAsync(int dataSourceId, SourceEntityKind kind, string code, CancellationToken ct);

    /// <summary>Creates a collection entity (<c>FR-13.11</c>) and returns it with the assigned <c>Id</c>.</summary>
    public Task<SourceEntity> AddSourceEntityAsync(SourceEntity entity, CancellationToken ct);

    /// <summary>
    /// Saves changes to a tracked entity read through
    /// <see cref="FindSourceEntityAsync"/>.
    /// </summary>
    public Task SaveSourceEntityAsync(SourceEntity entity, CancellationToken ct);

    /// <summary>Registry exists.</summary>
    public Task<bool> RegistryDefExistsAsync(int registryDefId, CancellationToken ct);

    /// <summary>
    /// Інша сутність збору (активна чи вимкнена) того самого з'єднання вже прив'язана до довідника
    /// (AN-34 L4-01; фільтрований унікальний <c>UQ_SourceEntity_Registry</c>).
    /// </summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="exceptSourceEntityId">Сутність, яку прив'язують: її власний рядок не рахується.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> RegistryBoundByOtherEntityAsync(
        int dataSourceId, int registryDefId, int exceptSourceEntityId, CancellationToken ct);

    /// <summary>Registry that owns the field; <c>null</c> — there is no field.</summary>
    /// <remarks>
    /// ⚠ One query answers both "is there a field" and "whose is it" — a mapping
    /// to a registry field checks both (<c>FR-8.11</c>).
    /// </remarks>
    public Task<int?> FindRegistryFieldOwnerAsync(int registryFieldDefId, CancellationToken ct);

    /// <summary>
    /// Takes the row of the field's registry - the lock a retirement takes - until the end of the transaction, then says whether
    /// the field is retired. Call inside a transaction, before the mapping is saved.
    /// </summary>
    /// <param name="registryFieldDefId">Field.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> LockRegistryFieldIsRetiredAsync(int registryFieldDefId, CancellationToken ct);

    /// <summary>
    /// All collection entities of a connection (active and disabled) — TRACKED, for reclassification (DESIGN-PI-FLOW §1, AC-R).
    /// </summary>
    public Task<IReadOnlyList<SourceEntity>> ListSourceEntitiesForReclassifyAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Entities of the connection referenced by <c>ext.SourceEventMap</c> (event templates, AC-R).</summary>
    public Task<IReadOnlyList<int>> ListEventMappedSourceEntityIdsAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// ✎ fx-low-followups-1312 (огляд #1092 LOW): сутності з'єднання, чия ОСТАННЯ структурна зміна в журналі — операція
    /// <paramref name="operation"/> (перекласифікація). Зворотний хід повертає лише їх: рядок, створений чи змінений новим
    /// інтерфейсом після перекласифікації (наприклад <c>TemplateAttribute</c>), у журналі має іншу операцію і лишається.
    /// </summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="operation">Операція журналу (<c>ReclassifySourceEntity</c>).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> ListEntityIdsLastChangedByOperationAsync(int dataSourceId, string operation, CancellationToken ct);
}

/// <summary>Сутність збору разом зі станом останнього прогону.</summary>
/// <param name="Id">Ідентифікатор сутності.</param>
/// <param name="Code">Код у джерелі.</param>
/// <param name="DisplayName">Підпис для конфігуратора.</param>
/// <param name="EntityPath">Шлях в ієрархії джерела.</param>
/// <param name="Transport">Транспорт джерела (ФВ-11.2).</param>
/// <param name="IsActive">Чи ввімкнено збір.</param>
/// <param name="LastRun">Останній прогін; <c>null</c> — не збирали жодного разу.</param>
/// <param name="OldestGap">
/// Початок найстарішої непокритої прогалини; <c>null</c> — покриття суцільне. ⚠ F294: the time since the last read is no gap while the next
/// read of the schedule is not due yet, or when the entity never had a schedule (it is read by hand) and the last read succeeded; an entity never read, and one not read as points (registry, view, event template) has no gap.
/// </param>
/// <param name="DataSourceId">З'єднання, якому належить сутність.</param>
/// <param name="DataSourceCode">Код цього з'єднання.</param>
/// <param name="OnMissingInSource">Політика синку: зникнення елемента в джерелі (<c>D-212</c>).</param>
/// <param name="ValidFromAttribute">Атрибут початку чинності; <c>null</c> — не синхронізується.</param>
/// <param name="ValidToAttribute">Атрибут кінця чинності; <c>null</c> — не синхронізується.</param>
/// <param name="ValidToInclusive">Кінець у джерелі — останній чинний день.</param>
/// <param name="RegistryDefId">Довідник, до якого прив'язана сутність; <c>null</c> — не прив'язана.</param>
/// <param name="Kind">Вид сутності в джерелі (<c>D-597</c>).</param>
/// <param name="OwnerEntityId">Сутність-власник; <c>null</c> — без власника.</param>
/// <param name="KeyAttribute">Атрибут бізнес-ключа (PI-FLOW-C2, AC-8); <c>null</c> — зіставлення за <c>ID</c>.</param>
/// <param name="GapOverDays">
/// F294: the gap is older than the days looked back, so <paramref name="OldestGap"/> is only the edge of the look-back and not the day the
/// reading stopped; <c>null</c> - the date is the real one.
/// </param>
/// <param name="Target">Where the entity writes; <c>null</c> - nowhere yet (F294).</param>
/// <param name="RemovalBlocked">
/// F294: there is no gap in the reading; <paramref name="OldestGap"/> is the moment when a mass deletion of events was stopped by the limit
/// and waits for a person.
/// </param>
/// <param name="ScheduleOff">
/// F294: the entity has a schedule, and it is switched off: nothing is read by itself any more, so the time since the last read is a gap.
/// </param>
/// <param name="ReadElsewhereAt">
/// F359: the entity has no collection run, but it was read by a synchronisation that writes none (events, registry, calculation stream):
/// the moment of that read; <c>null</c> - nobody read it, or it has a run.
/// </param>
/// <param name="ReadElsewhereFailed">
/// F369: <c>ReadElsewhereAt</c> is the moment of a try that failed: a calculation stream keeps one time only, that of its last try.
/// </param>
/// <param name="CollectsNothing">
/// F391: a collection of this entity would read nothing: a template or a view without a registry, events and mapped columns.
/// </param>
/// <remarks>
/// ⚠ The four sync policy fields are mandatory: <c>PUT …/registry/policy</c> is
/// a full replacement, and the form must start from the CURRENT policy, not from the default
/// (otherwise it would silently erase the date attributes).
/// </remarks>
public sealed record SourceEntityStatus(
    int Id,
    string Code,
    string? DisplayName,
    string? EntityPath,
    string Transport,
    bool IsActive,
    CollectionRunStatus? LastRun,
    DateTime? OldestGap,
    int DataSourceId,
    string DataSourceCode,
    RegistryMissingPolicy OnMissingInSource,
    string? ValidFromAttribute,
    string? ValidToAttribute,
    bool ValidToInclusive,
    int? RegistryDefId = null,
    SourceEntityKind Kind = SourceEntityKind.Element,
    int? OwnerEntityId = null,
    string? KeyAttribute = null,
    int? GapOverDays = null,
    SourceEntityTarget? Target = null,
    bool RemovalBlocked = false,
    bool ScheduleOff = false,
    DateTime? ReadElsewhereAt = null,
    bool ReadElsewhereFailed = false,
    bool CollectsNothing = false);

/// <summary>What a collection entity writes to.</summary>
public enum SourceEntityTargetKind
{
    /// <summary>An external calculation (<c>calc.CalcSubject</c>).</summary>
    Calculation = 1,

    /// <summary>A registry (<c>reg.RegistryDef</c>).</summary>
    Registry = 2,
}

/// <summary>Where a collection entity writes (F294).</summary>
/// <param name="Kind">External calculation or registry.</param>
/// <param name="Id">Identifier of the calculation or of the registry; <c>null</c> - the reader has no right to see it.</param>
/// <param name="Code">Its code; <c>null</c> - no right.</param>
/// <param name="NameL10n">Name of the registry; <c>null</c> - a calculation, or no right.</param>
/// <param name="MethodologyId">Methodology of the calculation.</param>
/// <param name="MethodologyCode">Code of this methodology.</param>
public sealed record SourceEntityTarget(
    SourceEntityTargetKind Kind,
    int? Id,
    string? Code,
    LocalizedText? NameL10n = null,
    int? MethodologyId = null,
    string? MethodologyCode = null);

/// <summary>Що джерело вже віддало за одним полем мапінгу (<c>BE-27</c>).</summary>
/// <param name="Points">Скільки точок у <c>ext.RawDataPoint</c>.</param>
/// <param name="FirstAt">Мітка найстарішої точки; <c>null</c> — точок немає.</param>
/// <param name="LastAt">Мітка найсвіжішої точки; <c>null</c> — точок немає.</param>
public sealed record CollectedFieldStats(int Points, DateTime? FirstAt, DateTime? LastAt);

/// <summary>Підсумок прогону збору.</summary>
/// <param name="FinishedAt">Коли завершився; <c>null</c> — ще виконується.</param>
/// <param name="Status">Статус: <c>Succeeded</c>, <c>Degraded</c>, <c>Failed</c>.</param>
/// <param name="PointsRetrieved">Скільки точок отримано.</param>
/// <param name="ErrorMessage">
/// F294: why the run did not succeed, as the run log keeps it (an envelope of a key and parameters); <c>null</c> - it did. The same right and
/// the same text as in the details of the run.
/// </param>
public sealed record CollectionRunStatus(DateTime? FinishedAt, string Status, int PointsRetrieved, string? ErrorMessage = null);

