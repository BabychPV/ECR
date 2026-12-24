namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>
/// fx-registry-use-complete: source of a use (<c>cfg.RegistryUse.FormulaCode</c>) that no formula names. The parentheses keep it apart
/// from a formula code: an <c>EcrCode</c> cannot contain them.
/// </summary>
public static class RegistryReadReasons
{
    /// <summary>First symbol of every such source.</summary>
    public const string Mark = "(";

    /// <summary>The entry comes from a lookup column that points to this registry.</summary>
    public const string LookupColumn = "(lookup column)";

    /// <summary>Reached from another registry: a field path, or the owner whose validity decides whether its part is visible.</summary>
    public const string ThroughRegistry = "(through another registry)";

    /// <summary>A formula or function of an imported library.</summary>
    public const string Library = "(library)";

    /// <summary>A lookup column has a default value: an entry code, looked up on each run.</summary>
    public const string ColumnDefault = "(column default)";

    /// <summary>
    /// The source of an entry could not be proven, so every registry the run loads for it is recorded. It may not be read at all.
    /// </summary>
    public const string PossibleLookupColumn = "(possible lookup column)";

    /// <summary>
    /// A formula names the registry, but the version was published before such names were recorded. The start-up completion writes it with a
    /// mark: a named use would change the composition of calculation subjects and queue their months.
    /// </summary>
    public const string NamedEarlier = "(named in a formula)";
}

/// <summary>A lookup column of a table the methodology is bound to.</summary>
/// <param name="Code">Column code.</param>
/// <param name="RegistryCode">Registry it points to.</param>
/// <param name="RegistryDefId">Its id.</param>
/// <param name="HasDefault">The column, or a fixed row of its table, has a default value.</param>
public sealed record LookupColumn(string Code, string RegistryCode, int RegistryDefId, bool HasDefault);

/// <summary>A registry a methodology version can read without naming it in its own text.</summary>
/// <param name="RegistryCode">Registry.</param>
/// <param name="Reason">One of <see cref="RegistryReadReasons"/>.</param>
public sealed record RegistryRead(string RegistryCode, string Reason);
