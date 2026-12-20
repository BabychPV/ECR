// src/Ecr.Application/Ports/IImportPreviewStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Temporary store of built import diffs.
/// </summary>
/// <remarks>
/// ⚠ Імпорт розділений на перегляд і застосування (ФВ-4.3), а між ними
/// проходить час і, як правило, інший HTTP-запит — можливо, до іншого
/// інстансу застосунку. Тому diff живе <b>поза пам'яттю процесу</b>: у
/// пам'яті він знайшовся б лише тоді, коли пощастило потрапити на той самий
/// інстанс, і «застосувати» ламалося б випадково.
/// <para>
/// ⛔ The lifetime is limited deliberately. A diff is a snapshot of someone else's data at the moment of
/// preview; applied a day later, it would overwrite work done
/// after it. The lifetime introduces a bound after which one must preview again.
/// </para>
/// </remarks>
public interface IImportPreviewStore
{
    /// <summary>Stores a diff under a token.</summary>
    /// <param name="token">Preview token.</param>
    /// <param name="payloadJson">Serialized diff.</param>
    /// <param name="lifetime">How long it lives.</param>
    /// <param name="ct">Cancellation.</param>
    public Task SaveAsync(string token, string payloadJson, TimeSpan lifetime, CancellationToken ct);

    /// <summary>Читає diff; <c>null</c> — токена немає або строк вийшов.</summary>
    /// <param name="token">Токен перегляду.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> FindAsync(string token, CancellationToken ct);

    /// <summary>Removes an applied diff.</summary>
    /// <param name="token">Preview token.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ It is removed precisely after applying: otherwise the same diff could
    /// be applied twice, and the second time it would write over its own
    /// result, taking it for someone else's edit.
    /// </remarks>
    public Task RemoveAsync(string token, CancellationToken ct);
}
