// src/Ecr.Calculations/FormulaRegistries.cs
using Ecr.Expressions;
using Ecr.Expressions.Evaluation;

namespace Ecr.Calculations;

/// <summary>
/// The registries the formulas of one row rest on: their own reads, those of the formulas they read and those of the category rule. Lives as
/// long as the calculation of the row, and only when its steps are recorded.
/// </summary>
internal sealed class FormulaRegistries
{
    // The constants of every formula after the rule follow its key.
    private readonly StepDependencies _ofRule = new();
    private StepDependencies? _current;

    /// <summary>The snapshot that notes what is read from it.</summary>
    /// <param name="snapshot">Registries of the binding; <c>null</c> - the formulas read none.</param>
    public TrackedRegistries? Track(IRegistrySnapshot? snapshot)
        => snapshot is null ? null : new TrackedRegistries(snapshot, code => _current?.AddRegistry(code));

    /// <summary>A value starts to be worked out.</summary>
    /// <returns>The value it is worked out in the middle of; for <see cref="End"/>.</returns>
    public StepDependencies? Begin()
    {
        var outer = _current;
        _current = new StepDependencies();
        _current.Add(_ofRule);
        return outer;
    }

    /// <summary>The value is worked out.</summary>
    /// <param name="outer">What <see cref="Begin"/> returned.</param>
    /// <returns>What the value rests on; the outer value rests on it too.</returns>
    public StepDependencies End(StepDependencies? outer)
    {
        var own = _current ?? new StepDependencies();
        outer?.Add(own);
        _current = outer;
        return own;
    }

    /// <summary>A value worked out before was read.</summary>
    /// <param name="known">What it rests on.</param>
    public void Add(StepDependencies known) => _current?.Add(known);

    /// <summary>The key of the category is worked out.</summary>
    /// <param name="rule">What it rests on.</param>
    public void FollowRule(StepDependencies rule) => _ofRule.Add(rule);

    /// <summary>For the record of the step that is worked out now.</summary>
    public TraceRegistries ToRecord() => (_current ?? _ofRule).ToRegistryRecord();
}

/// <summary>A snapshot of the registries that says which of them is read.</summary>
/// <param name="inner">The snapshot.</param>
/// <param name="read">Gets the code of the registry; <c>null</c> - it is not known.</param>
internal sealed class TrackedRegistries(IRegistrySnapshot inner, Action<string?> read) : IRegistrySnapshot
{
    /// <inheritdoc />
    public IReadOnlyList<long>? GetEntries(string registryCode)
    {
        read(registryCode);
        return inner.GetEntries(registryCode);
    }

    /// <inheritdoc />
    public IReadOnlyList<long>? FindByPrimaryKey(string registryCode, IReadOnlyList<ExpressionValue> keyParts)
    {
        read(registryCode);
        return inner.FindByPrimaryKey(registryCode, keyParts);
    }

    /// <inheritdoc />
    public IReadOnlyList<long>? FindReferencing(string registryCode, string lookupFieldCode, long targetEntryId)
    {
        read(registryCode);
        return inner.FindReferencing(registryCode, lookupFieldCode, targetEntryId);
    }

    /// <inheritdoc />
    public IReadOnlyList<long>? FindReferencingBoth(
        string registryCode, string firstLookupFieldCode, long firstTarget, string secondLookupFieldCode, long secondTarget)
    {
        read(registryCode);
        return inner.FindReferencingBoth(registryCode, firstLookupFieldCode, firstTarget, secondLookupFieldCode, secondTarget);
    }

    /// <inheritdoc />
    public ExpressionValue GetField(long entryId, string fieldCode)
    {
        read(inner.RegistryOf(entryId));
        return inner.GetField(entryId, fieldCode);
    }

    /// <inheritdoc />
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
}
