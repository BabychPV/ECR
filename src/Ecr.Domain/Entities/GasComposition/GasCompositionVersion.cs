// src/Ecr.Domain/Entities/GasComposition/GasCompositionVersion.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.GasComposition;

/// <summary>A version of a composition (<c>gas.CompositionVersion</c>): what the case is made of from a day until another day.</summary>
/// <remarks>Its id: see <see cref="GasStream"/>.</remarks>
public sealed class GasCompositionVersion : Entity<long>
{
    private GasCompositionVersion() { }

    /// <summary>Creates a version.</summary>
    /// <param name="id">Its registry entry.</param>
    /// <param name="caseId">Case.</param>
    /// <param name="code">Code by which a calculation script names the version.</param>
    /// <param name="validFrom">First day.</param>
    /// <param name="validTo">Day it stops being in force (not included); <c>null</c> - open.</param>
    public GasCompositionVersion(long id, int caseId, string code, DateOnly? validFrom, DateOnly? validTo)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(caseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Id = id;
        CaseId = caseId;
        Code = code;
        ValidFrom = validFrom;
        ValidTo = validTo;
    }

    /// <summary>Case.</summary>
    public int CaseId { get; private set; }

    /// <summary>Code by which a calculation script names the version; never changes.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>First day; <c>null</c> - since ever.</summary>
    public DateOnly? ValidFrom { get; set; }

    /// <summary>Day it stops being in force (not included); <c>null</c> - open.</summary>
    public DateOnly? ValidTo { get; set; }

    /// <summary>Temperature, °C.</summary>
    public decimal? TemperatureC { get; set; }

    /// <summary>Operating density.</summary>
    public decimal? DensityOp { get; set; }

    /// <summary>Molar mass given by the simulation.</summary>
    public decimal? MwHysys { get; set; }

    /// <summary>Compressibility factor.</summary>
    public decimal? Z { get; set; }

    /// <summary>Parsing rule of the source system, for reference.</summary>
    public string? RuleParse { get; set; }

    /// <summary>The source has no composition for this case: a calculation must report it, not count zeroes.</summary>
    public bool NoComposition { get; set; }

    /// <summary>Values of doubled columns of the source that differ from the one in use, as text.</summary>
    public string? SourceAliases { get; set; }

    /// <summary>Number of the case in the source system.</summary>
    public long? LegacyTypeId { get; set; }

    /// <summary>Number of the version in the source system.</summary>
    public long? LegacyCompositionId { get; set; }

    /// <summary>Goes up with every change of the version or of its values: together with the id it names one unchanging content.</summary>
    public int Revision { get; private set; } = 1;

    /// <summary>Deleted; the record stays for its history.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Who changed the record last; <c>null</c> - a move of data.</summary>
    public int? ChangedByUserId { get; private set; }

    /// <summary>Marks a change of the version or of its values.</summary>
    /// <param name="userId">Who; <c>null</c> - the system.</param>
    public void Touch(int? userId)
    {
        Revision++;
        ChangedByUserId = userId;
    }
}
