// src/Ecr.Application/Workflow/OutOfDateApproval.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>A sheet changed after the calculation the numbers come from.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCode">Its code.</param>
/// <param name="SheetName">Its name.</param>
/// <param name="PeriodKey">Month the changed value is kept under; <c>null</c> - another month, not known which, or one in which the person does not see the sheet.</param>
/// <param name="ChangedAt">Last change, UTC; <c>null</c> - kept back: the person sees only a part of the sheet, in the month approved or in that of the change, and the change may lie in the rest.</param>
/// <param name="ChangedBy">Who made it; <c>null</c> - the system, or kept back together with the time.</param>
/// <param name="Cause">Origin of the change, as in the history of the sheet.</param>
public sealed record OutOfDateChange(
    int SheetDefId, string SheetCode, LocalizedText SheetName, int? PeriodKey, DateTime? ChangedAt, string? ChangedBy, string Cause);

/// <summary>A sheet whose results are read and which was not calculated after its own inputs changed.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="SheetCode">Its code.</param>
/// <param name="SheetName">Its name.</param>
/// <param name="NeverCalculated">It was never calculated in this month.</param>
public sealed record OutOfDateSource(int SheetDefId, string SheetCode, LocalizedText SheetName, bool NeverCalculated);

/// <summary>A registry the calculation uses and which changed after it.</summary>
/// <param name="Code">Its code.</param>
/// <param name="Name">Its name.</param>
/// <param name="ChangedAt">Last change, UTC.</param>
public sealed record OutOfDateRegistry(string Code, LocalizedText Name, DateTime ChangedAt);

/// <summary>Why the numbers of a submitted sheet are out of date; the dialog and the refusal without a confirmation show the same.</summary>
/// <param name="Hash">Mark of these facts; goes back with the approval as the confirmation.</param>
/// <param name="State"><see cref="Changed"/> or <see cref="NeverCalculated"/>.</param>
/// <param name="CalculatedAt">Since when the numbers hold their inputs: the start of their calculation; <c>null</c> - never calculated.</param>
/// <param name="Changes">Sheets changed since then, newest first; those the person sees only a part of at the end.</param>
/// <param name="Behind">Sheets read by this one that were not calculated again.</param>
/// <param name="Registries">Registries changed since then, by code.</param>
/// <param name="HiddenSheets">How many more sheets there are that the person may not see.</param>
public sealed record OutOfDateFacts(
    string Hash, string State, DateTime? CalculatedAt, IReadOnlyList<OutOfDateChange> Changes, IReadOnlyList<OutOfDateSource> Behind,
    IReadOnlyList<OutOfDateRegistry> Registries, int HiddenSheets)
{
    /// <summary>Inputs changed after the calculation.</summary>
    public const string Changed = "changed";

    /// <summary>The month was never calculated.</summary>
    public const string NeverCalculated = "neverCalculated";

    /// <summary>A sheet that is read was not calculated after its inputs changed.</summary>
    public const string NotCalculatedAgain = "notCalculatedAgain";
}

/// <summary>
/// The approval of a sheet whose numbers got out of date after the submission: allowed to a person who was told so and confirms it
/// (decision of the owner). The number stays as it is and so does its mark.
/// </summary>
public sealed class OutOfDateApproval(
    IMethodologyStore methodologies,
    ITemplateVersionStore versions,
    IMetadataCache metadata,
    IDocumentStore documents,
    IAccessDecisionService access,
    IChangedInputStore changedInputs,
    IProjectVersionTimeline timeline,
    IColumnPathMapper columnPaths,
    IScriptRuntimeStore? scriptRuntime = null,
    IPeriodStore? periods = null,
    IMonthColumnRouter? monthRouter = null,
    IWorkflowStore? workflow = null)
{
    /// <summary>The refusal without a confirmation.</summary>
    public const string RequiredMessageKey = "err.ECR-DOC-0409.approvalOutOfDate";

    /// <summary>The refusal of a confirmation of facts that are different by now.</summary>
    public const string ChangedMessageKey = "err.ECR-DOC-0409.approvalOutOfDateChanged";

    /// <summary>
    /// Something was calculated or written into the month between the facts and the lock: the person looks once more. The facts are not
    /// found again under the lock: that is a read for every sheet this one reads, and nobody can write meanwhile.
    /// </summary>
    public const string MovedMessageKey = "err.ECR-DOC-0409.approvalMonthMoved";

    /// <summary>What was found before the lock, and the state of the month it belongs to.</summary>
    /// <param name="Month">The state of the month.</param>
    /// <param name="Facts"><c>null</c> - the numbers hold their inputs.</param>
    /// <param name="ReadsOldNumbers">The sheet reads old numbers of other sheets or months, whatever the state of this month says.</param>
    /// <param name="TemplateVersionId">Template version of the month.</param>
    public sealed record Ahead(CalculationFreshness Month, OutOfDateFacts? Facts, bool ReadsOldNumbers = false, int TemplateVersionId = 0);

    /// <summary>What the approval stands for, found under the lock.</summary>
    /// <param name="KnownOutOfDate">The reason to keep with the approval; <c>null</c> - the sheet is up to date.</param>
    /// <param name="Since">
    /// Start of the calculation of its numbers; <c>null</c> - never calculated, or the reason says it.
    /// </param>
    public sealed record Judged(string? KnownOutOfDate, DateTime? Since);

    /// <summary>The facts for the person; <c>null</c> - the numbers hold their inputs, or no methodology writes to the sheet.</summary>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="key">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="sheetCopyId">The copy that is approved; <c>null</c> - the original.</param>
    public async Task<Ahead> FindAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey key, CancellationToken ct, long? sheetCopyId = null)
    {
        // The state of the month first: what is written between the reads makes it older than the facts, and they are read again.
        var month = await MonthAsync(documentId, key, ct).ConfigureAwait(false);
        var versionId = await Documents.DocumentPeriodVersion.GetAsync(documents, documentId, key.Value, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);

        // The question the submission asks. A sheet without a methodology, and one that reads an old number of another month, has no other.
        var read = await new OldNumbersRead(
                methodologies, versions, snapshot, versionId, documentId, key.Value, periods,
                yearLayout: await Documents.YearDocumentPeriods.HoldsYearAsync(monthRouter, versionId, documentId, key.Value, ct).ConfigureAwait(false),
                asked: month, workflow: workflow,
                readerCopy: sheetCopyId is { } copyId ? (sheetDefId, copyId) : null)
            .CausesAsync(sheetDefId, ct).ConfigureAwait(false);
        var readsOld = read != OldNumbersRead.Causes.None;
        return new Ahead(
            month,
            month.MayHaveSheetBehind || readsOld
                ? await FactsAsync(profile, month, read, versionId, snapshot, documentId, sheetDefId, key, ct).ConfigureAwait(false)
                : null,
            readsOld,
            versionId);
    }

    /// <summary>
    /// Refuses the approval of an out-of-date sheet unless the person confirmed exactly what is true now. Under the exclusive lock of the
    /// sheet; one command.
    /// </summary>
    /// <param name="ahead">What was found before the lock.</param>
    /// <param name="confirmed">Mark of the facts the person saw.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="key">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException">Not confirmed, or the facts are different by now.</exception>
    public async Task<Judged> EnsureConfirmedAsync(
        Ahead ahead, string? confirmed, long documentId, int sheetDefId, PeriodKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ahead);
        var month = await MonthAsync(documentId, key, ct).ConfigureAwait(false);
        var same = SameState(ahead.Month, month);
        if (same ? ahead.Facts is null : !month.MayHaveSheetBehind && !ahead.ReadsOldNumbers && month.LostFormulaTables.Count == 0
            && month.HeaderChangedAt is null && month.RenamedSheetTables.Count == 0)
        {
            return new Judged(null, CalculatedFrom(month, sheetDefId));
        }

        if (!same || ahead.Facts is not { } facts)
        {
            throw new ConcurrencyConflictException(
                Domain.Errors.ErrorCodes.DocumentSubmitted,
                "Something was calculated or written into the month while the approval was waiting; the approval is not recorded.",
                new Dictionary<string, object?> { ["messageKey"] = MovedMessageKey });
        }

        if (string.Equals(confirmed?.Trim(), facts.Hash, StringComparison.Ordinal))
        {
            return new Judged(OutOfDateRecord.Write(facts), null);
        }

        var first = string.IsNullOrWhiteSpace(confirmed);
        throw new ConcurrencyConflictException(
            Domain.Errors.ErrorCodes.DocumentSubmitted,
            first
                ? "The numbers of the sheet are out of date; the approval needs a confirmation of that."
                : "What the person confirmed is not what is true now; the approval is not recorded.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = first ? RequiredMessageKey : ChangedMessageKey,
                ["count"] = (facts.Changes.Count + facts.Behind.Count + facts.Registries.Count + facts.HiddenSheets).ToString(CultureInfo.InvariantCulture),
                ["outOfDate"] = facts,
            });
    }

    private Task<CalculationFreshness> MonthAsync(long documentId, PeriodKey key, CancellationToken ct)
        => SheetMonthState.FreshnessAsync(methodologies, documentId, key.Value, null, ct);

    /// <summary>
    /// Since when the numbers of the sheet hold their inputs, the moment it is judged by: a run starts before it reads them, so an edit during the
    /// run is after it, though before the end of the run.
    /// </summary>
    private static DateTime? HoldsSince(CalculationFreshness own, int sheetDefId)
        => own.CalculatedAt is null ? null : own.Sheets?.Of(sheetDefId).At ?? own.RunStartedAt;

    /// <summary>As <see cref="HoldsSince"/>, and nothing for a sheet that no run is known to have calculated.</summary>
    private static DateTime? CalculatedFrom(CalculationFreshness month, int sheetDefId)
        => month.Sheets is { } sheets && !sheets.Of(sheetDefId).Calculated ? null : HoldsSince(month, sheetDefId);

    private static bool SameState(CalculationFreshness a, CalculationFreshness b)
        => a.RunStartedAt == b.RunStartedAt && a.CalculatedAt == b.CalculatedAt && a.InputsChangedAt == b.InputsChangedAt
           && a.LastInputAt == b.LastInputAt && a.ChangedRegistryCodes.SequenceEqual(b.ChangedRegistryCodes) && a.LostFormulaTables.SequenceEqual(b.LostFormulaTables)
           && a.HeaderChangedAt == b.HeaderChangedAt && a.RenamedSheetTables.SequenceEqual(b.RenamedSheetTables)
           && a.NeverCalculated == b.NeverCalculated && a.ApprovedSheets.SequenceEqual(b.ApprovedSheets)
           && (a.Sheets?.Entries ?? new Dictionary<int, Calculations.SheetMoments.Moment>())
               .SequenceEqual(b.Sheets?.Entries ?? new Dictionary<int, Calculations.SheetMoments.Moment>());

    private async Task<OutOfDateFacts?> FactsAsync(
        AccessProfile profile, CalculationFreshness month, OldNumbersRead.Causes read, int versionId, TemplateVersionSnapshot snapshot,
        long documentId, int sheetDefId, PeriodKey key, CancellationToken ct)
    {
        var tables = snapshot.Sheets.Where(s => s.Id == sheetDefId).SelectMany(s => s.Tables).Where(t => !t.IsDeleted).Select(t => t.Id).ToList();
        if (tables.Count == 0)
        {
            return null;
        }

        var bound = await methodologies.GetMethodologyIdsBoundToTablesAsync(tables, ct).ConfigureAwait(false) ?? [];
        var sheet = await SubmitBlockChecks.FreshnessOfSheetAsync(
            methodologies, versions, scriptRuntime, snapshot, versionId, tables, bound, documentId, key.Value, mostSources: int.MaxValue, ct)
            .ConfigureAwait(false);

        // The submission does not stop for a changed registry, so its answer says nothing about one; the person who approves is told.
        var registries = month.ChangedRegistryCodes.Count == 0
            ? []
            : await RegistriesAsync(snapshot, month, sheet, tables, bound, documentId, key, ct).ConfigureAwait(false);
        if (read.Formulas.Count > 0)
        {
            var more = await changedInputs.RegistriesOfFormulasAsync(read.Codes, read.Formulas, ct).ConfigureAwait(false);
            registries = [.. registries.UnionBy(more, r => r.Code).OrderBy(r => r.Code, StringComparer.Ordinal)];
        }

        if (sheet is not { IsBehind: true } && registries.Count == 0 && read.Lost.Count == 0 && read.Changed.Count == 0)
        {
            return null;
        }

        sheet ??= new SubmitBlockChecks.SheetFreshness(month with { InputsChangedAt = null, NeverCalculated = false }, [], tables);

        // Every sheet that is behind was calculated at a moment of its own; from the oldest one on nothing is missed.
        var old = sheet.Behind.Where(b => b.Of.IsStale).Select(b => (b.Sheet.Id, b.Of, b.Tables)).ToList();
        if (sheet.Own.IsStale)
        {
            old.Add((sheetDefId, sheet.Own, sheet.Tables));
        }

        var since = old.Min(o => o.Of.Sheets?.Of(o.Id).At ?? o.Of.RunStartedAt);
        var changed = since is { } from
            ? await changedInputs.LastBySheetAsync(
                documentId, key.Value, from, old.Exists(o => o.Tables is null) ? null : [.. old.SelectMany(o => o.Tables!).Distinct().Order()],
                sheet.Methodologies, snapshot, ct)
                .ConfigureAwait(false)
            : [];

        // The formulas of an edit, of the header or of the name of a sheet that were not worked out: known by the mark, whether or not a methodology reads the sheet.
        var ofFormulas = read.Lost.Select(l => (l.SheetDefId, l.Month, l.At, Cause: Documents.CellChangeOrigins.FormulasNotWorkedOut))
            .Concat(read.Changed)
            .OrderByDescending(c => c.At).DistinctBy(c => (c.SheetDefId, c.Month));
        changed =
        [
            .. changed.Concat(ofFormulas.Where(l => !changed.Any(c => c.SheetDefId == l.SheetDefId && c.PeriodKey == l.Month))
                    .Select(l => new ChangedInput(l.SheetDefId, l.Month, l.At, null, null, l.Cause)))
                .OrderByDescending(c => c.ChangedAt).ThenBy(c => c.SheetDefId).ThenBy(c => c.PeriodKey),
        ];

        var names = snapshot.Sheets.ToDictionary(s => s.Id);
        var anyMonth = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyMonth.InPeriod(key);
        bool Sees(int id) => names.ContainsKey(id) && readable.CanReadSheet(id);
        // Another month may stand on another version of the template: the sheet is asked there too.
        var asked = await SheetsOfOtherMonths.LoadAsync(
            profile, anyMonth, snapshot, documentId, key.Value, [.. changed.Select(c => (c.SheetDefId, c.PeriodKey))], documents, timeline, columnPaths, ct)
            .ConfigureAwait(false);
        bool InAll(ChangedInput c, Func<int, bool> sees) => asked(c.SheetDefId, c.PeriodKey)?.All(sees) == true;
        int? MonthToTell(ChangedInput c)
            => c.PeriodKey is { } m && (m == key.Value || InAll(c, anyMonth.InPeriod(new(m)).CanReadSheet)) ? m : null;
        // Newest first, those without a time at the end: their place in the order would tell it.
        var changes = changed.Where(c => Sees(c.SheetDefId))
            .Select(c => (Change: c, Whole: InAll(c, id => readable.SeesWholeSheet(id, c.PeriodKey))))
            .OrderBy(c => c.Whole ? 0 : 1).ThenBy(c => c.Whole ? 0 : c.Change.SheetDefId)
            .Select(c => new OutOfDateChange(
                c.Change.SheetDefId, names[c.Change.SheetDefId].Code, names[c.Change.SheetDefId].NameL10n, MonthToTell(c.Change),
                c.Whole ? c.Change.ChangedAt : null, c.Whole ? c.Change.ByName : null, c.Change.Cause)).ToList();
        var behind = sheet.Behind.Where(b => Sees(b.Sheet.Id))
            .Select(b => new OutOfDateSource(b.Sheet.Id, b.Sheet.Code, b.Sheet.NameL10n, b.Of.NeverCalculated)).ToList();
        var hidden = changed.Select(c => c.SheetDefId).Concat(sheet.Behind.Select(b => b.Sheet.Id)).Distinct().Count(id => !Sees(id));
        var state = sheet.Own.NeverCalculated ? OutOfDateFacts.NeverCalculated : OutOfDateFacts.Changed;
        return new OutOfDateFacts(
            Hash(state, sheet, changed, registries), state,
            HoldsSince(sheet.Own, sheetDefId) ?? (registries.Count > 0 || read.Lost.Count > 0 || read.Changed.Count > 0 ? month.RunStartedAt : null), // Only formulas calculate the sheet.
            changes, behind, [.. registries.Select(r => new OutOfDateRegistry(r.Code, r.Name, r.ChangedAt))], hidden);
    }

    /// <summary>The changed registries behind the numbers of the sheet; an approved sheet that is read keeps its numbers, whatever changed.</summary>
    private Task<IReadOnlyList<ChangedRegistry>> RegistriesAsync(
        TemplateVersionSnapshot snapshot, CalculationFreshness month, SubmitBlockChecks.SheetFreshness? sheet, List<int> own, IReadOnlyList<int> bound,
        long documentId, PeriodKey key, CancellationToken ct)
    {
        var open = snapshot.Sheets.Where(s => !month.ApprovedSheets.Contains(s.Id)).SelectMany(s => s.Tables).Where(t => !t.IsDeleted)
            .Select(t => t.Id).ToHashSet();
        return changedInputs.RegistriesAsync(
            documentId, key.Value, sheet?.Methodologies ?? bound,
            [.. own.Union(sheet?.SourceTables ?? []).Where(open.Contains)],
            [.. open.Where(t => sheet is null ? own.Contains(t) : sheet.Tables?.Contains(t) != false || sheet.SourceTables.Contains(t))], ct);
    }

    private static string Hash(
        string state, SubmitBlockChecks.SheetFreshness sheet, IReadOnlyList<ChangedInput> changed, IReadOnlyList<ChangedRegistry> registries)
    {
        var text = new StringBuilder(state).Append('|').Append(sheet.Own.RunStartedAt?.Ticks);
        foreach (var c in changed)
        {
            text.Append(CultureInfo.InvariantCulture, $"|{c.SheetDefId}/{c.PeriodKey}/{c.ChangedAt.Ticks}/{c.ByUserId}/{c.Cause}");
        }

        foreach (var b in sheet.Behind)
        {
            text.Append(CultureInfo.InvariantCulture, $"|{b.Sheet.Id}/{b.Of.NeverCalculated}/{b.Of.RunStartedAt?.Ticks}");
        }

        foreach (var r in registries)
        {
            text.Append(CultureInfo.InvariantCulture, $"|{r.Code}/{r.ChangedAt.Ticks}");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }
}
