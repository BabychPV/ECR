using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: an approved sheet goes on showing what was approved. Bindings are read live, so a change that would alter
/// an approved number is refused; the way out is to return the sheets to work first.
/// </summary>
/// <remarks>
/// <para>
/// "Would alter" is decided from what is stored: the sheet with the table (the original or a copy) is approved and the current run of the
/// month holds results of the output for the table. Without such results nothing is shown today, and a run does not calculate an approved
/// sheet, so the change passes. Whether the value would come out the same is not looked at: such a change is refused too.
/// </para>
/// <para>
/// ⛔ Race with an approval. A sheet that is only submitted can be approved between this check and the commit, so its lock is taken
/// (<see cref="ISheetEditGate"/>, shared) and its state read again: an approval that has begun is waited for and seen. One that begins later
/// waits for this commit. A sheet that is not submitted yet is not locked: it can be submitted and approved between the check and the
/// commit. The moment of the change is therefore taken before the check, so every approval the check did not see is later than the change
/// and the month stays marked as out of date; after the commit the approved sheets are read again and named in the log. The change is not
/// undone.
/// Order of the locks: row of the template version, then structure and sheet. A submission, an approval and a run take the sheet and never
/// ask for the version row; the handlers that lock the version take no sheet - so there is no circle.
/// </para>
/// </remarks>
internal static partial class ApprovedBindingNumbers
{
    /// <summary>Key of the refusal.</summary>
    public const string MessageKey = "err.ECR-CALC-0422.bindingChangesApproved";

    /// <summary>How many months the refusal names.</summary>
    public const int Examples = 3;

    /// <summary>How many submitted sheets are locked by one statement; all of them are locked, portion after portion, in the same order.</summary>
    public const int LockPortion = 500;

    /// <summary>Approved sheets whose numbers the change would alter. Call inside the transaction of the save, before it saves.</summary>
    /// <param name="store">Months of the table.</param>
    /// <param name="gate">Locks of sheets; <c>null</c> - states are read without waiting (tests).</param>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException">A submission or an approval holds a sheet for too long: nothing is saved, try again.</exception>
    public static async Task<IReadOnlyList<SignedSheetMonth>> FindAsync(
        IBindingMonthStore store, ISheetEditGate? gate, BindingNumbersQuestion change, CancellationToken ct)
    {
        var look = await LookAsync(store, gate, change, ct).ConfigureAwait(false);
        if (look.Approved.Count == 0 && look.Refusal is { } busy)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(busy);
        }

        return look.Approved;
    }

    /// <summary>The same question without a refusal: a sheet that could not be locked is named separately from the approved ones.</summary>
    /// <param name="store">Months of the table.</param>
    /// <param name="gate">Locks of sheets; <c>null</c> - states are read without waiting (tests).</param>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SignedSheetLook> LookAsync(
        IBindingMonthStore store, ISheetEditGate? gate, BindingNumbersQuestion change, CancellationToken ct)
    {
        var signed = await store.ListSignedWithNumbersAsync(change, ct).ConfigureAwait(false);
        var approved = signed.Where(s => s.Approved).ToList();
        if (approved.Count > 0 || gate is null)
        {
            return new SignedSheetLook(approved, [], null);
        }

        foreach (var portion in signed.Chunk(LockPortion))
        {
            var entries = await gate
                .EnterEditsAsync(
                    [.. portion.Select(s => new SheetEditTarget(s.DocumentId, s.PeriodKey, s.SheetDefId, s.SheetCopyId, s.TemplateVersionId))],
                    ct)
                .ConfigureAwait(false);
            var inUse = new List<SignedSheetMonth>();
            Exception? refusal = null;
            for (var i = 0; i < portion.Length; i++)
            {
                if ((entries[i].StructureRefusal ?? entries[i].SheetRefusal) is { } busy)
                {
                    inUse.Add(portion[i]);
                    refusal ??= busy;
                }
                else if (entries[i].Status == DocumentStatus.Approved)
                {
                    approved.Add(portion[i] with { Approved = true });
                }
            }

            // The answer is known: the sheets of the next portions are not waited for.
            if (approved.Count > 0 || inUse.Count > 0)
            {
                return new SignedSheetLook(approved, inUse, refusal);
            }
        }

        return new SignedSheetLook([], [], null);
    }

    /// <summary>
    /// The last look, after the commit: a sheet approved while the change was being saved shows another number than the one that was
    /// approved. The change stays; the log names the months. Never throws.
    /// </summary>
    /// <param name="store">Months of the table; <c>null</c> - nothing is done.</param>
    /// <param name="log">Logger; <c>null</c> - nothing is done.</param>
    /// <param name="changes">The changes that were saved.</param>
    public static async Task LogLateApprovalsAsync(
        IBindingMonthStore? store, ILogger? log, IReadOnlyCollection<BindingNumbersQuestion> changes)
    {
        if (store is null || log is null)
        {
            return;
        }

        try
        {
            foreach (var change in changes)
            {
                var approved = (await store.ListSignedWithNumbersAsync(change, CancellationToken.None).ConfigureAwait(false))
                    .Where(s => s.Approved).ToList();
                if (approved.Count > 0)
                {
                    LogApprovedDuringSave(log, change.OutputCode, change.ColumnDefId, MonthsOf(approved), ExamplesOf(approved));
                }
            }
        }
#pragma warning disable CA1031 // The change is saved: a failed look into the approved months must not turn it into an error.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            LogLookFailed(log, ex);
        }
    }

    /// <summary>Approved months: a sheet and its copies in one month of one document count once.</summary>
    /// <param name="approved">Approved sheets.</param>
    public static int MonthsOf(IReadOnlyList<SignedSheetMonth> approved)
        => approved.Select(s => (s.DocumentId, s.PeriodKey)).Distinct().Count();

    /// <summary>The first sheets as "document, month"; "(+)" - a copy of the sheet.</summary>
    /// <param name="approved">Approved sheets.</param>
    public static string ExamplesOf(IReadOnlyList<SignedSheetMonth> approved)
        => string.Join("; ", approved.Take(Examples).Select(s => string.Create(
            CultureInfo.InvariantCulture,
            $"{s.DocumentId}{(s.SheetCopyId is null ? string.Empty : " (+)")}, {s.PeriodKey / 100:0000}-{s.PeriodKey % 100:00}")));

    /// <summary>The refusal: which output and column, how many approved months, the first of them and what to do.</summary>
    /// <param name="approved">Approved sheets, at least one.</param>
    /// <param name="outputCode">Output.</param>
    /// <param name="column">Column: the sentence shows its name, the answer keeps the code too.</param>
    /// <param name="sheetName">Name of the sheet: one table lies on one sheet, the copies share its name.</param>
    public static BusinessRuleException Refusal(
        IReadOnlyList<SignedSheetMonth> approved, string outputCode, BoundColumnRef column, string sheetName)
    {
        var examples = string.Join("; ", approved.Take(Examples).Select(s => string.Create(
            CultureInfo.InvariantCulture,
            $"{sheetName}{(s.SheetCopyId is null ? string.Empty : " (+)")}, {s.DocumentId}, {s.PeriodKey / 100:0000}-{s.PeriodKey % 100:00}")));
        var months = MonthsOf(approved);

        return new BusinessRuleException(
            ErrorCodes.MethodologyInvalid,
            $"The binding of output {outputCode} to column {column.Code} was not saved: it would change numbers in {months} approved months "
            + $"({examples}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["outputCode"] = outputCode,
                ["columnCode"] = column.Code,
                ["columnName"] = column.Header,
                ["count"] = months.ToString(CultureInfo.InvariantCulture),
                ["examples"] = examples,
            });
    }

    [LoggerMessage(EventId = 7349, Level = LogLevel.Warning,
        Message = "The binding of output {Output} to column {ColumnDefId} was saved while sheets were being approved: {Months} approved months may show another number than the approved one. First (document, month): {Examples}.")]
    private static partial void LogApprovedDuringSave(ILogger logger, string output, int columnDefId, int months, string examples);

    [LoggerMessage(EventId = 7350, Level = LogLevel.Error,
        Message = "A change of bindings is saved, but the approved months could not be read again: an approval during the save would not be named.")]
    private static partial void LogLookFailed(ILogger logger, Exception exception);
}

/// <summary>What the look into the signed sheets found.</summary>
/// <param name="Approved">Approved sheets whose numbers the change would alter.</param>
/// <param name="InUse">Submitted sheets that somebody is submitting, approving or saving now: their state is not known.</param>
/// <param name="Refusal">Why the first of them could not be locked.</param>
internal sealed record SignedSheetLook(
    IReadOnlyList<SignedSheetMonth> Approved, IReadOnlyList<SignedSheetMonth> InUse, Exception? Refusal);
