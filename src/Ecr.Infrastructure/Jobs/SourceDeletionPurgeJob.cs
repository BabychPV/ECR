// src/Ecr.Infrastructure/Jobs/SourceDeletionPurgeJob.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Sources.Deletion;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-source-delete-cascade: задача стирання з кошика — і відкладена на строк утримання (запис видалення), і щогодинний
/// прохід (без payload: прострочені й обірвані).
/// </summary>
public sealed class SourceDeletionPurgeJob(SourceDeletionPurgeHandler handler) : ISourceDeletionPurgeJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        => await handler.RunAsync(Parse(payload), progress, ct).ConfigureAwait(false);

    /// <summary>Розбір payload: типізований, JSON-рядок (черга в базі) або нічого.</summary>
    /// <param name="payload">Payload.</param>
    public static SourceDeletionPurgeRequest? Parse(object? payload)
        => payload switch
        {
            null => null,
            SourceDeletionPurgeRequest typed => typed,
            string json => JsonSerializer.Deserialize<SourceDeletionPurgeRequest>(json, PayloadOptions),
            _ => JsonSerializer.Deserialize<SourceDeletionPurgeRequest>(JsonSerializer.Serialize(payload), PayloadOptions),
        };
}
