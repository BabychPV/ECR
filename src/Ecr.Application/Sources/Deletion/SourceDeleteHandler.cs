// src/Ecr.Application/Sources/Deletion/SourceDeleteHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Sources.Deletion;

/// <summary>Видалення з'єднання, сутності збору чи потоку (заглушка до реалізації).</summary>
public sealed class SourceDeleteHandler(
    ISourceDeletionStore store,
    IEnumerable<ISourceDeleteImpactProvider> providers,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IBackgroundJobScheduler jobs,
    SourceDeletionPolicy policy,
    ICalcSubjectSourceLock sourceLock,
    ISourceDeletionScheduling scheduling)
{
    /// <summary>Залежності (заглушка).</summary>
    public IReadOnlyList<object> Dependencies => [store, providers, access, currentUser, uow, audit, clock, jobs, policy, sourceLock, scheduling];

    /// <summary>Перегляд наслідків.</summary>
    public Task<SourceDeleteImpactDto> PreviewAsync(SourceDeletionKind kind, int id, CancellationToken ct)
        => throw new NotImplementedException();

    /// <summary>М'яке видалення.</summary>
    public Task<SourceDeleteAccepted> DeleteAsync(
        SourceDeletionKind kind, int id, string? ifMatch, SourceDeleteRequest request, CancellationToken ct)
        => throw new NotImplementedException();

    /// <summary>Відновлення.</summary>
    public Task<SourceDeletionView> RestoreAsync(SourceDeletionKind kind, int id, CancellationToken ct)
        => throw new NotImplementedException();

    /// <summary>Кошик.</summary>
    public Task<IReadOnlyList<SourceDeletionView>> ListAsync(CancellationToken ct)
        => throw new NotImplementedException();
}

/// <summary>Розклади об'єктів кошика: зняти з планувальника при видаленні, повернути при відновленні.</summary>
public interface ISourceDeletionScheduling
{
    /// <summary>Знімає розклади збору сутностей і синку потоків з планувальника.</summary>
    /// <param name="entityIds">Сутності.</param>
    /// <param name="streamIds">Потоки.</param>
    /// <param name="ct">Скасування.</param>
    public Task UnscheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct);

    /// <summary>Повертає розклади відновлених сутностей і потоків (вимкнені лишаються знятими).</summary>
    /// <param name="entityIds">Сутності.</param>
    /// <param name="streamIds">Потоки.</param>
    /// <param name="ct">Скасування.</param>
    public Task RescheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct);
}