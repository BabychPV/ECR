using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Services;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Unit conversion at the integration boundary.
/// </summary>
/// <remarks>
/// PI AF attributes have their own UOM, and this is **the most frequent source of silent
/// discrepancies in numbers**. That is why the mapping stores <c>SourceUnitId</c> and
/// <c>TargetUnitId</c> explicitly, and an unexpected unit change in the source **stops
/// the collection** rather than converting "as it seems" (FR-16.9).
/// </remarks>
public sealed class SourceUnitConverter(UnitConverter converter, IUnitCatalog catalog)
{
    /// <summary>The source unit is not the one declared in the mapping.</summary>
    public const string UnitChangedCode = "ECR-INT-0422";

    /// <summary>Reference snapshot; read once per run.</summary>
    private UnitCatalogSnapshot? units;

    /// <summary>Unit reference for this run.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Read as a snapshot, once. There are thousands of points in a batch, and a query per
    /// unit would turn the collection into thousands of database calls —
    /// slow just enough that people would stop running the collection.
    /// </remarks>
    public async Task<UnitCatalogSnapshot> UnitsAsync(CancellationToken ct)
        => units ??= await catalog.GetAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Checks that the source returns the unit declared in the mapping.
    /// </summary>
    /// <param name="declaredSourceUnitId">Unit from the mapping; <c>null</c> — not declared.</param>
    /// <param name="actualSourceUnitCode">Unit actually returned by the source.</param>
    /// <param name="catalogSnapshot">Reference snapshot.</param>
    /// <param name="sourcePath">Attribute — so that the message shows which one exactly.</param>
    /// <exception cref="BusinessRuleException">
    /// The actual unit does not match the declared one — <c>ECR-INT-0422</c>.
    /// </exception>
    /// <remarks>
    /// ⛔ This is a **collection stop**, not a warning. A silent conversion "as it
    /// seems" is worse than a stop here: it yields plausible numbers, and the error
    /// in them is found a month later at reconciliation — when the report is already submitted.
    /// </remarks>
    public static void EnsureDeclaredUnit(
        int? declaredSourceUnitId,
        string? actualSourceUnitCode,
        UnitCatalogSnapshot catalogSnapshot,
        string sourcePath)
    {
        if (IsDeclaredUnit(declaredSourceUnitId, actualSourceUnitCode, catalogSnapshot)
            || declaredSourceUnitId is not { } declared)
        {
            return;
        }

        throw new BusinessRuleException(
            UnitChangedCode,
            $"Атрибут «{sourcePath}» повертає одиницю «{actualSourceUnitCode}», "
            + $"а в мапінгу оголошено одиницю {declared}. Збір зупинено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0422.sourceUnitMismatch",
                ["sourcePath"] = sourcePath,
                ["declaredUnitId"] = declared.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["declaredUnitCode"] = catalogSnapshot.Units.Values.FirstOrDefault(u => u.Id == declared)?.Code,
                ["actualUnitCode"] = actualSourceUnitCode,
            });
    }

    /// <summary>Whether the actual unit matches the declared one (without throwing).</summary>
    /// <param name="declaredSourceUnitId">Unit from the mapping; <c>null</c> — not declared.</param>
    /// <param name="actualSourceUnitCode">Unit actually returned by the source.</param>
    /// <param name="catalogSnapshot">Reference snapshot.</param>
    public static bool IsDeclaredUnit(
        int? declaredSourceUnitId, string? actualSourceUnitCode, UnitCatalogSnapshot catalogSnapshot)
        => BoundaryUnitConversion.IsDeclaredUnit(declaredSourceUnitId, actualSourceUnitCode, catalogSnapshot);

    /// <summary>Converts a value at the boundary.</summary>
    /// <param name="value">Value in the source unit.</param>
    /// <param name="declaredSourceUnitId">Unit declared in the mapping.</param>
    /// <param name="actualSourceUnitCode">Unit actually returned by the source.</param>
    /// <param name="targetUnitId">Target unit.</param>
    /// <param name="catalogSnapshot">Reference snapshot.</param>
    /// <exception cref="BusinessRuleException">
    /// The actual unit does not match the declared one — <c>ECR-INT-0422</c>.
    /// </exception>
    /// <remarks>
    /// ⚠ Explicit <c>uom.Conversion</c> conversions do not reach here: the reference
    /// snapshot does not carry them, and the route goes through the base unit. For the integration
    /// boundary this is correct — <c>LegacyPinned</c> exists to match the
    /// number of the current system in the **submitted report**, not for a raw point.
    /// </remarks>
    public decimal Convert(
        decimal value,
        int declaredSourceUnitId,
        string? actualSourceUnitCode,
        int targetUnitId,
        UnitCatalogSnapshot catalogSnapshot)
    {
        ArgumentNullException.ThrowIfNull(catalogSnapshot);

        EnsureDeclaredUnit(declaredSourceUnitId, actualSourceUnitCode, catalogSnapshot, "—");

        // ⛔ D-173 (V-4): arithmetic is in `BoundaryUnitConversion` (Ecr.Application),
        // only delegation here. Materialization lives in the infrastructure, which does not
        // reference this adapter; a second copy of the multiplier would diverge from
        // the first silently: both give a number, and neither fails.
        return BoundaryUnitConversion.Convert(value, declaredSourceUnitId, targetUnitId, catalogSnapshot, converter);
    }
}
