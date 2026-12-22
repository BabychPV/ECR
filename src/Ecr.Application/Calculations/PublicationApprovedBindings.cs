using System.Globalization;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: a publication adds bindings, and the grid reads bindings live. A binding that would alter an approved
/// month is therefore added switched off, and the person is told which one, because of which months and how to switch it on. The publication
/// is not refused; switching the binding on later goes through the check of the save.
/// </summary>
internal static partial class PublicationApprovedBindings
{
    /// <summary>Key of the warning: approved months are the reason.</summary>
    public const string ApprovedKey = "publish.warning.bindingAddedOff";

    /// <summary>Key of the warning: a sheet was in use, so it is not known whether it is approved.</summary>
    public const string InUseKey = "publish.warning.bindingAddedOffInUse";

    /// <summary>
    /// How many months the answer lists for one binding; the rest is a number. The answer is stored with the publication and shown in one
    /// dialog: a year of one document, twice, is enough to start with, and a table can have thousands of approved months.
    /// </summary>
    public const int MaxListedMonths = 24;

    private const string ApprovedText =
        "Output {output} is bound to column {table}.{column}, but the binding is switched off: it would change numbers that are already "
        + "approved. Approved months: {count}. For example (document, month): {examples}. To switch it on, return these sheets to work, then "
        + "switch the binding on in the list of bindings. If the methodology has no other binding that is switched on, its next version "
        + "cannot be published until then.";

    private const string InUseText =
        "Output {output} is bound to column {table}.{column}, but the binding is switched off: some sheets are in use right now, so it could "
        + "not be checked whether they are approved. Sheets in use: {count}. For example (document, month): {examples}. Wait a moment, then "
        + "switch the binding on in the list of bindings: the check is repeated there.";

    /// <summary>
    /// Switches off the added bindings that would alter approved numbers. Call inside the transaction of the publication, after the golden set:
    /// the locks of the sheets are then held for a short time.
    /// </summary>
    /// <remarks>
    /// All added bindings are switched off and saved first, and each is asked about as about one to be switched on: two added bindings of one
    /// table would otherwise vouch for each other (the rule of the month columns, <see cref="IBindingMonthStore"/>).
    /// </remarks>
    /// <param name="added">Bindings the publication added.</param>
    /// <param name="months">Months of a table.</param>
    /// <param name="gate">Locks of sheets.</param>
    /// <param name="bindings">Names of columns and tables.</param>
    /// <param name="uow">Saves the switched off state.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bindings that stay switched off.</returns>
    public static async Task<IReadOnlyList<SwitchedOffBinding>> GuardAsync(
        IReadOnlyList<CalculationBinding> added, IBindingMonthStore months, ISheetEditGate? gate, ICalculationBindingStore bindings,
        IUnitOfWork uow, CancellationToken ct)
    {
        foreach (var binding in added)
        {
            binding.Update(binding.MatchJson, isActive: false);
        }

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        var result = new List<SwitchedOffBinding>();
        var tables = await bindings.ListTableNamesAsync([.. added.Select(b => b.TableDefId).Distinct()], ct).ConfigureAwait(false);

        // One question per output of a table: its twelve month columns have the same answer.
        foreach (var same in added.GroupBy(b => (b.TableDefId, b.OutputCode)).OrderBy(g => g.Key.TableDefId))
        {
            var look = await ApprovedBindingNumbers.LookAsync(months, gate, QuestionOf(same.First()), ct).ConfigureAwait(false);
            var harmful = look.Approved.Count + look.InUse.Count > 0;
            foreach (var binding in same.OrderBy(b => b.ColumnDefId))
            {
                if (!harmful)
                {
                    binding.Update(binding.MatchJson, isActive: true);
                    continue;
                }

                var column = await bindings.FindColumnAsync(binding.ColumnDefId, ct).ConfigureAwait(false);
                result.Add(Describe(binding, tables.GetValueOrDefault(binding.TableDefId)?.Code, column?.Code, look));
            }
        }

        return result;
    }

    /// <summary>What a change of an added binding asks: it starts to take part in the calculation.</summary>
    /// <param name="binding">Added binding.</param>
    public static BindingNumbersQuestion QuestionOf(CalculationBinding binding)
        => new(binding.TableDefId, binding.ColumnDefId, binding.MethodologyId, binding.OutputCode, SwitchesOn: true);

    /// <summary>The text for the person, in the language of the interface.</summary>
    /// <param name="strings">Catalogue; <c>null</c> - English.</param>
    /// <param name="binding">Switched off binding.</param>
    public static string Warning(UiStringCatalog? strings, SwitchedOffBinding binding)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["output"] = binding.OutputCode,
            ["table"] = binding.TableCode,
            ["column"] = binding.ColumnCode,
            ["count"] = binding.MonthCount.ToString(CultureInfo.InvariantCulture),
            ["examples"] = binding.Examples,
        };

        return strings is null
            ? UiStringResolver.Format(binding.InUse ? InUseText : ApprovedText, values)
            : UiStringResolver.Format(UiStringResolver.Resolve(strings, binding.InUse ? InUseKey : ApprovedKey), values);
    }

    /// <summary>The same for the operator.</summary>
    /// <param name="log">Logger.</param>
    /// <param name="methodology">Methodology.</param>
    /// <param name="version">Published version.</param>
    /// <param name="binding">Switched off binding.</param>
    public static void Log(ILogger? log, string methodology, string version, SwitchedOffBinding binding)
    {
        if (log is not null)
        {
            LogSwitchedOff(
                log, methodology, version, binding.OutputCode, binding.TableCode, binding.ColumnCode,
                binding.InUse ? "sheets in use" : "approved months", binding.MonthCount, binding.Examples);
        }
    }

    private static SwitchedOffBinding Describe(CalculationBinding binding, string? table, string? column, SignedSheetLook look)
    {
        var inUse = look.Approved.Count == 0;
        var sheets = inUse ? look.InUse : look.Approved;
        return new SwitchedOffBinding(
            binding.OutputCode,
            table ?? string.Create(CultureInfo.InvariantCulture, $"#{binding.TableDefId}"),
            column ?? string.Create(CultureInfo.InvariantCulture, $"#{binding.ColumnDefId}"),
            inUse,
            ApprovedBindingNumbers.MonthsOf(sheets),
            [.. sheets.Select(s => new SwitchedOffBindingMonth(s.DocumentId, s.PeriodKey)).Distinct().Take(MaxListedMonths)],
            ApprovedBindingNumbers.ExamplesOf(sheets));
    }

    [LoggerMessage(EventId = 7346, Level = LogLevel.Warning,
        Message = "Publication of methodology {Methodology} version {Version} added the binding of output {Output} to column {Table}.{Column} switched off because of {Reason}: {Months}. First (document, month): {Examples}.")]
    private static partial void LogSwitchedOff(
        ILogger logger, string methodology, string version, string output, string table, string column, string reason, int months,
        string examples);
}

/// <summary>A binding that a publication added switched off.</summary>
/// <param name="OutputCode">Output.</param>
/// <param name="TableCode">Table.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="InUse"><c>true</c> - the sheets are in use now and it is not known whether they are approved; <c>false</c> - approved.</param>
/// <param name="MonthCount">How many months of documents are the reason.</param>
/// <param name="Months">The first of them.</param>
/// <param name="Examples">The first three as text; "(+)" marks a copy of a sheet.</param>
public sealed record SwitchedOffBinding(
    string OutputCode, string TableCode, string ColumnCode, bool InUse, int MonthCount, IReadOnlyList<SwitchedOffBindingMonth> Months,
    string Examples);

/// <summary>A month of a document.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
public sealed record SwitchedOffBindingMonth(long DocumentId, int PeriodKey);
