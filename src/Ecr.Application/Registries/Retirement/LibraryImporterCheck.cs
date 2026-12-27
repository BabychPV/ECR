using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// What a new edition of a library does to its importers (F53, F95a, F95b), by comparing them before and after it is saved as published.
/// The edition is refused only when with it an importer would read a retired field, that is, would take an empty value without an error.
/// What was so before, and an importer that stops with an error from now on, does not stop the publication: it is said in the answer.
/// Names follow the reader's rights.
/// </summary>
/// <remarks>Both parts run in the transaction of the publication, after the lock of retirements is taken.</remarks>
internal sealed class LibraryImporterCheck
{
    /// <summary>Key of the refusal.</summary>
    public const string ReadsRetiredKey = "err.ECR-REG-0422.libraryReadsRetired";

    /// <summary>Key of the refusal without names, for who may not open the importer or the registry.</summary>
    public const string ReadsRetiredHiddenKey = "err.ECR-REG-0422.libraryReadsRetiredHidden";

    /// <summary>Key of the remark: the importer read the retired field before, too.</summary>
    public const string ReadRetiredBeforeKey = "publish.warning.importerReadsRetired";

    /// <summary>Key of the remark: the importer cannot be calculated.</summary>
    public const string StoppedKey = "publish.warning.importerStopped";

    /// <summary>Key of the remark: the importer cannot be calculated because of a library that it reaches.</summary>
    public const string StoppedByLibraryKey = "publish.warning.importerStoppedByLibrary";

    /// <summary>Key of the remark: how many remarks are not listed.</summary>
    public const string MoreKey = "publish.warning.importersMore";

    /// <summary>How many remarks are listed; the rest is a number: the answer is one dialog and is stored with the publication.</summary>
    public const int MaxListed = 10;

    private const string ReadRetiredBeforeText =
        "{reader} can read the retired field {fieldCode} of registry {registryCode}, as before this publication, and then gets an empty value. "
        + "Bring the field back or publish a version of {reader} without it.";

    private const string StoppedText =
        "{reader} cannot be calculated: {reason}. Its months stay out of date. Publish a version of {reader} that fits the libraries it "
        + "imports, or a version of the library with what is missing.";

    private const string StoppedByLibraryText =
        "{reader} cannot be calculated because of library {faulted}, which it uses: {reason}. Its months stay out of date. Publish a version "
        + "of {faulted} without this error.";

    private const string MoreText =
        "Remarks about methodologies that import {library} and are not listed here: {count}. Open these methodologies and check them. If you "
        + "cannot open them or a registry that they read, ask an administrator.";

    private readonly RegistryFieldReaders _readers;
    private readonly string _library;
    private readonly LibraryImporters _importers;
    private readonly Dictionary<int, RegistryDef> _definitions;
    private readonly RegistryShapeCatalog _shapes;
    private readonly ScriptReadSet _known = new();
    private HashSet<(int Version, DateOnly Day, int Registry, int Field)> _before = [];

    private LibraryImporterCheck(
        RegistryFieldReaders readers, string library, LibraryImporters importers, Dictionary<int, RegistryDef> definitions)
    {
        _readers = readers;
        _library = library;
        _importers = importers;
        _definitions = definitions;
        _shapes = RegistryShapeCatalog.From([.. definitions.Values], new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
    }

    /// <summary>The state before the publication. One command while nothing imports the library.</summary>
    /// <param name="readers">Reads the scripts of the importers.</param>
    /// <param name="registries">Registry definitions.</param>
    /// <param name="libraryId">Library.</param>
    /// <param name="library">Its code.</param>
    /// <param name="from">First day of the edition.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - nothing that counts now imports the library.</returns>
    public static async Task<LibraryImporterCheck?> BeginAsync(
        RegistryFieldReaders readers, IRegistryStore registries, int libraryId, string library, DateOnly from, CancellationToken ct)
    {
        var importers = await readers.ListImportersAsync(libraryId, from, ct).ConfigureAwait(false);
        if (importers.Versions.Count == 0 && importers.Formulas.Count == 0)
        {
            return null;
        }

        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
        var check = new LibraryImporterCheck(readers, library, importers, definitions);

        // Without a retired field there is nothing to compare: what cannot be calculated is asked after the publication only.
        if (definitions.Values.Any(d => d.Fields.Any(f => f.IsRetired)))
        {
            check._before = (await readers.ImporterDaysAsync(importers, check._shapes, check._known, ct).ConfigureAwait(false))
                .SelectMany(day => check.RetiredOf(day).Select(f => (day.Version.Id, day.Day, f.Registry.Id, f.Field.Id)))
                .ToHashSet();
        }

        return check;
    }

    /// <summary>The state after the edition is saved as published.</summary>
    /// <param name="profile">Who publishes: an importer needs the right to see methodologies, a registry must not be denied.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What does not stop the publication.</returns>
    /// <exception cref="BusinessRuleException">With this edition an importer would read a retired field that it did not read before.</exception>
    public async Task<IReadOnlyList<ImporterRemark>> EndAsync(AccessProfile profile, CancellationToken ct)
    {
        var mayOpen = PermissionCheck.IsGranted(profile, "Calculation.View");
        var remarks = new List<ImporterRemark>();
        var spoilt = new List<ImporterRemark>();
        var days = await _readers.ImporterDaysAsync(_importers, _shapes, _known, ct).ConfigureAwait(false);
        var formulas = await _readers.FormulaFaultsAsync(_importers, ct).ConfigureAwait(false);
        foreach (var importer in days.Concat(formulas).GroupBy(d => d.Version.Id).OrderBy(g => g.First().Reader, StringComparer.Ordinal))
        {
            var reader = importer.First().Reader;
            foreach (var found in importer
                         .SelectMany(day => RetiredOf(day).Select(f => (
                             f.Registry, f.Field, New: !_before.Contains((day.Version.Id, day.Day, f.Registry.Id, f.Field.Id)))))
                         .GroupBy(f => (Registry: f.Registry.Id, Field: f.Field.Id)))
            {
                var (registry, field, _) = found.First();
                (found.Any(f => f.New) ? spoilt : remarks).Add(new ImporterRemark(
                    reader, field.Code, registry.Code, Fault: null, Hidden: !mayOpen || RegistryAccess.IsDenied(profile, registry.Id)));
            }

            // A library has no months: the methodologies that use it are stopped too and name it.
            if (importer.FirstOrDefault(d => d is { Fault: not null, IsLibrary: false }) is { Fault: { } fault })
            {
                remarks.Add(new ImporterRemark(reader, FieldCode: null, RegistryCode: null, fault, Hidden: !mayOpen));
            }
        }

        return spoilt.Count == 0 ? remarks : throw Refusal(spoilt.Find(r => !r.Hidden));
    }

    /// <summary>The remarks for the person, in the language of the interface.</summary>
    /// <param name="strings">Catalogue; <c>null</c> - English.</param>
    /// <param name="library">Code of the library.</param>
    /// <param name="remarks">Remarks; a hidden one is only counted.</param>
    public static List<string> Texts(UiStringCatalog? strings, string library, IReadOnlyList<ImporterRemark> remarks)
    {
        var listed = remarks.Where(r => !r.Hidden).Take(MaxListed).Select(r => Text(strings, r)).ToList();
        if (remarks.Count > listed.Count)
        {
            listed.Add(Text(strings, MoreKey, MoreText, new(StringComparer.Ordinal)
            {
                ["library"] = library,
                ["count"] = (remarks.Count - listed.Count).ToString(CultureInfo.InvariantCulture),
            }));
        }

        return listed;
    }

    private static string Text(UiStringCatalog? strings, ImporterRemark remark)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["reader"] = remark.Reader };
        if (remark.Fault is not { } fault)
        {
            values["fieldCode"] = remark.FieldCode!;
            values["registryCode"] = remark.RegistryCode!;
            return Text(strings, ReadRetiredBeforeKey, ReadRetiredBeforeText, values);
        }

        values["reason"] = Reason(strings, fault).TrimEnd('.');
        if (fault.Library is not { } faulted)
        {
            return Text(strings, StoppedKey, StoppedText, values);
        }

        values["faulted"] = faulted;
        return Text(strings, StoppedByLibraryKey, StoppedByLibraryText, values);
    }

    private static string Reason(UiStringCatalog? strings, ImporterFault fault)
        => strings is not null && strings.Strings.ContainsKey(fault.MessageKey)
            ? UiStringResolver.Format(UiStringResolver.Resolve(strings, fault.MessageKey), fault.Params)
            : fault.Message;

    private static string Text(UiStringCatalog? strings, string key, string english, Dictionary<string, string> values)
        => UiStringResolver.Format(strings is null ? english : UiStringResolver.Resolve(strings, key), values);

    /// <summary>The refusal.</summary>
    /// <param name="named">What the person may see of it; <c>null</c> - nothing.</param>
    private BusinessRuleException Refusal(ImporterRemark? named)
        => named is null
            ? new BusinessRuleException(
                "ECR-REG-0422",
                $"With this edition of {_library} an importer would read a retired field.",
                new Dictionary<string, object?> { ["messageKey"] = ReadsRetiredHiddenKey, ["library"] = _library })
            : new BusinessRuleException(
                "ECR-REG-0422",
                $"With this edition of {_library}, {named.Reader} would read the retired field {named.FieldCode} of registry {named.RegistryCode}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ReadsRetiredKey,
                    ["library"] = _library,
                    ["reader"] = named.Reader,
                    ["fieldCode"] = named.FieldCode,
                    ["registryCode"] = named.RegistryCode,
                });

    /// <summary>The retired fields that the importer reads, or may read when it computes the name of the field.</summary>
    private IEnumerable<(RegistryDef Registry, RegistryFieldDef Field)> RetiredOf(ImporterDay day)
        => day.Reads
            .SelectMany(read => RetiredFieldGuard.Walk(read, _shapes, _definitions))
            .Where(step => step.Field is { IsRetired: true })
            .Select(step => (step.Registry, step.Field!));
}

/// <summary>Something about an importer.</summary>
/// <param name="Reader">Code and number of the importer.</param>
/// <param name="FieldCode">The retired field it reads; <c>null</c> - the remark is the fault.</param>
/// <param name="RegistryCode">Registry of the field.</param>
/// <param name="Fault">Why it cannot be calculated; <c>null</c> - the remark is the field.</param>
/// <param name="Hidden">The person may not open the importer or the registry: it is counted, not named.</param>
internal sealed record ImporterRemark(string Reader, string? FieldCode, string? RegistryCode, ImporterFault? Fault, bool Hidden = false);
