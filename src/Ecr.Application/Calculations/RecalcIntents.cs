using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Calculations;

/// <summary>
/// integ-recalc-self-heal (E1, design §2 group A1–A4): the intents of the changes whose recalculation used to be enqueued
/// only AFTER the commit, with nothing but a log line on failure. Each is now written in the change's transaction.
/// </summary>
public static class RecalcIntents
{
    /// <summary>A1: project recalculation after a version migration (<see cref="MigrationRecalculation"/>).</summary>
    public const string MigrationRecalc = "MigrationRecalc";

    /// <summary>A2: documents of periods that left <c>Scheduled</c> (<see cref="IOpenedPeriodRecalculation"/>).</summary>
    public const string OpenedPeriod = "OpenedPeriod";

    /// <summary>A3: the range of a published methodology version (<see cref="MethodologyPublishRecalculation"/>).</summary>
    public const string MethodologyPublished = "MethodologyPublished";

    /// <summary>A3, one document and year of that range: written by the handler of <see cref="MethodologyPublished"/>.</summary>
    public const string MethodologyDocument = "MethodologyDocument";

    /// <summary>A4: dependents of a source sheet approved or reopened (<see cref="ISourceApprovalChangeTrigger"/>).</summary>
    public const string SourceApproval = "SourceApproval";

    /// <summary>
    /// A1 (rows) and months unlocked after a migration: given documents × periods of a project
    /// (<see cref="IProjectMonthsRecalculationJob"/>).
    /// </summary>
    public const string DocumentPeriods = "DocumentPeriods";

    /// <summary>A registry changed: the job marks the months without a run whose formulas read it (<c>RegistryMonthMarks</c>).</summary>
    public const string RegistryMonthMark = "RegistryMonthMark";

    /// <summary>
    /// A source is read in another state from now on: its dependents in one year (<see cref="Sources.SwitchDocumentSourceStateHandler"/>).
    /// The key is the target of the job it turns into.
    /// </summary>
    public const string SourceState = "SourceState";

    /// <summary>A binding or a row filter has changed: the calculations that ran meanwhile (<see cref="ChangedSettingsIntentHandler"/>).</summary>
    public const string ChangedSettings = "ChangedSettings";

    /// <summary>A template version has connected columns: the calculations that ran meanwhile (<see cref="Templates.TemplateConnectedIntentHandler"/>).</summary>
    public const string TemplateConnected = "TemplateConnected";

    /// <summary>A calculation has put a new run of a month into use: tell its readers and mark its submitted sheets, if the calculation could not.</summary>
    public const string MonthSwitched = "MonthSwitched";

    /// <summary>
    /// More sheets are not listed in one intent of <see cref="MonthSwitched"/>: then all sheets submitted at that moment are marked, and the sheets of a
    /// month closed for input go into further intents.
    /// </summary>
    internal const int MostSwitchedSheets = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A1 intent.</summary>
    /// <param name="projectId">Migrated project.</param>
    /// <param name="formulaTables">Tables whose formulas the migration added or changed (for the log).</param>
    /// <param name="requestedAt">When the migration committed.</param>
    public static RecalcIntent ForMigration(int projectId, int formulaTables, DateTime requestedAt)
        => Create(MigrationRecalc, Invariant($"project{projectId}"), new MigrationPayload(projectId, formulaTables, requestedAt));

    /// <summary>A2 intent.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="periodKeys">Periods that were opened.</param>
    public static RecalcIntent ForOpenedPeriods(int projectId, IEnumerable<int> periodKeys)
    {
        int[] keys = [.. periodKeys.Distinct().Order()];
        return Create(OpenedPeriod, Invariant($"project{projectId}:{string.Join(',', keys)}"), new OpenedPeriodPayload(projectId, keys));
    }

    /// <summary>The intent to mark the months without a run after a change of a registry.</summary>
    /// <remarks>The key names the registry: changes made before the job has started are one piece of work.</remarks>
    /// <param name="registryDefId">The registry that changed.</param>
    public static RecalcIntent ForRegistryMonthMark(int registryDefId)
        => Create(RegistryMonthMark, Invariant($"registry{registryDefId}"), new RegistryMonthMarkPayload(registryDefId));

    /// <summary>A3 intent.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="versionId">The published version.</param>
    /// <param name="at">Moment of the publication, before its months were listed; <c>null</c> - nobody marks months.</param>
    /// <param name="marked">The publication has marked months itself.</param>
    /// <param name="stored">Now, right before the commit of the publication; <c>null</c> - not known.</param>
    public static RecalcIntent ForMethodologyPublish(
        int methodologyId, int versionId, DateTime? at = null, bool marked = false, DateTime? stored = null)
        => Create(MethodologyPublished, Invariant($"version{versionId}"), new MethodologyPublishedPayload(methodologyId, versionId, at, marked, stored));

    /// <summary>One document and year of a published range.</summary>
    /// <remarks>The key names the periods, not the version: two publishes over the same periods are the same work.</remarks>
    /// <param name="part">Document, year and periods.</param>
    public static RecalcIntent ForMethodologyDocument(PublishRecalculationPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return Create(MethodologyDocument, Invariant($"doc{part.DocumentId}:{string.Join(',', part.PeriodKeys)}"), part);
    }

    /// <summary>How the keys of all parts of one document and year start: their periods are <c>{year}MM</c>.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    public static string MethodologyDocumentKeyStart(long documentId, int year) => Invariant($"doc{documentId}:{year:D4}");

    /// <summary>A4 intent.</summary>
    /// <param name="documentId">Source document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="change">Approved or reopened.</param>
    /// <param name="userId">Who acted.</param>
    /// <param name="approvedOverride">Admin override «approved dependents too»; <c>null</c> — none.</param>
    /// <param name="at">When the person acted: the override holds only for a limited time after it.</param>
    public static RecalcIntent ForSourceApproval(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId,
        ApprovedRecalculationOverride? approvedOverride, DateTime at)
        => Create(
            SourceApproval,
            Invariant($"doc{documentId}:sheet{sheetDefId}:p{periodKey}:{change}:u{userId}:o{approvedOverride?.UserId}:{approvedOverride?.ConfirmedAt?.Ticks}:{approvedOverride?.ImpactHash}:{approvedOverride?.Reason}"),
            new SourceApprovalPayload(documentId, sheetDefId, periodKey, change, userId, approvedOverride, at));

    /// <summary>Intent of given documents × periods of one project.</summary>
    /// <remarks>
    /// The pairs are IN the payload, not read again at the dispatch: the change knows them exactly in its transaction, and a retry
    /// depends neither on the retention of the audit nor on what later changes wrote there.
    /// </remarks>
    /// <param name="projectId">Project of the documents.</param>
    /// <param name="targets">Pairs; duplicates are merged.</param>
    /// <param name="closedEdit">
    /// An administrator has written into these closed months (AC-45): they are recalculated although they are closed. An intent of its
    /// own, so that no other change of the same months takes the permission over or takes it away.
    /// </param>
    /// <returns>The intent; <c>null</c> — no pairs, nothing to recalculate.</returns>
    public static RecalcIntent? ForDocumentPeriods(int projectId, IEnumerable<CalculationTarget> targets, bool closedEdit = false)
    {
        ArgumentNullException.ThrowIfNull(targets);
        DocumentPeriodsItem[] documents = [.. targets
            .GroupBy(t => t.DocumentId)
            .OrderBy(g => g.Key)
            .Select(g => new DocumentPeriodsItem(g.Key, [.. g.Select(t => t.PeriodKey.Value).Distinct().Order()]))];
        return documents.Length == 0
            ? null
            : Create(
                DocumentPeriods,
                ProjectKey(
                    projectId,
                    (closedEdit ? "closed;" : "")
                    + string.Join(';', documents.Select(d => Invariant($"{d.DocumentId}={string.Join(',', d.PeriodKeys)}")))),
                new DocumentPeriodsPayload(projectId, documents, closedEdit ? true : null));
    }

    /// <summary>Intent of <see cref="SourceState"/>.</summary>
    /// <remarks>Another switch of the same source and year is the same work: the job reads the state that is stored when it runs.</remarks>
    /// <param name="target">Target of the job.</param>
    /// <param name="request">What the job does.</param>
    /// <param name="userId">Who has switched the state.</param>
    public static RecalcIntent ForSourceState(string target, RegistryImpactRecalculationRequest request, int userId)
        => Create(SourceState, target, new SourceStatePayload(target, request, userId));

    /// <summary>Intent of <see cref="ChangedSettings"/>.</summary>
    /// <remarks>The moment is in the key: a later change must not take away the look for the calculations of an earlier one.</remarks>
    /// <param name="change">What was changed, with its identifier.</param>
    /// <param name="payload">The change.</param>
    internal static RecalcIntent ForChangedSettings(string change, ChangedSettingsPayload payload)
        => Create(ChangedSettings, Invariant($"{change}:{payload.At.Ticks}"), payload);

    /// <summary>Intent of <see cref="TemplateConnected"/>.</summary>
    /// <param name="payload">What was connected.</param>
    internal static RecalcIntent ForTemplateConnected(TemplateConnectedPayload payload)
        => Create(TemplateConnected, Invariant($"version{payload.TemplateVersionId}:{payload.Since.Ticks}"), payload);

    /// <summary>Intents of <see cref="MonthSwitched"/>: one, or more when a month closed for input has very many sheets.</summary>
    /// <remarks>
    /// The run is in the key: only this switch knows which run it has replaced, so a later one must not take its place. Longer lists are not cut: the
    /// readers of the whole year are told, or every submitted sheet of it is marked.
    /// </remarks>
    /// <param name="payload">What the switch has changed.</param>
    public static IReadOnlyList<RecalcIntent> ForSwitchedMonth(MonthSwitchedPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var closed = (payload.ClosedSheets ?? []).Chunk(MostSwitchedSheets).ToList();
        var bounded = payload with
        {
            SourceMonths = payload.SourceMonths.Count > 12 ? [] : payload.SourceMonths,
            SourceMonthsUnknown = payload.SourceMonthsUnknown || payload.SourceMonths.Count > 12,
            Sheets = payload.Sheets.Count > MostSwitchedSheets ? [] : payload.Sheets,
            AllSubmitted = payload.AllSubmitted || payload.Sheets.Count > MostSwitchedSheets,
            ClosedSheets = closed.Count > 0 ? closed[0] : null,
        };
        var key = Invariant($"doc{payload.DocumentId}:run{payload.RunId}");
        return
        [
            Create(MonthSwitched, key, bounded),
            .. closed.Skip(1).Select((sheets, i) => Create(
                MonthSwitched, Invariant($"{key}:closed{i + 1}"),
                bounded with { TellReaders = false, Sheets = [], AllSubmitted = false, ClosedSheets = sheets })),
        ];
    }

    /// <summary>Reads a payload.</summary>
    /// <typeparam name="T">Payload type of the kind.</typeparam>
    /// <param name="json">Stored payload.</param>
    public static T Read<T>(string json)
        => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidOperationException($"Empty {typeof(T).Name} payload.");

    private static RecalcIntent Create<T>(string kind, string key, T payload)
        => new(kind, Short(key, 200), JsonSerializer.Serialize(payload, Json));

    /// <summary>The project stays readable in a long key too: the submit gate looks for the intents of a project by the start of the key.</summary>
    private static string ProjectKey(int projectId, string work)
    {
        var start = Invariant($"project{projectId}:");
        return start + Short(work, 200 - start.Length);
    }

    private static string Short(string key, int longest)
        => key.Length <= longest ? key : "sha:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>Payload of <see cref="RegistryMonthMark"/>.</summary>
    /// <param name="RegistryDefId">The registry that changed.</param>
    public sealed record RegistryMonthMarkPayload(int RegistryDefId);

    /// <summary>A1 payload.</summary>
    public sealed record MigrationPayload(int ProjectId, int FormulaTables, DateTime RequestedAt);

    /// <summary>A2 payload.</summary>
    public sealed record OpenedPeriodPayload(int ProjectId, IReadOnlyList<int> PeriodKeys);

    /// <summary>A3 payload. One stored without a moment: its publication has looked for the calculations that ran during it by itself.</summary>
    public sealed record MethodologyPublishedPayload(
        int MethodologyId, int VersionId, DateTime? At = null, bool Marked = false, DateTime? Stored = null);

    /// <summary>A4 payload.</summary>
    public sealed record SourceApprovalPayload(
        long DocumentId, int SheetDefId, int PeriodKey, SourceApprovalChange Change, int? UserId,
        ApprovedRecalculationOverride? ApprovedOverride, DateTime At);

    /// <summary>Payload of <see cref="SourceState"/>.</summary>
    public sealed record SourceStatePayload(string Target, RegistryImpactRecalculationRequest Request, int UserId);

    /// <summary>Payload of <see cref="ChangedSettings"/>.</summary>
    /// <param name="MethodologyId">Methodology of the binding or the filter.</param>
    /// <param name="Tables">Tables whose numbers the change can alter.</param>
    /// <param name="At">Moment of the change, before its months were listed.</param>
    /// <param name="Marked">The change has marked months itself.</param>
    /// <param name="FormulasOnly">Only months of a version with the <c>Formulas</c> engine: a row filter reaches no other.</param>
    public sealed record ChangedSettingsPayload(int MethodologyId, IReadOnlyList<int> Tables, DateTime At, bool Marked, bool FormulasOnly = false);

    /// <summary>Payload of <see cref="TemplateConnected"/>.</summary>
    /// <param name="TemplateVersionId">The published version.</param>
    /// <param name="Tables">Tables with the connected columns.</param>
    /// <param name="Methodologies">Methodologies whose results the columns take.</param>
    /// <param name="Since">Before the calculated months were listed.</param>
    /// <param name="Stored">When the intent was stored, right before the commit.</param>
    public sealed record TemplateConnectedPayload(
        int TemplateVersionId, IReadOnlyList<int> Tables, IReadOnlyList<int> Methodologies, DateTime Since, DateTime Stored);

    /// <summary>Payload of <see cref="MonthSwitched"/>: identifiers only.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="PeriodKey">Month whose run was switched.</param>
    /// <param name="RunId">The run in use.</param>
    /// <param name="ReplacedRunId">The run it has replaced; <c>null</c> - the first one.</param>
    /// <param name="At">Moment of the switch.</param>
    /// <param name="TellReaders">The document may be read by others.</param>
    /// <param name="SourceHop">Link of the chain of sources.</param>
    /// <param name="PersonEdit">A person's change caused it.</param>
    /// <param name="SourceMonths">Months of the change, as far as they are known.</param>
    /// <param name="SourceMonthsUnknown">Nobody says the months: those of the whole year.</param>
    /// <param name="Sheets">Submitted sheets with a changed number.</param>
    /// <param name="AllSubmitted">Too many to list: all that were submitted.</param>
    /// <param name="UserId">Who asked for the calculation.</param>
    /// <param name="ClosedSheets">Sheets with a changed number in a month closed for input; <c>null</c> - none.</param>
    /// <param name="ReplacedHadNoResults">
    /// At the switch the replaced run had no result of the document, so finding none later does not mean that they were cleaned up. An intent stored
    /// before this was known has <c>false</c>.
    /// </param>
    public sealed record MonthSwitchedPayload(
        long DocumentId, int PeriodKey, long RunId, long? ReplacedRunId, DateTime At, bool TellReaders, int SourceHop, bool PersonEdit,
        IReadOnlyList<int> SourceMonths, bool SourceMonthsUnknown, IReadOnlyList<SwitchedSheet> Sheets, bool AllSubmitted, int? UserId,
        IReadOnlyList<ClosedSheet>? ClosedSheets = null, bool ReplacedHadNoResults = false);

    /// <summary>A sheet of <see cref="MonthSwitchedPayload"/>.</summary>
    /// <param name="SheetDefId">Sheet.</param>
    /// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="PeriodKey">Its month.</param>
    public sealed record SwitchedSheet(int SheetDefId, long? SheetCopyId, int PeriodKey);

    /// <summary>A sheet of <see cref="MonthSwitchedPayload"/> in a month closed for input.</summary>
    /// <param name="SheetDefId">Sheet.</param>
    /// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="PeriodKey">Its month.</param>
    /// <param name="OnlyYearTotal">Only a number of the year that is kept in this month has changed.</param>
    public sealed record ClosedSheet(int SheetDefId, long? SheetCopyId, int PeriodKey, bool OnlyYearTotal);

    /// <summary>Payload of <see cref="DocumentPeriods"/>.</summary>
    public sealed record DocumentPeriodsPayload(
        int ProjectId, IReadOnlyList<DocumentPeriodsItem> Documents,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        bool? ClosedEdit = null);

    /// <summary>Periods of one document.</summary>
    public sealed record DocumentPeriodsItem(long DocumentId, IReadOnlyList<int> PeriodKeys);
}

/// <summary>
/// A3 handler: splits the range of the version into one intent per document and year. Its result is the
/// <see cref="PublishRecalculationOutcome"/> shown to the publisher: how much is going to be recalculated.
/// </summary>
/// <remarks>
/// ⛔ It runs inside the publish request and in one transaction, so its cost must not depend on the number of documents: enqueueing
/// them here held the job queue for thousands of statements, and a second publish or an edit of the same documents waited for all of
/// them. The dispatcher takes each part in its own short transaction, and a part that fails is retried without the others.
/// <para>
/// G06: a calculation that ran during the publication may have read the version from before. Its months are marked again here, with the parts: a failure or
/// a stopped process leaves the intent waiting, and with it the look. A month that had no numbers yet is queued with the others. Three commands when
/// nothing ran, one of them for the tables of the methodology.
/// </para>
/// </remarks>
public sealed class MethodologyPublishedIntentHandler(
    IMethodologyStore methodologies,
    ICalculationBindingStore bindings,
    IRecalcOutbox outbox,
    IBindingMonthStore? bindingMonths = null,
    ICalculationTrigger? recalculation = null,
    IClock? clock = null) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MethodologyPublished;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MethodologyPublishedPayload>(payloadJson);
        var methodology = await methodologies.FindByVersionAsync(p.VersionId, ct).ConfigureAwait(false);
        if (methodology?.Versions.FirstOrDefault(v => v.Id == p.VersionId) is not { } version)
        {
            return RecalcIntentOutcome.Closed(
                string.Create(CultureInfo.InvariantCulture, $"Methodology version {p.VersionId} no longer exists"));
        }

        var plan = await MethodologyPublishRecalculation.PlanAsync(bindings, methodology, version, ct).ConfigureAwait(false);
        if (p.At is { } at && bindingMonths is { } months && clock is { } utc)
        {
            // Repeated much later: a calculation that began after the commit has read the new version. An older intent does not say when it was stored.
            DateTime Until()
                => p.Stored is { } stored && stored + Templates.TemplateOutputConnector.CommitTakes is var committed && committed < utc.UtcNow
                    ? committed
                    : utc.UtcNow;

            var tables = await bindings.ListReachedTablesAsync(methodology.Id, ct).ConfigureAwait(false);
            await OverlappingRunMark
                .WriteAsync(
                    months, tables, at, p.Marked,
                    token => OverlappingRunMark.ListInForceAsync(months, recalculation, tables, at, Until(), methodology, version, token),
                    published: true)
                .ConfigureAwait(false);

            // Marked by the publication or just now, but without numbers: the plan has only the calculated months.
            var going = await months.ListCalculatedDuringAsync(tables, at, Until(), ct).ConfigureAwait(false);
            plan = MethodologyPublishRecalculation.WithGoing(
                plan, going.Where(m => ReferenceEquals(methodology.VersionOn(m.PeriodEnd), version)), methodology.Id);
        }

        await outbox.AddDueAsync(RecalcIntents.MethodologyDocument, [.. plan.Select(RecalcIntents.ForMethodologyDocument)], ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(
            true, new PublishRecalculationOutcome(plan.Sum(p => p.PeriodKeys.Count), plan.Count, FailedPeriods: 0, Failed: false));
    }
}

/// <summary>Call-site steps of the outbox, so every change site reads the same way.</summary>
public static class RecalcOutboxSteps
{
    /// <summary>Inside the transaction: writes the intent; no outbox (direct constructor in tests) or no intent — nothing.</summary>
    /// <param name="outbox">Outbox; <c>null</c> — none.</param>
    /// <param name="intent">Intent; <c>null</c> — nothing to recalculate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored intent, or <c>null</c>.</returns>
    public static async Task<RecalcIntentRef?> TryAddAsync(this IRecalcOutbox? outbox, RecalcIntent? intent, CancellationToken ct)
        => outbox is null || intent is null ? null : await outbox.AddAsync(intent, ct).ConfigureAwait(false);

    /// <summary>
    /// Inside the transaction: the documents × periods whose numbers the change makes old, one intent per project. The gate of submit and
    /// approval holds them from the commit on, and the dispatcher queues their recalculation: nothing is left to do after the commit.
    /// </summary>
    /// <remarks>One command, whatever the number of documents and projects; no pairs - none.</remarks>
    /// <param name="outbox">Outbox.</param>
    /// <param name="targets">Pairs with the project of the document; duplicates are merged.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task AddDocumentsAsync(
        this IRecalcOutbox outbox, IEnumerable<(int ProjectId, CalculationTarget Target)> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        return outbox.AddDueAsync(RecalcIntents.DocumentPeriods, PerProject(targets), ct);
    }

    /// <summary>
    /// The same for a caller that queues the recalculation itself right after its commit (<see cref="IRecalcOutbox.AddForCallerAsync"/>):
    /// the number of recalculations and their speed stay as they are, only a lost one is caught.
    /// </summary>
    /// <param name="outbox">Outbox.</param>
    /// <param name="targets">Pairs with the project of the document; duplicates are merged.</param>
    /// <param name="held">Tickets the caller holds already.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What to close with <see cref="IRecalcOutbox.DoneByCallerAsync"/> when the recalculation is queued.</returns>
    public static Task<IReadOnlyList<RecalcIntentTicket>> AddDocumentsForCallerAsync(
        this IRecalcOutbox outbox, IEnumerable<(int ProjectId, CalculationTarget Target)> targets,
        IReadOnlyCollection<RecalcIntentTicket> held, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        return outbox.AddForCallerAsync(RecalcIntents.DocumentPeriods, PerProject(targets), held, ct);
    }

    private static IReadOnlyList<RecalcIntent> PerProject(IEnumerable<(int ProjectId, CalculationTarget Target)> targets)
        => [.. targets.GroupBy(t => t.ProjectId).OrderBy(g => g.Key).Select(g => RecalcIntents.ForDocumentPeriods(g.Key, g.Select(t => t.Target))!)];

    /// <summary>
    /// After the commit: the fast path of the stored intent; without one — the old after-commit call (no outbox).
    /// </summary>
    /// <param name="outbox">Outbox; <c>null</c> — none.</param>
    /// <param name="intent">Stored intent; <c>null</c> — none was written.</param>
    /// <param name="withoutOutbox">The old after-commit enqueue, used only when no intent was written.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task AfterCommitAsync(this IRecalcOutbox? outbox, RecalcIntentRef? intent, Func<Task> withoutOutbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(withoutOutbox);
        return outbox is not null && intent is { } stored ? outbox.DispatchNowAsync(stored, ct) : withoutOutbox();
    }
}
