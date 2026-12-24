namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-registry-use-complete: names of the queries that read registry entries or values for a calculation. A new reader needs a name here
/// and a record of its use (<c>cfg.RegistryUse</c>); <c>MethodologyRegistryReadsTests</c> fails for a reader without a name.
/// </summary>
internal static class RegistryReadTags
{
    /// <summary>The snapshot of the registries a run needs.</summary>
    public const string Snapshot = "registry-read: snapshot";

    /// <summary>Entries by code: <c>entry()</c> of a script, defaults of lookup columns.</summary>
    public const string EntryCodes = "registry-read: entry-codes";

    /// <summary>Codes of the substances of a version.</summary>
    public const string SubstanceCodes = "registry-read: substance-codes";

    /// <summary>The entry of the row activity filter.</summary>
    public const string RowFilter = "registry-read: row-filter";
}
