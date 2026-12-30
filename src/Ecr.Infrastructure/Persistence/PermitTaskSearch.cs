using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPermitTaskSearch"/>: each step in a scope of its own, so that nothing is held between them.</summary>
/// <param name="scopes">Makes the scopes.</param>
public sealed class PermitTaskSearch(IServiceScopeFactory scopes) : IPermitTaskSearch
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<long>>> SplitAsync(PermitTaskQuestion question, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await StoreOf(scope).SplitAsync(question, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PermitTaskPart> SearchAsync(PermitTaskQuestion question, IReadOnlyList<long> permits, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await StoreOf(scope).SearchAsync(question, permits, ct).ConfigureAwait(false);
    }

    private static PermitTaskStore StoreOf(AsyncServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<EcrDbContext>());
}
