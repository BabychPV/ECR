// src/Ecr.Application/Ports/ICollectionStore.cs

using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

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
    /// Upsert of points by the natural key <c>(SourceEntityId, SourcePath, Timestamp)</c> —
    /// rerunning the same range does not duplicate data (FR-11.3).
    /// Values are stored <b>in the source unit</b> (FR-16.9).
    /// </summary>
    /// <returns>
    /// How many points of the batch were accepted (without key duplicates within the batch itself) — both new and existing. ⚠ D-462: an existing
    /// point with the same value, unit and quality is NOT rewritten, but is counted.
    /// </returns>
    public Task<int> UpsertRawPointsAsync(
        long collectionRunId, int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points, CancellationToken ct);

    /// <summary>
    /// Deletes raw points of an attribute within <c>[fromUtc, toUtc)</c> whose timestamps are not among <paramref name="present"/>
    /// — those the source returned for this interval (D-462).
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourcePath">Attribute.</param>
    /// <param name="fromUtc">Start of the interval, inclusive.</param>
    /// <param name="toUtc">End of the interval, exclusive.</param>
    /// <param name="present">Timestamps the source returned for the interval (precision — to the store's millisecond).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many points were deleted.</returns>
    /// <remarks>
    /// ⛔ The caller guarantees that the interval was read COMPLETELY and without refusals: the store does not know whether the source's answer
    /// is complete, and will delete everything that is not in the list. An empty list (the source successfully returned zero points) —
    /// all points of the attribute in the interval are deleted.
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
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourcePath">Attribute that refused; <c>null</c> — the whole entity.</param>
    /// <param name="fromUtc">Start of the unread interval.</param>
    /// <param name="toUtc">End of the unread interval.</param>
    /// <param name="status">Event status from <c>CollectionCoverage.KnownStatuses</c>.</param>
    /// <param name="errorCode">Refusal code — part of the deduplication key.</param>
    /// <param name="reason">Explanation as an envelope (<c>Q-326</c>) — goes into <c>Details</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — the event was recorded; <c>false</c> — the same one already exists.</returns>
    /// <remarks>
    /// ⛔ An event is NOT coverage: the row has a status, and coverage islands and
    /// catch-up read only <c>Status IS NULL</c> — the interval stays
    /// a gap even after the event is recorded.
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
    /// Entity field mappings — they carry the source's <b>declared</b>
    /// unit.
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
    /// <remarks>Comparison — by the database collation, as in the index: "Flare" and "flare" are the same pair.</remarks>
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
    /// <param name="fieldMapId">Mapping.</param>
    /// <param name="actualUnitCode">Unit the source returns.</param>
    /// <param name="actualUnitId">Its id in the registry; <c>null</c> — none.</param>
    /// <param name="ct">Cancellation.</param>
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
    /// How many points the source has already returned for this mapping's field and when —
    /// a consequence of deletion (<c>BE-27</c>).
    /// </summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourceField">Field in the source (also the point's <c>SourcePath</c>).</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Counted by the pair "entity + path", not by a reference to the mapping:
    /// this pair (together with the timestamp) addresses <c>ext.RawDataPoint</c>.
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
    /// Unit in which the column stores values (<c>ColumnDef.UnitId</c>, FR-16.1); <c>null</c> — the column
    /// has no unit or does not exist.
    /// </summary>
    public Task<int?> FindColumnUnitIdAsync(int columnDefId, CancellationToken ct);

    /// <summary>
    /// Projects a mapping to this column can write to (S3 of the security audit).
    /// </summary>
    /// <remarks>
    /// ⛔ Both paths in ONE query: projects with instances of the column's table
    /// (existing documents, including on old template versions) and projects whose
    /// current template version contains this column (documents that do not exist yet).
    /// Columns are template version identifiers, and a version is shared by projects, so
    /// one mapping writes into each of them.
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
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The list is needed by the configurator: source entity names are <b>chosen
    /// from a list</b>, not typed by hand (FR-13.13). A typo in an AF
    /// path shows up not at configuration time but a month later as an empty
    /// collection.
    /// <para>
    /// ⚠ Each entity is returned together with the <b>oldest uncovered
    /// gap</b>. The integration health signal is the coverage log, not silence
    /// (INT-3.3): a source that successfully returns zero points every night and a source
    /// that returns data look the same in the list of recent runs.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityStatus>> ListSourceEntitiesAsync(CancellationToken ct);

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
    /// Another collection entity (active or disabled) of the same connection is already bound to the registry
    /// (AN-34 L4-01; filtered unique <c>UQ_SourceEntity_Registry</c>).
    /// </summary>
    /// <param name="dataSourceId">Connection.</param>
    /// <param name="registryDefId">Registry.</param>
    /// <param name="exceptSourceEntityId">Entity being bound: its own row is not counted.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> RegistryBoundByOtherEntityAsync(
        int dataSourceId, int registryDefId, int exceptSourceEntityId, CancellationToken ct);

    /// <summary>Registry that owns the field; <c>null</c> — there is no field.</summary>
    /// <remarks>
    /// ⚠ One query answers both "is there a field" and "whose is it" — a mapping
    /// to a registry field checks both (<c>FR-8.11</c>).
    /// </remarks>
    public Task<int?> FindRegistryFieldOwnerAsync(int registryFieldDefId, CancellationToken ct);

    /// <summary>
    /// All collection entities of a connection (active and disabled) — TRACKED, for reclassification (DESIGN-PI-FLOW §1, AC-R).
    /// </summary>
    public Task<IReadOnlyList<SourceEntity>> ListSourceEntitiesForReclassifyAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Entities of the connection referenced by <c>ext.SourceEventMap</c> (event templates, AC-R).</summary>
    public Task<IReadOnlyList<int>> ListEventMappedSourceEntityIdsAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// ✎ fx-low-followups-1312 (review #1092 LOW): entities of the connection whose LAST structural change in the log is the operation
    /// <paramref name="operation"/> (reclassification). The reverse move returns only them: a row created or changed by the new
    /// interface after reclassification (for example <c>TemplateAttribute</c>) has a different operation in the log and stays.
    /// </summary>
    /// <param name="dataSourceId">Connection.</param>
    /// <param name="operation">Log operation (<c>ReclassifySourceEntity</c>).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<int>> ListEntityIdsLastChangedByOperationAsync(int dataSourceId, string operation, CancellationToken ct);
}

/// <summary>Collection entity together with the state of the last run.</summary>
/// <param name="Id">Entity identifier.</param>
/// <param name="Code">Code in the source.</param>
/// <param name="DisplayName">Label for the configurator.</param>
/// <param name="EntityPath">Path in the source hierarchy.</param>
/// <param name="Transport">Source transport (FR-11.2).</param>
/// <param name="IsActive">Whether collection is enabled.</param>
/// <param name="LastRun">Last run; <c>null</c> — never collected.</param>
/// <param name="OldestGap">Start of the oldest uncovered gap; <c>null</c> — coverage is continuous.</param>
/// <param name="DataSourceId">Connection the entity belongs to.</param>
/// <param name="DataSourceCode">Code of that connection.</param>
/// <param name="OnMissingInSource">Sync policy: an element disappearing from the source (<c>D-212</c>).</param>
/// <param name="ValidFromAttribute">Validity start attribute; <c>null</c> — not synchronized.</param>
/// <param name="ValidToAttribute">Validity end attribute; <c>null</c> — not synchronized.</param>
/// <param name="ValidToInclusive">The end in the source is the last valid day.</param>
/// <param name="RegistryDefId">Registry the entity is bound to; <c>null</c> — not bound.</param>
/// <param name="Kind">Entity kind in the source (<c>D-597</c>).</param>
/// <param name="OwnerEntityId">Owner entity; <c>null</c> — no owner.</param>
/// <param name="KeyAttribute">Business key attribute (PI-FLOW-C2, AC-8); <c>null</c> — matching by <c>ID</c>.</param>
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
    string? KeyAttribute = null);

/// <summary>What the source has already returned for one mapping field (<c>BE-27</c>).</summary>
/// <param name="Points">How many points are in <c>ext.RawDataPoint</c>.</param>
/// <param name="FirstAt">Timestamp of the oldest point; <c>null</c> — no points.</param>
/// <param name="LastAt">Timestamp of the newest point; <c>null</c> — no points.</param>
public sealed record CollectedFieldStats(int Points, DateTime? FirstAt, DateTime? LastAt);

/// <summary>Summary of a collection run.</summary>
/// <param name="FinishedAt">When it finished; <c>null</c> — still running.</param>
/// <param name="Status">Status: <c>Succeeded</c>, <c>Degraded</c>, <c>Failed</c>.</param>
/// <param name="PointsRetrieved">How many points were received.</param>
public sealed record CollectionRunStatus(DateTime? FinishedAt, string Status, int PointsRetrieved);

