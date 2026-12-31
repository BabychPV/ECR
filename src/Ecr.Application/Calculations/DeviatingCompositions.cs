// src/Ecr.Application/Calculations/DeviatingCompositions.cs
using System.Runtime.CompilerServices;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations;

/// <summary>
/// The compositions of one registry snapshot whose components do not add up to 100 % within the allowed deviation. Worked out once per
/// snapshot, so that a calculation can say which of them it really read.
/// </summary>
/// <remarks>
/// A composition is noted when its components are looked up by it, or when a share of one of its rows is read. An empty composition has no
/// rows: a formula that scans the whole registry never meets it, and it is noted only when it is looked up.
/// </remarks>
public sealed class DeviatingCompositions
{
    /// <summary>What was found in a snapshot that is still in memory; it goes with the snapshot.</summary>
    private static readonly ConditionalWeakTable<IRegistrySnapshot, Found> Known = [];

    private readonly string _compositionCode;
    private readonly Dictionary<long, decimal> _sums = [];
    private readonly Dictionary<long, long> _caseOfRow = [];

    private DeviatingCompositions(string compositionCode) => _compositionCode = compositionCode;

    /// <summary>Finds the deviating compositions of a snapshot.</summary>
    /// <param name="snapshot">The registries as the calculation sees them.</param>
    /// <param name="caseCode">Code of the registry of cases, found by its role.</param>
    /// <param name="compositionCode">Code of the registry of components, found by its role.</param>
    /// <param name="tolerance">Allowed deviation, mol %; <c>null</c> - only an empty composition is a finding.</param>
    /// <returns><c>null</c> - all compositions are right or the snapshot does not hold both registries: nothing to watch.</returns>
    public static DeviatingCompositions? Of(
        IRegistrySnapshot snapshot, string caseCode, string compositionCode, decimal? tolerance)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.GetEntries(caseCode) is not { Count: > 0 } cases || snapshot.GetEntries(compositionCode) is null)
        {
            return null;
        }

        var found = new DeviatingCompositions(compositionCode);
        foreach (var caseId in cases)
        {
            if (snapshot.FindReferencing(compositionCode, FlertCompositionSchema.RowCase, caseId) is not { } rows)
            {
                return null;
            }

            var sum = rows.Sum(r => snapshot.GetField(r, FlertCompositionSchema.RowMolPct).AsNumber() ?? 0m);
            if (!GasCompositionRules.Deviates(sum, tolerance))
            {
                continue;
            }

            found._sums[caseId] = sum;
            foreach (var row in rows)
            {
                found._caseOfRow[row] = caseId;
            }
        }

        return found._sums.Count == 0 ? null : found;
    }

    /// <summary>The deviating compositions of a snapshot, worked out once while the snapshot is in memory.</summary>
    /// <param name="snapshot">The registries as the calculation sees them.</param>
    /// <param name="registries">The registries of gas composition and the allowed deviation.</param>
    /// <returns><c>null</c> - nothing to watch.</returns>
    public static DeviatingCompositions? InSnapshot(IRegistrySnapshot snapshot, GasRegistriesWithSumCheck registries)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(registries);

        // Another tolerance or other registries: an answer that was asked for with them. Two threads may work it out twice, to the same result.
        if (Known.TryGetValue(snapshot, out var known) && known.For == registries)
        {
            return known.Compositions;
        }

        var found = Of(snapshot, registries.SumCheck.RegistryCode, registries.CompositionCode, registries.SumCheck.Tolerance);
        Known.AddOrUpdate(snapshot, new Found(registries, found));
        return found;
    }

    /// <summary>The same registries; every read of a deviating composition is told.</summary>
    /// <param name="snapshot">The snapshot these compositions were found in.</param>
    /// <param name="note">Gets the case and the sum of its components; may be called many times for one case and from several threads.</param>
    /// <returns>The watching snapshot.</returns>
    public IRegistrySnapshot Watch(IRegistrySnapshot snapshot, Action<long, decimal> note)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(note);

        return new WatchingSnapshot(snapshot, this, note);
    }

    private sealed record Found(GasRegistriesWithSumCheck For, DeviatingCompositions? Compositions);

    private sealed class WatchingSnapshot(IRegistrySnapshot inner, DeviatingCompositions found, Action<long, decimal> note)
        : IRegistrySnapshot
    {
        public IReadOnlyList<long>? GetEntries(string registryCode) => inner.GetEntries(registryCode);

        public IReadOnlyList<long>? FindByPrimaryKey(string registryCode, IReadOnlyList<ExpressionValue> keyParts)
            => inner.FindByPrimaryKey(registryCode, keyParts);

        public IReadOnlyList<long>? FindReferencing(string registryCode, string lookupFieldCode, long targetEntryId)
        {
            NoteLookup(registryCode, lookupFieldCode, targetEntryId);
            return inner.FindReferencing(registryCode, lookupFieldCode, targetEntryId);
        }

        public IReadOnlyList<long>? FindReferencingBoth(
            string registryCode, string firstLookupFieldCode, long firstTarget, string secondLookupFieldCode, long secondTarget)
        {
            NoteLookup(registryCode, firstLookupFieldCode, firstTarget);
            NoteLookup(registryCode, secondLookupFieldCode, secondTarget);
            return inner.FindReferencingBoth(registryCode, firstLookupFieldCode, firstTarget, secondLookupFieldCode, secondTarget);
        }

        public ExpressionValue GetField(long entryId, string fieldCode)
        {
            if (found._caseOfRow.TryGetValue(entryId, out var caseId)
                && string.Equals(fieldCode, FlertCompositionSchema.RowMolPct, StringComparison.OrdinalIgnoreCase))
            {
                note(caseId, found._sums[caseId]);
            }

            return inner.GetField(entryId, fieldCode);
        }

        public string? RegistryOf(long entryId) => inner.RegistryOf(entryId);

        /// <inheritdoc />
        public RegistryHidden? HiddenAs(long entryId) => inner.HiddenAs(entryId);

        /// <inheritdoc />
        public bool HasHidden(string registryCode) => inner.HasHidden(registryCode);

        /// <inheritdoc />
        public bool IsOwnerField(string registryCode, string fieldCode) => inner.IsOwnerField(registryCode, fieldCode);

        /// <inheritdoc />
        public string? TargetOf(string registryCode, string fieldCode) => inner.TargetOf(registryCode, fieldCode);

        /// <inheritdoc />
        public IReadOnlyList<RegistryHidden> HiddenPartsOf(long ownerId) => inner.HiddenPartsOf(ownerId);

        /// <inheritdoc />
        public IRegistryReasons? Reasons => inner.Reasons;

        private void NoteLookup(string registryCode, string field, long target)
        {
            if (found._sums.TryGetValue(target, out var sum)
                && string.Equals(field, FlertCompositionSchema.RowCase, StringComparison.OrdinalIgnoreCase)
                && string.Equals(registryCode, found._compositionCode, StringComparison.OrdinalIgnoreCase))
            {
                note(target, sum);
            }
        }
    }
}
