namespace Ecr.Application.Ports;

/// <summary>
/// ✎ огляд L #1312 MED-2: пам'ять власників адрес збору (<c>ext.SourceElementKey</c>) — щоб природний ключ сирої точки
/// не переїжджав, коли в AF зʼявляється однойменний елемент. Окремий порт (як <see cref="ITemplateElementExpansionSource"/>):
/// сховище без нього дає збирачу порожню пам'ять — тоді діє правило без власників (однойменні — усі <c>ім'я{ID}</c>).
/// </summary>
public interface ISourceElementKeyStore
{
    /// <summary>Власники адрес сутності: адреса → ID елемента AF (без урахування регістру).</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyDictionary<string, string>> GetElementKeysAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Записує власників нових адрес; наявний запис адреси НЕ перезаписується (ідемпотентно).</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="keys">Адреси з ID елемента (адреси без ID пропускаються).</param>
    /// <param name="ct">Скасування.</param>
    public Task AddElementKeysAsync(int sourceEntityId, IReadOnlyCollection<SourceElementAddress> keys, CancellationToken ct);
}
