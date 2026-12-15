// src/Ecr.Application/Permits/AirLimits/AirLimitsSchemaDto.cs
namespace Ecr.Application.Permits.AirLimits;

/// <summary>
/// ✎ no-hardcode-templates PR9c: codes of the AIR permit type and of its two import tables — the client keeps none of them
/// («Add as new column», labels of added fields, the permit page hiding the tables «Sources &amp; parameters» shows).
/// </summary>
/// <param name="TypeCode">Permit type code.</param>
/// <param name="SourcesTable">Table of sources (one row per NAE in the permit).</param>
/// <param name="SubstancesTable">Table of substances (one row per NAE and substance).</param>
public sealed record AirLimitsSchemaDto(string TypeCode, string SourcesTable, string SubstancesTable)
{
    /// <summary>The schema the provisioning creates (<see cref="AirLimitsSchema"/>).</summary>
    public static AirLimitsSchemaDto Current { get; } =
        new(AirLimitsSchema.TypeCode, AirLimitsSchema.SourcesTable, AirLimitsSchema.SubstancesTable);
}
