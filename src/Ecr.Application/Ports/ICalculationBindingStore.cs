// src/Ecr.Application/Ports/ICalculationBindingStore.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>
/// Bindings of methodology results to document columns
/// (<c>cfg.CalculationBinding</c>, <c>D-69</c>).
/// </summary>
/// <remarks>
/// ⛔ The port is separate from <see cref="IMethodologyDraftStore"/> on purpose, and the boundary here
/// is not for convenience but by OWNER. Everything that port can do belongs to the methodology VERSION
/// and lives in the <c>calc</c> schema; a binding belongs to the TEMPLATE — it
/// references <c>cfg.ColumnDef</c>, survives all methodology versions
/// at once (key <c>MethodologyId</c>, not <c>MethodologyVersionId</c>) and
/// is not copied at all when a version is cloned.
///
/// ⛔ Without this port NOTHING created a binding — neither a handler nor a test —
/// and <c>RecalculationJob.BindingsAsync</c> quietly returned an empty list:
/// a document recalculation finished successfully without computing a single number
/// (directive No. 09, <c>W6</c> §3).
/// </remarks>
public interface ICalculationBindingStore
{
    /// <summary>
    /// Binding by its own address — the triple <c>UQ_CalculationBinding</c>;
    /// tracked, <c>null</c> — there is none yet.
    /// </summary>
    /// <param name="columnDefId">Receiver column.</param>
    /// <param name="methodologyId">Source methodology.</param>
    /// <param name="outputCode">Exactly which methodology output.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Binding or <c>null</c>.</returns>
    public Task<CalculationBinding?> FindAsync(
        int columnDefId, int methodologyId, string outputCode, CancellationToken ct);

    /// <summary>All bindings of a methodology, including disabled ones.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bindings in the order of column and output code.</returns>
    /// <remarks>
    /// ⚠ Disabled ones too: a binding invisible in the editor is the same answer
    /// "the calculation gave nothing" that cannot be explained.
    /// </remarks>
    public Task<IReadOnlyList<CalculationBinding>> ListAsync(
        int methodologyId, CancellationToken ct);

    /// <summary>
    /// The receiver column as the binding sees it; <c>null</c> — there is no such column
    /// or it was deleted.
    /// </summary>
    /// <param name="columnDefId">Receiver column.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Table, code and type of the column — or <c>null</c>.</returns>
    /// <remarks>
    /// ⛔ The binding's <c>TableDefId</c> is NOT accepted from outside, it is derived here.
    /// Both fields are already in the row, and they can diverge only silently:
    /// <c>RecalculationJob.BindingsAsync</c> looks up table instances by
    /// <c>TableDefId</c> and puts the value into the column — a binding with a foreign
    /// <c>TableDefId</c> simply would not work, with no error.
    ///
    /// ⚠ The method returns a ROW, not just <c>TableDefId</c> (as
    /// <c>FindTableOfColumnAsync</c> did before <c>ECR-TMPL-4227</c>): the column type
    /// is needed on the same path and at the same moment, and a second query about
    /// the same column would be a second truth about it.
    /// </remarks>
    public Task<BoundColumnRef?> FindColumnAsync(int columnDefId, CancellationToken ct);

    /// <summary>
    /// Column codes of each of the named tables — for the publication check
    /// "a methodology argument matches a column of the table it is
    /// bound to" (<c>ECR-CALC-0438</c>).
    /// </summary>
    /// <param name="tableDefIds">Tables whose columns are of interest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <c>TableDefId</c> → codes of its NOT deleted columns; a table without any
    /// column does not appear in the result at all.
    /// </returns>
    /// <remarks>
    /// ⚠ Deleted columns are excluded for the same reason as in
    /// <see cref="FindColumnAsync"/>: <c>CalculationInputBuilder</c>
    /// builds arguments from a live structure snapshot, and a soft-deleted column
    /// will not be taken there.
    /// </remarks>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ListColumnCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Which part of the named tables to reconcile with formula arguments (<c>ECR-CALC-0438</c>): only the tables of the
    /// "live" template version — the LATEST published (<c>Status = Published</c>; drafts and
    /// <c>Deprecated</c> do not count) version of the same template (D-400).
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology bindings (all template versions, a clone copies the bindings).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Subset of <paramref name="tableDefIds"/> for reconciliation. For each template: if among its tables there is
    /// a table of the newest published version — only those; otherwise (no bindings on the live version) — all tables
    /// of this template, as before D-400.
    /// </returns>
    /// <remarks>
    /// ⚠ A column added only in a new template version is absent from the TableDef of old versions (they are structurally
    /// immutable), while a clone copies the bindings and there is no API to delete them: without this filter a new argument would be blocked
    /// forever. The price — documents on older versions will not receive such an argument (<c>#ARG</c>) — this is
    /// a consequence of D-400, not an error.
    /// </remarks>
    public Task<IReadOnlyList<int>> ListLiveTableDefIdsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Column code → code of the registry it points to (<c>Lookup</c>), in the named tables — for
    /// typing the <c>@Col</c> arguments in the publication registry checks (RC14, L2-4/P3).
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology binding.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Only unambiguous answers: a code that leads to different registries in different tables is skipped.</returns>
    public Task<IReadOnlyDictionary<string, string>> ListLookupRegistryCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Columns of a template VERSION to which an active methodology output is bound —
    /// for the publication check "a computed column has a source"
    /// (<c>ECR-TMPL-4226</c>).
    /// </summary>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column identifiers; an empty set — there are no bindings.</returns>
    /// <remarks>
    /// ⛔ The question is asked of the VERSION, not of the methodology: publication does not know
    /// in advance which methodologies someone bound to its columns, and enumerating them
    /// through <see cref="ListAsync"/> would mean first learning the list of
    /// methodologies — which there is nowhere to get.
    ///
    /// ⚠ Only <c>IsActive</c>: a disabled binding calculates nothing
    /// (<c>RecalculationJob</c> does not take it), so for the column it is not a source.
    ///
    /// ⚠ <c>cfg.CalculationBinding</c> has no <c>TemplateVersionId</c> of its own:
    /// the version is reached via <c>ColumnDef → TableDef → SheetDef</c> — the same way
    /// as for <c>cfg.TableRelationDef</c>.
    /// </remarks>
    public Task<IReadOnlySet<int>> ListBoundColumnIdsAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Active bindings of columns of a template VERSION to methodologies that have no
    /// published version — for the publication check (D-R2, <c>ECR-CALC-0422</c>).
    /// </summary>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Offending bindings; an empty list — all is well.</returns>
    /// <remarks>
    /// ⛔ Such a binding fails the WHOLE document recalculation
    /// (<c>MethodologyResolver.ResolveVersionAsync</c>: «bound to a table but has no
    /// published version"), together with methodologies that are published. Only active ones:
    /// a disabled binding calculates nothing (<c>RecalculationJob</c> does not take it), so
    /// disabling is a way to remove the refusal. Deleted columns do not count.
    /// </remarks>
    public Task<IReadOnlyList<UnpublishedMethodologyBinding>> ListBindingsToUnpublishedMethodologiesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Methodology output code → scale of the column this output goes into
    /// (<c>cfg.ColumnDef.Scale</c>).
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Codes of actively bound outputs; a <c>null</c> value — the column
    /// does not declare a scale. An output without any active binding is absent
    /// from the result altogether.
    /// </returns>
    /// <remarks>
    /// ⚠ The question is asked of the store, not of the metadata snapshot: how many decimal places
    /// a result carries is the configuration of the receiver column (human decision
    /// 2026-09-20), and the "output → column" link lives only in
    /// <c>cfg.CalculationBinding</c>, which <c>TemplateVersionSnapshot</c>
    /// does not have.
    ///
    /// ⛔ One output can be bound to SEVERAL columns (different tables,
    /// different templates). Rounding by the narrowest of them would mean that a column with
    /// two decimal places silently cuts the number for the one that asked for sixteen —
    /// so the widest scale is taken, and a column without a declared scale
    /// (that is, "all digits") wins over any number.
    /// </remarks>
    public Task<IReadOnlyDictionary<string, byte?>> ListOutputScalesAsync(
        int methodologyId, CancellationToken ct);

    /// <summary>
    /// Code and name of each of the named tables — so that the list of bindings shows
    /// the table by a human name, not by a raw <c>TableDefId</c>.
    /// </summary>
    /// <param name="tableDefIds">Tables of the bindings.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>TableDefId</c> → code and name; an unknown table is absent from the result.</returns>
    /// <remarks>One query for the whole list, not a query per binding.</remarks>
    public Task<IReadOnlyDictionary<int, BoundTableName>> ListTableNamesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// ✎ fx-live-leftovers-2 (AC-2): column names of the named tables by code — so that "Read by the script" shows the column
    /// name, not the code <c>Land_Measure_…</c>. A code in several tables (template versions) — the name of the table with the larger Id.
    /// </summary>
    /// <param name="tableDefIds">Tables of the methodology bindings.</param>
    /// <param name="columnCodes">Column codes that are needed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Column code (case-insensitive) → name; an unknown code is absent from the result.</returns>
    /// <remarks>Default implementation (test stubs) — empty: the list shows the code, as before.</remarks>
    public Task<IReadOnlyDictionary<string, Ecr.Domain.ValueObjects.LocalizedText>> ListColumnNamesAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> columnCodes, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, Ecr.Domain.ValueObjects.LocalizedText>>(
            new Dictionary<string, Ecr.Domain.ValueObjects.LocalizedText>(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Registries of the <c>Lookup</c> columns of tables the methodology is bound to (active or not) —
    /// where the records of the <c>@Arg</c> arguments come from (audit L7-06).
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Registry identifiers without repeats; empty — there are no substitutions.</returns>
    /// <remarks>
    /// ⛔ <c>REGFIELD(@Stream, 'NAME')</c> has no registry code as a literal: without this
    /// list the binding snapshot did not contain it, and every row gave <c>#REF</c>.
    ///
    /// ⛔ Inactive bindings count too (D-556): bindings of a not yet published methodology are inactive until its
    /// version is published, while the publication golden set is computed BEFORE that. With the <c>IsActive</c> filter the snapshot of the
    /// golden test had no registry of the Lookup column, and <c>REGFIELD(@Land_TypeFuel, 'NAME')</c> gave
    /// <c>#REF</c> (category rule C12_03). An extra registry in the snapshot harms nothing: it is just an additional
    /// list of records to read.
    /// </remarks>
    public Task<IReadOnlyList<int>> ListLookupRegistryIdsAsync(int methodologyId, CancellationToken ct);

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: <see cref="ListLookupRegistryIdsAsync(int, CancellationToken)"/> for a set of methodologies —
    /// in one query per recalculation job, not per binding × period.
    /// </summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Methodology → the same as a single call would give (without repeats, ascending); a methodology without lookup registries
    /// is absent from the dictionary.
    /// </returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListLookupRegistryIdsForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: <see cref="ListOutputScalesAsync(int, CancellationToken)"/> for a set of methodologies — in one
    /// query; the in-memory grouping is the same (codes case-insensitive, "a column without a scale wins", the
    /// sample ceiling — per EACH methodology, as in a single call).
    /// </summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Methodology → the same as a single call would give; a methodology without bindings is absent from the dictionary.</returns>
    public Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> ListOutputScalesForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>All active bindings of the columns of a template VERSION (P2-1): for the duplicate check on publication.</summary>
    /// <remarks>
    /// The check is only on publication, not on PUT: replacing a source is done with two PUTs ("bind the new →
    /// unbind the old", D-215), and between them a duplicate is legitimate.
    /// </remarks>
    /// <param name="templateVersionId">Version being published.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Bindings by ascending <c>Id</c>; deleted columns do not count.</returns>
    public Task<IReadOnlyList<ActiveColumnBinding>> ListActiveBindingsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Queues a binding for insertion; saved by <c>IUnitOfWork</c>.</summary>
    /// <param name="binding">New binding.</param>
    public void Add(CalculationBinding binding);
}

/// <summary>Receiver column of a binding: everything that needs to be known about it on write.</summary>
/// <param name="TableDefId">Table that owns the column.</param>
/// <param name="Code">Column code — for diagnostics that name the culprit.</param>
/// <param name="DataType">
/// Column type. A methodology output can be bound only to a COMPUTED
/// column (<c>ColumnDef.IsComputed</c>) — otherwise <c>ECR-TMPL-4227</c>.
/// </param>
/// <param name="Header">✎ ms-script-inputs-names: column header (human name); <c>null</c> — not loaded.</param>
public sealed record BoundColumnRef(
    int TableDefId,
    string Code,
    Ecr.Domain.Enums.CellDataType DataType,
    Ecr.Domain.ValueObjects.LocalizedText? Header = null);

/// <summary>Active binding of a column to a methodology without a published version.</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="MethodologyCode">Its code — for a refusal that names the culprit.</param>
/// <param name="TableCode">Table code of the column.</param>
/// <param name="ColumnCode">Column code.</param>
/// <param name="OutputCode">Bound output.</param>
public sealed record UnpublishedMethodologyBinding(
    int MethodologyId, string MethodologyCode, string TableCode, string ColumnCode, string OutputCode);

/// <summary>Active binding of a column of a template version — for the duplicate check on publication.</summary>
/// <param name="ColumnDefId">Receiver column.</param>
/// <param name="TableCode">Table code.</param>
/// <param name="ColumnCode">Column code.</param>
/// <param name="MethodologyCode">Methodology code.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="MatchJson">Row predicate.</param>
/// <param name="HasSelectionRules">
/// A published methodology version has active <c>MethodologyRule</c> or <c>MethodologyCategoryRule</c>:
/// the methodology for a row is chosen by rules (RC14, Land).
/// </param>
public sealed record ActiveColumnBinding(
    int ColumnDefId, string TableCode, string ColumnCode, string MethodologyCode, string OutputCode, string MatchJson,
    bool HasSelectionRules = false);

/// <summary>Binding table as the configurator names it.</summary>
/// <param name="Code">Table code.</param>
/// <param name="NameL10n">Table name in the catalog languages.</param>
public sealed record BoundTableName(string Code, Ecr.Domain.ValueObjects.LocalizedText NameL10n);
