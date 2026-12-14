using Ecr.Expressions.Binding;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ no-hardcode PR3: ребра <c>DOCVALUE</c> версії методології в <c>cfg.FormulaDependency</c> (джерело
/// <c>MethodologyVersionSource</c>) — шаблон-джерело, таблиця чи довідник R. Пише публікація; наявним версіям — дозапис на старті.
/// </summary>
public interface IMethodologySourceReadStore
{
    /// <summary>Замінює ребра версії (у поточному контексті; зберігає транзакція публікації).</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="reads">Читання з <see cref="SourceTableReads.OfAll"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки ребер додано.</returns>
    public Task<int> ReplaceAsync(int methodologyVersionId, IReadOnlyList<SourceTableRead> reads, CancellationToken ct);
}
