// tests/Ecr.Infrastructure.Tests/Jobs/ActiveSourceEntities.cs
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Вмикає сутності джерела тесту на час прогону задачі збору і вимикає їх наприкінці (fx-source-entity-active-toggle).
/// </summary>
/// <remarks>
/// ⚠ Задача збору вимкненої сутності тепер пропускається (огляд #1280), тож тестам збору сутність потрібна ввімкненою. Але
/// активна сутність без завершеного збору, що лишилась у спільній базі, жовтить <c>SourcesHealthCheck</c> для наступних
/// прогонів — тому сутності створюються вимкненими, вмикаються лише тут і вимикаються в <see cref="DisposeAsync"/>
/// (той самий порядок, що й у <c>RegistrySyncJobTests</c>).
/// </remarks>
internal sealed class ActiveSourceEntities : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly int[] _ids;

    private ActiveSourceEntities(string connectionString, int[] ids)
    {
        _connectionString = connectionString;
        _ids = ids;
    }

    /// <summary>Вмикає сутності; вимкне їх <see cref="DisposeAsync"/>.</summary>
    /// <param name="connectionString">База тесту.</param>
    /// <param name="ids">Сутності джерела, створені тестом.</param>
    /// <returns>Область, наприкінці якої сутності знову вимкнені.</returns>
    public static async Task<ActiveSourceEntities> ActivateAsync(string connectionString, params int[] ids)
    {
        var scope = new ActiveSourceEntities(connectionString, ids);
        await scope.SetAsync(active: true);
        return scope;
    }

    /// <summary>Вимикає сутності тесту (для класів, що вмикають їх на весь тест і прибирають у <c>DisposeAsync</c>).</summary>
    /// <param name="connectionString">База тесту.</param>
    /// <param name="ids">Сутності джерела.</param>
    /// <returns>Завершення.</returns>
    public static Task DeactivateAsync(string connectionString, params int[] ids)
        => new ActiveSourceEntities(connectionString, ids).SetAsync(active: false);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await SetAsync(active: false);

    private async Task SetAsync(bool active)
    {
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(_connectionString).Options);
        await db.SourceEntities
            .Where(e => _ids.Contains(e.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.IsActive, active));
    }
}
