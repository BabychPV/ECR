// src/Ecr.Domain/Entities/GasComposition/GasCompositionValue.cs
namespace Ecr.Domain.Entities.GasComposition;

/// <summary>Share of a component in a version of a composition (<c>gas.CompositionValue</c>).</summary>
public sealed class GasCompositionValue
{
    private GasCompositionValue() { }

    /// <summary>Creates a value.</summary>
    /// <param name="versionId">Version.</param>
    /// <param name="componentEntryId">Component: an entry of the registry of components.</param>
    /// <param name="molPct">Mol %; <c>null</c> - named, but the number isn't known.</param>
    public GasCompositionValue(long versionId, long componentEntryId, decimal? molPct)
    {
        VersionId = versionId;
        ComponentEntryId = componentEntryId;
        MolPct = molPct;
    }

    /// <summary>Version.</summary>
    public long VersionId { get; private set; }

    /// <summary>Component: an entry of the registry of components.</summary>
    public long ComponentEntryId { get; private set; }

    /// <summary>Mol %; <c>null</c> - named, but the number isn't known.</summary>
    public decimal? MolPct { get; set; }
}
