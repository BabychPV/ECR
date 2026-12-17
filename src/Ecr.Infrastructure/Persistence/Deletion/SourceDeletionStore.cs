using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;

namespace Ecr.Infrastructure.Persistence.Deletion;

/// <summary>Сховище кошика (заглушка до реалізації).</summary>
public sealed class SourceDeletionStore(EcrDbContext db) : ISourceDeletionStore
{
    private readonly EcrDbContext _db = db;

    /// <inheritdoc />
    public Task<SourceDeletionScope?> ResolveScopeAsync(SourceDeletionKind kind, int id, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<SourceDeletionView?> FindLiveAsync(SourceDeletionKind kind, int id, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<int> SoftDeleteAsync(SourceDeletionScope scope, SourceSoftDelete request, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task SetJobAsync(int deletionId, string jobId, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<SourceRestored?> RestoreAsync(int deletionId, int userId, DateTime utcNow, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceDeletionView>> ListAsync(CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<IReadOnlyList<int>> DueAsync(DateTime utcNow, CancellationToken ct) => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<SourcePurgeStep> PurgeStepAsync(int deletionId, int batchSize, DateTime utcNow, CancellationToken ct) => throw new NotImplementedException();
}

/// <summary>Збирачі наслідків (заглушка до реалізації).</summary>
public static class SourceDeleteImpactProviders
{
    /// <summary>Усі збирачі.</summary>
    public static IReadOnlyList<ISourceDeleteImpactProvider> Create(EcrDbContext db, Domain.Abstractions.IClock clock) => throw new NotImplementedException();
}

/// <summary>Збирач потоків (заглушка).</summary>
public sealed class StreamImpactProvider;

/// <summary>Крок плану (заглушка).</summary>
public sealed record SourcePurgeTableStep(string Table, string Predicate, string? SetNullColumn);

/// <summary>План стирання (заглушка).</summary>
public sealed class SourceDeletionPlan
{
    /// <summary>Кроки.</summary>
    public IReadOnlyList<SourcePurgeTableStep> Steps { get; } = [];

    /// <summary>Будує план з моделі.</summary>
    public static SourceDeletionPlan Build(Microsoft.EntityFrameworkCore.Metadata.IModel model) => throw new NotImplementedException();
}
