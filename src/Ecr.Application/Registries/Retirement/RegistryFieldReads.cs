using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// Whether a recorded use of a registry (<c>cfg.RegistryUse</c>: a registry and a field path) reads one field. A path walks link
/// fields: <c>COMPONENT.MW</c> from registry A reads <c>COMPONENT</c> of A and <c>MW</c> of the registry it points to. Any registry,
/// any depth: the rule comes from the definitions only.
/// </summary>
public static class RegistryFieldReads
{
    /// <summary>Whether the path, started at a registry, reads the field.</summary>
    /// <param name="startRegistryDefId">Registry the path starts at.</param>
    /// <param name="fieldPath">Field codes joined by dots; <c>null</c> - the registry as a whole, which names no field.</param>
    /// <param name="registryDefId">Registry that owns the field.</param>
    /// <param name="fieldCode">Code of the field.</param>
    /// <param name="definitions">Registry definitions with their fields, by id.</param>
    /// <remarks>Codes are compared ignoring the case, as the template dialect does.</remarks>
    public static bool Reads(
        int startRegistryDefId, string? fieldPath, int registryDefId, string fieldCode,
        IReadOnlyDictionary<int, RegistryDef> definitions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldCode);
        ArgumentNullException.ThrowIfNull(definitions);

        if (string.IsNullOrEmpty(fieldPath))
        {
            return false;
        }

        var current = startRegistryDefId;
        foreach (var code in fieldPath.Split('.'))
        {
            if (current == registryDefId && string.Equals(code, fieldCode, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var next = definitions.TryGetValue(current, out var definition)
                ? definition.Fields.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.RefRegistryDefId
                : null;
            if (next is not { } target)
            {
                return false;
            }

            current = target;
        }

        return false;
    }

    /// <summary>
    /// Whether the registry can be reached from another through link fields, itself included: what a computed path started there can
    /// read.
    /// </summary>
    /// <param name="startRegistryDefId">Registry the path starts at.</param>
    /// <param name="registryDefId">Registry that owns the field.</param>
    /// <param name="definitions">Registry definitions with their fields, by id.</param>
    public static bool MayReach(
        int startRegistryDefId, int registryDefId, IReadOnlyDictionary<int, RegistryDef> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        var seen = new HashSet<int>();
        var pending = new Stack<int>([startRegistryDefId]);
        while (pending.TryPop(out var current))
        {
            if (current == registryDefId)
            {
                return true;
            }

            if (seen.Add(current) && definitions.TryGetValue(current, out var definition))
            {
                foreach (var next in definition.Fields.Select(f => f.RefRegistryDefId).OfType<int>())
                {
                    pending.Push(next);
                }
            }
        }

        return false;
    }
}
