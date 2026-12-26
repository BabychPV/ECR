using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// The other side of a retirement: what is published now must not read a retired field. Call inside the transaction of the
/// publication: early without the lock (a quick refusal), and with it right before the version is published, so that nobody
/// waits for the rows through the checks. With the lock, the rows of the registries it reads are locked in the order of their ids, the lock a retirement takes, so a
/// retirement and a publication take turns: whichever comes second sees the other and is refused.
/// </summary>
public static class RetiredFieldGuard
{
    /// <summary>Refuses a publication whose text reads a retired field, or may read one.</summary>
    /// <param name="registries">Registry definitions and their row lock.</param>
    /// <param name="readers">What each text reads, by the name a person knows it by.</param>
    /// <param name="access">Rights of the publisher, read only for a refusal; <c>null</c> - no registry is named.</param>
    /// <param name="userId">The publisher; <c>null</c> - no registry is named.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="saved">A definition that this transaction has already locked and changed (a save of its rules).</param>
    /// <param name="hold">Take the lock of the registry rows until the end of the transaction.</param>
    /// <exception cref="BusinessRuleException">A retired field is read, or the name of the field is computed.</exception>
    public static async Task RefuseAsync(
        IRegistryStore registries,
        Func<RegistryShapeCatalog, IReadOnlyList<(string Reader, IReadOnlyList<RegistryFieldRead> Reads)>> readers,
        IAccessDecisionService? access,
        int? userId,
        CancellationToken ct,
        RegistryDef? saved = null,
        bool hold = true)
    {
        ArgumentNullException.ThrowIfNull(registries);
        ArgumentNullException.ThrowIfNull(readers);

        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false) ?? []).ToDictionary(d => d.Id);
        if (saved is not null)
        {
            definitions[saved.Id] = saved;
        }

        var shapes = RegistryShapeCatalog.From([.. definitions.Values], new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
        var found = readers(shapes);

        foreach (var id in found.SelectMany(r => r.Reads).SelectMany(r => Walk(r, shapes, definitions)).Select(s => s.Registry.Id)
                     .Distinct().Order().ToList())
        {
            if (hold && id != saved?.Id
                && await registries.LockDefinitionIsStaleAsync(id, definitions[id].DefinitionVersion, ct).ConfigureAwait(false))
            {
                throw await SeesAsync(id).ConfigureAwait(false)
                    ? SaveRegistryDefinitionHandler.DefinitionChanged(definitions[id])
                    : new ConcurrencyConflictException(
                        "ECR-REG-0409",
                        "The definition of the registry behind the reference was changed after it was read.",
                        new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0409.definitionChangedHidden" });
            }
        }

        foreach (var (reader, reads) in found)
        {
            foreach (var read in reads)
            {
                if (Walk(read, shapes, definitions).FirstOrDefault(s => s.Field is { IsRetired: true }) is { Field: { } field } step)
                {
                    if (!await SeesAsync(step.Registry.Id).ConfigureAwait(false))
                    {
                        throw Unnamed(reader, read.Path is null ? null : field.Code);
                    }

                    var key = read.Path is null
                        ? "err.ECR-REG-0422.publishMayReadRetired"
                        : "err.ECR-REG-0422.publishReadsRetired";
                    throw new BusinessRuleException(
                        "ECR-REG-0422",
                        $"{reader} reads the retired field {field.Code} of registry {step.Registry.Code}.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = key,
                            ["reader"] = reader,
                            ["fieldCode"] = field.Code,
                            ["registryCode"] = step.Registry.Code,
                        });
                }
            }
        }

        // The registry whose own rules are being saved is known to the person who saves them.
        async Task<bool> SeesAsync(int registryDefId)
            => registryDefId == saved?.Id
               || (access is not null && userId is { } id
                   && RegistryAccess.CanAccess(
                       await access.BuildProfileAsync(id, ct).ConfigureAwait(false), "Registry.View", GrantLevel.Read, registryDefId));
    }

    /// <summary>The refusal for who may not see the registry; a field the text doesn't name (a computed name) isn't named either.</summary>
    private static BusinessRuleException Unnamed(string reader, string? fieldCode)
        => fieldCode is null
            ? new BusinessRuleException(
                "ECR-REG-0422",
                $"{reader} may read a retired field of the registry behind the reference.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.publishMayReadRetiredHidden",
                    ["reader"] = reader,
                })
            : new BusinessRuleException(
                "ECR-REG-0422",
                $"{reader} reads the retired field {fieldCode} of the registry behind the reference.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.publishReadsRetiredHidden",
                    ["reader"] = reader,
                    ["fieldCode"] = fieldCode,
                });

    /// <summary>
    /// The registries and fields a read can touch: along a literal path; for a computed one (<c>Path</c> = <c>null</c>) every field
    /// of every registry reachable from its start.
    /// </summary>
    internal static IEnumerable<(RegistryDef Registry, RegistryFieldDef? Field)> Walk(
        RegistryFieldRead read, RegistryShapeCatalog shapes, Dictionary<int, RegistryDef> definitions)
    {
        if (shapes.IdOf(read.RegistryCode) is not { } start || !definitions.TryGetValue(start, out var current))
        {
            yield break;
        }

        if (read.Path is null)
        {
            foreach (var id in definitions.Keys.Where(k => RegistryFieldReads.MayReach(start, k, definitions)).ToList())
            {
                yield return (definitions[id], null);
                foreach (var field in definitions[id].Fields)
                {
                    yield return (definitions[id], field);
                }
            }

            yield break;
        }

        foreach (var code in read.Path)
        {
            var field = current.Fields.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase));
            yield return (current, field);
            if (field?.RefRegistryDefId is not { } next || !definitions.TryGetValue(next, out var target))
            {
                yield break;
            }

            current = target;
        }
    }
}
