using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-pi-sync-own-query (D-32): лок синку потоків джерела між інстансами — <see cref="SqlDistributedLock"/>
/// (<c>sp_getapplock</c> рівня сесії на ВЛАСНОМУ з'єднанні, яке живе рівно стільки, скільки лок: у пул воно повертається вже
/// без лока). Нових об'єктів бази немає.
/// </summary>
/// <remarks>
/// ⛔ Порядок локів: лок задачі розкладу (<see cref="QuartzJobAdapter"/>, <c>Ecr.Job.*</c>) → лок джерела. Лок джерела береться
/// лише спробою без очікування, тож циклу очікування з ним не буває.
/// </remarks>
public sealed class CalcSubjectSourceLock(EcrDbContext db) : ICalcSubjectSourceLock
{
    /// <summary>Ім'я applock-а джерела.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    public static string Resource(int dataSourceId)
        => string.Create(CultureInfo.InvariantCulture, $"ecr.calc-subject-sync:source:{dataSourceId}");

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryEnterAsync(int dataSourceId, CancellationToken ct)
    {
        // Не SQL Server (тести на провайдері пам'яті) — інстанс один, лока немає.
        if (!db.Database.IsSqlServer() || db.Database.GetConnectionString() is not { } connectionString)
        {
            return NoLock.Instance;
        }

        return await SqlDistributedLock.TryAcquireAsync(connectionString, Resource(dataSourceId), ct).ConfigureAwait(false);
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
