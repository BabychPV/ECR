using Ecr.Application.Documents.VersionMigration;

namespace Ecr.Application.Ports;

/// <summary>What lies in a project's documents — input of the migration planner (FR-7.5).</summary>
/// <param name="DocumentIds">Project documents.</param>
/// <param name="Cells">Non-empty values by columns and row descriptors of the current version.</param>
/// <param name="HeaderValues">Non-empty header values by fields of the current version.</param>
/// <param name="LockedSheets">How many "sheet × period" pairs are submitted or approved.</param>
/// <param name="LockedSheetRefs">The pairs themselves (LP-32): the plan uses them to decide whether the migration touches what was submitted.</param>
public sealed record VersionMigrationScope(
    IReadOnlyList<long> DocumentIds,
    IReadOnlyList<VersionMigrationCellUsage> Cells,
    IReadOnlyDictionary<int, long> HeaderValues,
    int LockedSheets,
    IReadOnlyList<VersionMigrationLockedSheet>? LockedSheetRefs = null);

/// <summary>Submitted or approved "sheet × period" pair of a project document (LP-32).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetDefId">Sheet of the source version.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Status"><c>Submitted</c> or <c>Approved</c>.</param>
public sealed record VersionMigrationLockedSheet(long DocumentId, int SheetDefId, int PeriodKey, string Status);

/// <summary>Non-empty header value of a project document (Lookup map: input of the planner and the audit).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="HeaderFieldDefId">Header field of the source version.</param>
/// <param name="EntryId">Reference entry; <c>null</c> — a value without an entry (anomaly).</param>
/// <param name="Locked">The document has submitted/approved sheets (informational: does not affect admission).</param>
public sealed record HeaderLookupValueRow(long DocumentId, int HeaderFieldDefId, long? EntryId, bool Locked);

/// <summary>Collection mapping that addresses a column of the source template version (D-1 RC20).</summary>
/// <param name="MappingId">Mapping (<c>ext.EntityFieldMap.Id</c>).</param>
/// <param name="ColumnDefId">Column of the source version it points to.</param>
/// <param name="IsActive"><c>false</c> — suspended (collection under it writes nothing).</param>
/// <param name="ColumnPath">Column path by <c>SHEET.TABLE.COLUMN</c> codes (the source and field are not disclosed).</param>
/// <param name="TableDefId">Table of the source version's column (row mode and target row — D-1b P2-1/P2-2).</param>
/// <param name="TargetRowKey">
/// Key of the target row (<c>null</c> — the mapping is not materialized). For a fixed table the row must exist in
/// the target version, otherwise the mapping "moves" and writes to nowhere.
/// </param>
public sealed record CollectionMappingRef(
    int MappingId, int ColumnDefId, bool IsActive, string ColumnPath, int TableDefId = 0, string? TargetRowKey = null);

/// <summary>How many projects and documents, other than the one being migrated, remain on the template version (D-1b P3).</summary>
/// <param name="Projects">Projects.</param>
/// <param name="Documents">Documents in them.</param>
public sealed record ProjectsOnVersion(int Projects, int Documents);

/// <summary>"Attribute → column" field of an event mapping (D-1b RC20).</summary>
/// <param name="FieldId"><c>ext.SourceEventFieldMap.Id</c>.</param>
/// <param name="ColumnDefId">Target column.</param>
public sealed record EventFieldRef(int FieldId, int ColumnDefId);

/// <summary>Mapping of source events to a dynamic table of the document (D-1b RC20).</summary>
/// <param name="MapId"><c>ext.SourceEventMap.Id</c>.</param>
/// <param name="SourceEntityId">Event template entity.</param>
/// <param name="DocumentId">Site document.</param>
/// <param name="TableDefId">Target table.</param>
/// <param name="IsActive"><c>false</c> — suspended.</param>
/// <param name="Fields">Mapping fields.</param>
public sealed record EventMapRef(
    int MapId, int SourceEntityId, long DocumentId, int TableDefId, bool IsActive, IReadOnlyList<EventFieldRef> Fields);

/// <summary>"Attribute → column, window = row" binding (D-1b RC20).</summary>
/// <param name="MapId"><c>ext.RowWindowMap.Id</c>.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="TargetColumnDefId">Target column.</param>
/// <param name="StartColumnDefId">Window start.</param>
/// <param name="EndColumnDefId">Window end.</param>
/// <param name="SelectorColumnDefId">Selector; <c>null</c> — none.</param>
/// <param name="IsActive"><c>false</c> — suspended.</param>
public sealed record RowWindowMapRef(
    int MapId, int TableDefId, int TargetColumnDefId, int StartColumnDefId, int EndColumnDefId,
    int? SelectorColumnDefId, bool IsActive);

/// <summary>New column of an event mapping field.</summary>
/// <param name="FieldId">Field.</param>
/// <param name="ColumnDefId">Column of the target version.</param>
public sealed record EventFieldRemap(int FieldId, int ColumnDefId);

/// <summary>Where an event mapping moves to.</summary>
/// <param name="MapId">Mapping.</param>
/// <param name="TableDefId">Table of the target version.</param>
/// <param name="Fields">New columns of its fields.</param>
public sealed record EventMapRemap(int MapId, int TableDefId, IReadOnlyList<EventFieldRemap> Fields);

/// <summary>Where a window binding moves to.</summary>
/// <param name="MapId">Binding.</param>
/// <param name="TableDefId">Table of the target version.</param>
/// <param name="TargetColumnDefId">Target column.</param>
/// <param name="StartColumnDefId">Window start.</param>
/// <param name="EndColumnDefId">Window end.</param>
/// <param name="SelectorColumnDefId">Selector.</param>
public sealed record WindowMapRemap(
    int MapId, int TableDefId, int TargetColumnDefId, int StartColumnDefId, int EndColumnDefId, int? SelectorColumnDefId);

/// <summary>Plan decision: which event and window mappings are migrated (D-1b RC20).</summary>
/// <param name="Events">Event mappings.</param>
/// <param name="Windows">Window bindings.</param>
/// <param name="CollectionMappingIds">Collection mappings (<c>ext.EntityFieldMap</c>) that are migrated (D-1, D-1b P2-1/P2-2).</param>
public sealed record ExtendedMappingRemap(
    IReadOnlyList<EventMapRemap> Events,
    IReadOnlyList<WindowMapRemap> Windows,
    IReadOnlyList<int>? CollectionMappingIds = null)
{
    /// <summary>Nothing to migrate.</summary>
    public static ExtendedMappingRemap Empty { get; } = new([], []);
}

/// <summary>Users whose cached profiles must be reset after the migration.</summary>
/// <param name="Ids">Users (at most the ceiling).</param>
/// <param name="Overflow">There are more users than the ceiling: the list is incomplete, the WHOLE cache must be reset.</param>
public sealed record GrantedUsers(IReadOnlyList<int> Ids, bool Overflow);

/// <summary>
/// ✎ B74 P3 (D-576): the (project, template) pair of the document from which the migration was opened, and its current version. A new template version
/// migrates together all documents of THIS template in the project; other templates of the project are independent.
/// </summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Document template (<c>Document.TemplateId</c>; <c>NULL</c> — the project's main template).</param>
/// <param name="IsPrimary">The template is the main one (the <c>Project.TemplateVersionId</c> template; until P6 its version is duplicated by the project).</param>
/// <param name="CurrentVersionId">
/// Current version of the pair: <c>doc.ProjectTemplate.CurrentTemplateVersionId</c>; for the main template without a pair row —
/// <c>Project.TemplateVersionId</c>.
/// </param>
public sealed record VersionMigrationTemplatePair(int ProjectId, int TemplateId, bool IsPrimary, int CurrentVersionId);

/// <summary>Store for migrating a project's documents to a new template version (FR-7.5).</summary>
/// <remarks>
/// ✎ B74 P3 (D-576): after <see cref="UseTemplate"/> every call with <c>projectId</c> sees only the documents of the pair's template
/// (and the lock/version — the pair's version). Without it — the whole project (main template), as before B74: this is how direct calls
/// to the store work in tests. The handler sets the template before the first call — by the same instance-configuration technique
/// as the handler's <c>BackupConfirmation</c>/<c>Range</c> (the store is scoped, one migration per instance).
/// </remarks>
public interface IDocumentVersionMigrationStore
{
    /// <summary>
    /// ✎ B74 P3 (D-576): the (project, template) pair of the document and its current version; <c>null</c> — no such document (or pair).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<VersionMigrationTemplatePair?> ReadTemplatePairAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): restricts subsequent calls to documents of the template <paramref name="templateId"/>
    /// (<c>Document.TemplateId = templateId</c>, and for the main template — also <c>NULL</c>).
    /// </summary>
    /// <param name="templateId">Template of the pair.</param>
    /// <param name="isPrimary">The template is the project's main template.</param>
    public void UseTemplate(int templateId, bool isPrimary);

    /// <summary>
    /// Locks the project row until the end of the transaction and returns its current template
    /// version; <c>null</c> — no such project.
    /// </summary>
    /// <remarks>
    /// ✎ B74 P3 (D-576): the lock is the same <c>doc.Project</c> row (as in document creation), and "current" is the version of the PAIR
    /// (<see cref="UseTemplate"/>), read under this lock.
    /// </remarks>
    /// <remarks>
    /// ⚠ Only inside a transaction: without it the lock is released immediately, and two
    /// migrations of the same project would diverge from the plan that was checked.
    /// </remarks>
    public Task<int?> LockProjectVersionAsync(int projectId, CancellationToken ct);

    /// <summary>Project period keys in ascending order (RPT-STABLE Part B). Default implementation (wrappers) — an empty list.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> ListPeriodKeysAsync(int projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>Project documents in ascending <c>Id</c> order — the order in which the migration locks their structure.</summary>
    public Task<IReadOnlyList<long>> ListDocumentIdsAsync(int projectId, CancellationToken ct);

    /// <summary>Counts what lies in a project's documents.</summary>
    public Task<VersionMigrationScope> ReadScopeAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// The same, but only for periods ≥ <paramref name="fromPeriodKey"/> (RPT-STABLE Part B, migration "from a month"): values,
    /// submitted/approved pairs — only from these periods; the document header does not depend on a period. <c>0</c> — the whole project.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="fromPeriodKey">Effective start.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⚠ The default implementation (wrappers in tests) ignores the bound: migration of the whole project.</remarks>
    public Task<VersionMigrationScope> ReadScopeAsync(int projectId, int fromPeriodKey, CancellationToken ct)
        => ReadScopeAsync(projectId, ct);

    /// <summary>
    /// Non-empty header values of a project's documents for the given fields: document, field, reference entry and the flag
    /// "the document has submitted/approved sheets". Called ONLY when the request carries a Lookup map.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="headerFieldDefIds">Header fields of the source version.</param>
    /// <param name="max">Row ceiling: at most <c>max + 1</c> is returned (the excess is an overflow signal).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<HeaderLookupValueRow>> ListHeaderLookupValuesAsync(
        int projectId, IReadOnlyCollection<int> headerFieldDefIds, int max, CancellationToken ct);

    /// <summary>
    /// How many grants (of any kind: prohibition and permission) are on the listed sheets,
    /// tables and columns of the source version — those the new version has nowhere to copy.
    /// </summary>
    /// <remarks>
    /// ⚠ Not only <c>IsDeny</c>: a lower-level permission on a resource (Read under the project's Write)
    /// also narrows access — the finest level is taken — so losing it widens access.
    /// </remarks>
    public Task<int> CountDenyGrantsAsync(
        IReadOnlyCollection<int> sheetIds, IReadOnlyCollection<int> tableIds, IReadOnlyCollection<int> columnIds,
        CancellationToken ct);

    /// <summary>
    /// D-6: how many sheet copies (<c>doc.DocumentSheet.CopyOfId IS NOT NULL</c>) in the project's documents have a sheet
    /// of the source version that the target version does not have. Migration does not remove such a sheet: the copy is deleted first.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="sheetDefIds">Sheets of the source version with no counterpart in the target one.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountSheetCopiesAsync(int projectId, IReadOnlyCollection<int> sheetDefIds, CancellationToken ct);

    /// <summary>
    /// D-10-b: how many slice handovers (<c>doc.EditAssignment</c>) of the project that the migration would rename from table
    /// <c>X</c> to <c>Y</c> (the <c>Renamed</c> items of the map) would give a slice key that is already taken in the document (an existing
    /// handover under <c>Y</c>) — the write would fail on <c>UQ_EditAssignment</c>. Without a rename map — 0 with no round trip.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="plan">Migration plan (rename items and "from a month").</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountAssignmentRenameConflictsAsync(int projectId, VersionMigrationPlan plan, CancellationToken ct);

    /// <summary>
    /// How many ACTIVE bindings of methodologies to columns of the source version will not move: the column has
    /// no counterpart in the target version (<paramref name="columnMap"/>) or the corresponding column has no
    /// active binding of the same methodology and output (D-13).
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A binding lives on the methodology and is addressed by a column, while the column identifiers differ per version: after
    /// migration the run looks for bindings by columns of the TARGET version, and without a counterpart the computed column
    /// would stay empty without any error.
    /// </remarks>
    public Task<int> CountUnmappedBindingsAsync(
        int sourceVersionId, IReadOnlyDictionary<int, int> columnMap, CancellationToken ct);

    /// <summary>
    /// ✎ LAND-YEAR L3: the same with the month map — the binding of a non-monthly column is migrated when each of its monthly
    /// columns (<paramref name="monthColumnMap"/>) has an active binding of the same methodology and output.
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="columnMap">Source version column → target column (from the plan, 1:1).</param>
    /// <param name="monthColumnMap">Non-monthly column of the source version → its monthly columns of the target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The default implementation (wrappers in tests) does not see the month map: monthly columns count as not migrated —
    /// a refusal, not a silent permission.
    /// </remarks>
    public Task<int> CountUnmappedBindingsAsync(
        int sourceVersionId, IReadOnlyDictionary<int, int> columnMap,
        IReadOnlyDictionary<int, IReadOnlyList<int>> monthColumnMap, CancellationToken ct)
        => CountUnmappedBindingsAsync(sourceVersionId, columnMap, ct);

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): what the "non-monthly value → year anchor" step of the move to a year will do. For every cell
    /// of a column from <see cref="VersionMigrationPlan.AnchorColumns"/> that is not in the anchor (the smallest period of the year of the
    /// project's calendar, within the migration) — the values of the months of the same document, table and row (by <c>RowKey</c>): if they agree —
    /// a copy from the latest month; if they differ — a conflict. An anchor without such a row — outside the step (nothing is copied).
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="plan">Plan (column/table maps, "from a month", anchor columns).</param>
    /// <param name="maxConflicts">Ceiling of the conflict list.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default implementation (wrappers in tests) — no step.</remarks>
    public Task<VersionMigrationAnchorFill> ReadAnchorFillAsync(
        int projectId, VersionMigrationPlan plan, int maxConflicts, CancellationToken ct)
        => Task.FromResult(VersionMigrationAnchorFill.None);

    /// <summary>
    /// Collection mappings (<c>ext.EntityFieldMap</c>) that address columns of the source template version (D-1 RC20).
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A mapping has neither a project nor its own version: it addresses a column by the numeric <c>ColumnDefId</c> of a specific
    /// template version, and materialization looks for table instances precisely by this column. After the project is moved
    /// to another version, a mapping that stayed on the old column writes nothing (collection "succeeds", but the cells are empty).
    /// </remarks>
    public Task<IReadOnlyList<CollectionMappingRef>> ListCollectionMappingsAsync(int sourceVersionId, CancellationToken ct);

    /// <summary>
    /// Moves collection mappings from columns of the source version to columns of the target by the migration map (D-1 RC20).
    /// </summary>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="mappingIds">
    /// Which mappings exactly to move (a plan decision: taking into account the row mode and the target row). The rest,
    /// even with a column in the map, stay in place (a suspended mapping without a suitable place).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many mappings were moved.</returns>
    /// <remarks>
    /// ⚠ Only inside the migration transaction, after <see cref="LockProjectVersionAsync"/>: mappings and documents
    /// are switched together, otherwise collection would write by a mapping whose column no longer matches the project's version.
    /// Touches only mappings on a column (<c>TargetKind = Column</c>) with a key in the map — the rest (references, columns
    /// of other versions) are not touched.
    /// </remarks>
    public Task<int> RemapCollectionMappingsAsync(
        IReadOnlyDictionary<int, int> columnMap, IReadOnlyCollection<int> mappingIds, CancellationToken ct);

    /// <summary>
    /// How many OTHER projects (and their documents) are on the source template version (D-1b P3).
    /// </summary>
    /// <param name="projectId">Project being migrated (not counted).</param>
    /// <param name="versionId">Source version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Collection, event and window mappings are global (one target per mapping): after migration they point to the new
    /// version, and projects that stay on the old one stop collecting until they are migrated. Counts only —
    /// without a project list (non-disclosure).
    /// </remarks>
    public Task<ProjectsOnVersion> CountOtherProjectsOnVersionAsync(int projectId, int versionId, CancellationToken ct);

    /// <summary>
    /// Source event mappings (<c>ext.SourceEventMap</c> with fields) of a project's documents (D-1b RC20).
    /// </summary>
    /// <param name="documentIds">Documents of the project being migrated (a mapping belongs to a specific document).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Only mappings of THESE documents: mappings of other projects are neither read nor changed.
    /// </remarks>
    public Task<IReadOnlyList<EventMapRef>> ListEventMapsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// "Window = row" bindings (<c>ext.RowWindowMap</c>) on tables of both template versions (D-1b RC20).
    /// </summary>
    /// <param name="tableDefIds">Tables of the source and target versions (the target ones are needed to detect an occupied target).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RowWindowMapRef>> ListRowWindowMapsAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Moves event and window mappings to tables/columns of the target version, and the provenance of pulls
    /// (<c>ext.RowWindowValue</c>) of the project — to the new columns (D-1b RC20).
    /// </summary>
    /// <param name="projectId">Project being migrated (provenance — only of its table instances).</param>
    /// <param name="remap">What to migrate (plan decision).</param>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Only inside the migration transaction, after <c>ApplyAsync</c>. The composite keys <c>FK_RWM_*</c> are
    /// (TableDefId, ColumnDefId): the table and all columns change in ONE statement.
    /// </remarks>
    public Task RemapEventAndWindowMapsAsync(
        int projectId, ExtendedMappingRemap remap, IReadOnlyDictionary<int, int> columnMap, CancellationToken ct);

    /// <summary>
    /// Keys of published methodology versions bound to the target version that refer to columns
    /// of ANOTHER version of the same template (<c>MatchJson</c> rules and required inputs) and have NO counterpart by
    /// path (sheet/table/column) in the target version (C1: with a counterpart the key is translated on read).
    /// </summary>
    /// <param name="targetVersionId">Target template version.</param>
    /// <param name="limit">List ceiling (the rest is not needed: the refusal is single anyway).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Labels "methodology version rule|input sheet.table.column" of the foreign column; empty — all fine.</returns>
    /// <remarks>
    /// ⚠ A rule's <c>MatchJson</c>/<c>ColumnDefId</c> are column identifiers of a specific template version, while the methodology
    /// version is chosen by date, not by template version. After migration the document looks for keys among the columns of the
    /// TARGET version: the predicate never matches (the run computes nothing), and a <c>Block</c> requirement blocks
    /// saving. Only columns of versions of THE SAME template count as foreign — a methodology may serve
    /// other templates too. Active bindings, active rules, versions with <c>EffectiveFrom</c> (published and derived).
    /// </remarks>
    public Task<IReadOnlyList<string>> ListForeignMethodologyKeysAsync(
        int targetVersionId, int limit, CancellationToken ct);

    /// <summary>
    /// Users with a DIRECT assignment of a role that has grants on sheets/tables/columns
    /// of the source version being migrated: their cached profiles must be reset after the commit.
    /// </summary>
    /// <param name="plan">Migration plan.</param>
    /// <param name="limit">List ceiling; exceeding it — <see cref="GrantedUsers.Overflow"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<GrantedUsers> ListUsersWithGrantsAsync(VersionMigrationPlan plan, int limit, CancellationToken ct);

    /// <summary>
    /// Migrates the data of all project documents per the plan and switches the project
    /// version. Called only in a transaction, after
    /// <see cref="LockProjectVersionAsync"/>.
    /// </summary>
    public Task ApplyAsync(int projectId, int targetVersionId, VersionMigrationPlan plan, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="ApplyAsync(int, int, VersionMigrationPlan, CancellationToken)"/>, and after each
    /// command (batch) reports the stage and the number of changed rows.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targetVersionId">Target version.</param>
    /// <param name="plan">Migration plan.</param>
    /// <param name="onStep">Progress receiver; <c>null</c> — no progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The default implementation ignores progress (wrappers in tests that know only the four-argument call):
    /// the background job then simply does not see steps inside the transaction.
    /// </remarks>
    public Task ApplyAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep, CancellationToken ct)
        => ApplyAsync(projectId, targetVersionId, plan, ct);

    /// <summary>
    /// The same as the five-argument <c>ApplyAsync</c>, but before the HEAVY part (moving cells in ranges with separate
    /// commits) calls <paramref name="beforeCells"/> — everything that may fail and must roll back together with the migration
    /// (audit log, collection mappings), so that a failure does not leave some cells already migrated.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targetVersionId">Target version.</param>
    /// <param name="plan">Migration plan.</param>
    /// <param name="onStep">Progress receiver; <c>null</c> — no progress.</param>
    /// <param name="beforeCells">Actions in the migration transaction before the heavy part; <c>null</c> — none.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The default implementation (wrappers in tests) calls <paramref name="beforeCells"/> before the whole migration — for a store
    /// without range commits there is no difference: it is a single transaction anyway.
    /// </remarks>
    public async Task ApplyAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep,
        Func<CancellationToken, Task>? beforeCells, CancellationToken ct)
    {
        if (beforeCells is not null)
        {
            await beforeCells(ct).ConfigureAwait(false);
        }

        await ApplyAsync(projectId, targetVersionId, plan, onStep, ct).ConfigureAwait(false);
    }

    // ── Two transactions with an "migration in progress" marker (B1, P1-1/P1-2) ────────────────────────────────────────
    // The heavy part (cells, index, validation) goes in ranges with separate commits BETWEEN two transactions:
    // the first sets a committed marker on the project (writers and readers refuse with 409 ECR-DOC-4091), the second switches the version
    // and removes the marker atomically. Default implementations do nothing / do everything in the second transaction (wrappers in tests).

    /// <summary>Target version of an unfinished project migration (marker); <c>null</c> — no migration in progress.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int?> ReadMigrationMarkerAsync(int projectId, CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>Sets the "migration in progress" marker (in the caller's transaction, which also commits it).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targetVersionId">Target version.</param>
    /// <param name="plan">Plan (its map gives the fingerprint that recovery after an interruption compares a retry against; a different map - 422).</param>
    /// <param name="startedByUserId">Who started (in the marker: who/when).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task BeginMigrationAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, int? startedByUserId, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>Moves cells, formatting, rows, the search index and validation in ranges with commits (outside a transaction).</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targetVersionId">Target version.</param>
    /// <param name="plan">Plan.</param>
    /// <param name="onStep">Progress receiver.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task MoveDataAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// The rest of the migration in the caller's transaction: header, composition, instances, new rows, grants, project version and removal of the marker.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targetVersionId">Target version.</param>
    /// <param name="plan">Plan.</param>
    /// <param name="onStep">Progress receiver.</param>
    /// <param name="beforeFinish">Actions in the transaction before the finish (log, collection mappings).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task CompleteAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep,
        Func<CancellationToken, Task>? beforeFinish, CancellationToken ct)
        => ApplyAsync(projectId, targetVersionId, plan, onStep, beforeFinish, ct);
}
