using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IUnitCatalog"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// Знімок береться одним запитом і кешується на час запиту: перевірка
/// публікації обходить тисячі формул, і кожна може згадати <c>CONVERT</c>.
/// </remarks>
public sealed class UnitCatalog(EcrDbContext db) : IUnitCatalog
{
    private UnitCatalogSnapshot? _cached;

    /// <inheritdoc />
    public async Task<UnitCatalogSnapshot> GetAsync(CancellationToken ct)
    {
        if (_cached is not null)
        {
            return _cached;
        }

        var units = await db.Units
            .AsNoTracking()
            .OrderBy(u => u.Code)
            .Select(u => new UnitRow(
                u.Id, u.Code, u.DimensionId, u.FactorToBase, u.OffsetToBase,
                u.NumeratorUnitId, u.DenominatorUnitId, u.IsBase, u.SymbolL10n, u.NameL10n, u.MinValue, u.MaxValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ Q-297: розмірностей у системі десятки — окремий запит до
        // `uom.Dimension` коштує один звід, а не по одному на кожну одиницю.
        // Без нього `GET /api/v1/units` мав би лише голий `dimensionId`, і
        // клієнт показував би число замість «Mass»/«Volume».
        var dimensionCodes = await db.Dimensions
            .AsNoTracking()
            .Select(d => new { d.Id, d.Code })
            .ToDictionaryAsync(d => d.Id, d => d.Code, ct)
            .ConfigureAwait(false);

        // ⚠ Похідні одиниці складаються ПОСИЛАННЯМИ на чисельник і знаменник
        // (ФВ-16.2), а не розбираються з рядка «g/s». Розбір рядка означав би,
        // що «kg/h» і «kg / h» — різні одиниці, а «kgh» — теж якась.
        var derived = units
            .Where(u => u.NumeratorUnitId is not null && u.DenominatorUnitId is not null)
            .ToDictionary(
                u => $"{u.NumeratorUnitId}|{u.DenominatorUnitId}",
                u => u.Id,
                StringComparer.Ordinal);

        _cached = new UnitCatalogSnapshot(
            units.ToDictionary(
                u => u.Code,
                u => new UnitRef(
                    u.Id, u.Code, u.DimensionId, u.FactorToBase, u.OffsetToBase,
                    DimensionCode: dimensionCodes.GetValueOrDefault(u.DimensionId, string.Empty),
                    SymbolL10n: u.SymbolL10n.Values,
                    NameL10n: u.NameL10n.Values,
                    IsBase: u.IsBase,
                    MinValue: u.MinValue,
                    MaxValue: u.MaxValue),
                StringComparer.OrdinalIgnoreCase),
            derived);

        return _cached;
    }

    /// <summary>Рядок довідника одиниць.</summary>
    /// <remarks>
    /// Названий тип, а не анонімний: анонімний розриває вираз фігурною дужкою,
    /// і архітектурне правило «<c>ToListAsync</c> без <c>Take</c>» бачить
    /// половину інструкції без межі (`D1-08`).
    /// </remarks>
    private sealed record UnitRow(
        int Id,
        string Code,
        byte DimensionId,
        decimal FactorToBase,
        decimal OffsetToBase,
        int? NumeratorUnitId,
        int? DenominatorUnitId,
        bool IsBase,
        LocalizedText SymbolL10n,
        LocalizedText NameL10n,
        decimal? MinValue,
        decimal? MaxValue);
}
