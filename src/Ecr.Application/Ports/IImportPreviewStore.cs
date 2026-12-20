// src/Ecr.Application/Ports/IImportPreviewStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Temporary store of built import diffs.
/// </summary>
/// <remarks>
/// ⚠ The import is split into preview and apply (FR-4.3), and between them
/// time passes and, as a rule, a different HTTP request — possibly to another
/// application instance. So the diff lives <b>outside process memory</b>: in
/// memory it would be found only if we happened to land on the same
/// instance, and "apply" would break at random.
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

    /// <summary>Reads a diff; <c>null</c> — no such token or it expired.</summary>
    /// <param name="token">Preview token.</param>
    /// <param name="ct">Cancellation.</param>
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
