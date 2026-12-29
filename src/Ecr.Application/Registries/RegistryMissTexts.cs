// src/Ecr.Application/Registries/RegistryMissTexts.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries;

/// <summary>
/// Says for a person which registry a formula searched and for what - only if this person may read that registry. Lives as long as one answer:
/// every registry is read once, all of them in one command.
/// </summary>
/// <param name="registries">Registries; <c>null</c> - factories of tests: nothing is said.</param>
internal sealed class RegistryMissTexts(IRegistryStore? registries)
{
    private readonly Dictionary<string, RegistryDef?> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the registries of these codes that are not read yet; no code - no command.</summary>
    /// <param name="codes">Codes as the formulas name them.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task LoadAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        List<string> wanted = [.. codes.Where(c => !_known.ContainsKey(c)).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (registries is null || wanted.Count == 0)
        {
            return;
        }

        foreach (var code in wanted)
        {
            _known[code] = null;
        }

        foreach (var definition in await registries.FindDefinitionsAsync(wanted, ct).ConfigureAwait(false))
        {
            _known[definition.Code] = definition;
        }
    }

    /// <summary>What to show; <c>null</c> - nothing recorded, the registry is gone or this person may not read it.</summary>
    /// <param name="search">Recorded search.</param>
    /// <param name="profile">Profile of the reader.</param>
    /// <param name="projectId">Project of the document: a role limited to it may be denied the registry there; <c>null</c> - not known, nothing is said.</param>
    /// <param name="language">Language of the reader.</param>
    public RegistryMissDto? Of((string Registry, string Value)? search, AccessProfile profile, int? projectId, string language)
        => search is { } miss && projectId is { } project
           && Readable(miss.Registry, profile, project) is { } definition
            ? new RegistryMissDto(definition.NameL10n.Get(language) ?? definition.Code, miss.Value)
            : null;

    /// <summary>
    /// Whether numbers that rest on the registry are shown: only a denial hides them, as on the page of the document. A registry that is gone or
    /// was not loaded counts as denied for who is denied one.
    /// </summary>
    /// <param name="code">Code of the registry.</param>
    /// <param name="profile">Profile of the reader.</param>
    /// <param name="projectId">Project of the document.</param>
    public bool ShowsNumbersOf(string code, AccessProfile profile, int projectId)
        => _known.GetValueOrDefault(code) is { } definition
            ? !RegistryAccess.IsDeniedIn(profile, definition.Id, projectId)
            : !RegistryAccess.IsDeniedAny(profile, projectId);

    private RegistryDef? Readable(string code, AccessProfile profile, int projectId)
        => _known.GetValueOrDefault(code) is { } definition
           && RegistryAccess.CanAccess(profile, "Registry.View", GrantLevel.Read, definition.Id)
           && !RegistryAccess.IsDeniedIn(profile, definition.Id, projectId)
            ? definition
            : null;
}
