using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Scripting;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// What a new edition of a library does to its importers (F53, F95a, F95b), by comparing them before and after it is saved as published.
/// The edition is refused only when with it an importer would read a retired field, that is, would take an empty value without an error.
/// What was so before, and an importer that stops with an error from now on, does not stop the publication: it is said in the answer.
/// </summary>
/// <remarks>Both parts run in the transaction of the publication, after the lock of retirements is taken.</remarks>
internal sealed class LibraryImporterCheck
{
    /// <summary>Key of the refusal.</summary>
    public const string ReadsRetiredKey = "err.ECR-REG-0422.libraryReadsRetired";

    /// <summary>Key of the remark: the importer read the retired field before, too.</summary>
    public const string ReadRetiredBeforeKey = "publish.warning.importerReadsRetired";

    /// <summary>Key of the remark: the importer cannot be calculated.</summary>
    public const string StoppedKey = "publish.warning.importerStopped";

    /// <summary>Key of the remark: how many remarks are not listed.</summary>
    public const string MoreKey = "publish.warning.importersMore";

    /// <summary>How many remarks are listed; the rest is a number: the answer is one dialog and is stored with the publication.</summary>
    public const int MaxListed = 10;

    private const string ReadRetiredBeforeText =
        "{reader} can read the retired field {fieldCode} of registry {registryCode}, as before this publication, and then gets an empty value. "
        + "Bring the field back or publish a version of {reader} without it.";

    private const string StoppedText =
        "{reader} cannot be calculated with this version of {library}: {reason}. Its months stay out of date. Publish a version of {reader} "
        + "that fits, or a version of {library} with what is missing.";

    private const string MoreText =
        "Importers of {library} have {count} more remarks that are not listed here. Correct those that are listed, or open the methodologies "
        + "that import {library}, and check them.";

    private readonly RegistryFieldReaders _readers;
    private readonly string _library;
    private readonly LibraryImporters _importers;
    private readonly Dictionary<int, RegistryDef> _definitions;
    private readonly RegistryShapeCatalog _shapes;
    private readonly ScriptReadSet _known = new();
    private Dictionary<int, HashSet<(int Registry, int Field)>> _before = [];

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
        if (importers.Versions.Count == 0)
        {
            return null;
        }

        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
        var check = new LibraryImporterCheck(readers, library, importers, definitions);

        // Without a retired field there is nothing to compare: what cannot be calculated is asked after the publication only.
        if (definitions.Values.Any(d => d.Fields.Any(f => f.IsRetired)))
        {
            check._before = (await readers.ImporterStatesAsync(importers, check._shapes, check._known, ct).ConfigureAwait(false))
                .ToDictionary(s => s.VersionId, s => check.RetiredOf(s).ToHashSet());
        }

        return check;
    }

    /// <summary>The state after the edition is saved as published.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What does not stop the publication.</returns>
    /// <exception cref="BusinessRuleException">With this edition an importer would read a retired field that it did not read before.</exception>
    public async Task<IReadOnlyList<ImporterRemark>> EndAsync(CancellationToken ct)
    {
        var remarks = new List<ImporterRemark>();
        var states = await _readers.ImporterStatesAsync(_importers, _shapes, _known, ct).ConfigureAwait(false);
        foreach (var state in states.OrderBy(s => s.Reader, StringComparer.Ordinal))
        {
            var before = _before.GetValueOrDefault(state.VersionId) ?? [];
            foreach (var found in RetiredOf(state).Distinct())
            {
                var registry = _definitions[found.Registry];
                var field = registry.Fields.First(f => f.Id == found.Field);
                if (!before.Contains(found))
                {
                    throw new BusinessRuleException(
                        "ECR-REG-0422",
                        $"With this edition of {_library}, {state.Reader} would read the retired field {field.Code} of registry {registry.Code}.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = ReadsRetiredKey,
                            ["library"] = _library,
                            ["reader"] = state.Reader,
                            ["fieldCode"] = field.Code,
                            ["registryCode"] = registry.Code,
                        });
                }

                remarks.Add(new ImporterRemark(state.Reader, field.Code, registry.Code, Fault: null));
            }

            if (state.Fault is { } fault)
            {
                remarks.Add(new ImporterRemark(state.Reader, FieldCode: null, RegistryCode: null, fault));
            }
        }

        return remarks;
    }

    /// <summary>The remarks for the person, in the language of the interface.</summary>
    /// <param name="strings">Catalogue; <c>null</c> - English.</param>
    /// <param name="library">Code of the library.</param>
    /// <param name="remarks">Remarks.</param>
    /// <param name="mayOpen">The person may open methodologies; otherwise the importers are counted, not named.</param>
    public static List<string> Texts(
        UiStringCatalog? strings, string library, IReadOnlyList<ImporterRemark> remarks, bool mayOpen)
    {
        var listed = remarks.Take(mayOpen ? MaxListed : 0).Select(r => r.Fault is { } fault
            ? Text(strings, StoppedKey, StoppedText, new(StringComparer.Ordinal)
            {
                ["reader"] = r.Reader,
                ["library"] = library,
                ["reason"] = Reason(strings, fault).TrimEnd('.'),
            })
            : Text(strings, ReadRetiredBeforeKey, ReadRetiredBeforeText, new(StringComparer.Ordinal)
            {
                ["reader"] = r.Reader,
                ["fieldCode"] = r.FieldCode!,
                ["registryCode"] = r.RegistryCode!,
            })).ToList();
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

    private static string Reason(UiStringCatalog? strings, ScriptDiagnostic fault)
        => strings is not null && strings.Strings.ContainsKey(fault.MessageKey)
            ? UiStringResolver.Format(UiStringResolver.Resolve(strings, fault.MessageKey), fault.Params)
            : fault.Message;

    private static string Text(UiStringCatalog? strings, string key, string english, Dictionary<string, string> values)
        => UiStringResolver.Format(strings is null ? english : UiStringResolver.Resolve(strings, key), values);

    /// <summary>The retired fields that the importer reads, or may read when it computes the name of the field.</summary>
    private IEnumerable<(int Registry, int Field)> RetiredOf(ImporterState state)
        => state.Reads
            .SelectMany(read => RetiredFieldGuard.Walk(read, _shapes, _definitions))
            .Where(step => step.Field is { IsRetired: true })
            .Select(step => (step.Registry.Id, step.Field!.Id));
}

/// <summary>Something about an importer that does not stop the publication of the library.</summary>
/// <param name="Reader">Code and number of the importer.</param>
/// <param name="FieldCode">The retired field it reads; <c>null</c> - the remark is the fault.</param>
/// <param name="RegistryCode">Registry of the field.</param>
/// <param name="Fault">Why it cannot be calculated; <c>null</c> - the remark is the field.</param>
internal sealed record ImporterRemark(string Reader, string? FieldCode, string? RegistryCode, ScriptDiagnostic? Fault);
