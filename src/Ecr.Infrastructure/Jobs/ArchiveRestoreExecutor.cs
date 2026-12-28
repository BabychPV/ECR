using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a, §10.5): виклик <c>arc.usp_RestoreYear</c> на діапазон року і читання прогону
/// <c>FromArchive</c> ініціатора — дзеркало <see cref="ArchiveYearExecutor"/> для нічного диригента.
/// </summary>
/// <remarks>
/// ⛔ Перевірок «можна чи ні» тут немає: їх робить диригент (запит черги під паузою) і, остаточно, процедура — запобіжник
/// 50015 до будь-якого запису, звірка сум 50011 (архів не чіпається, поки суми не зійшлися). Видаляє процедура лише
/// рядки <c>arc.*</c> діапазону (рішення власника П1) — інші роки не чіпаються.
/// </remarks>
/// <param name="db">Контекст (scoped задачі).</param>
/// <param name="capabilities">Розмір пакета копіювання.</param>
/// <param name="months">Which tables the installation keeps once a year.</param>
public class ArchiveRestoreExecutor(EcrDbContext db, ISqlCapabilities capabilities, IMonthColumnRouter? months = null)
{
    /// <summary>Номери <c>THROW</c> запобіжників <c>arc.usp_RestoreYear</c>, що спрацьовують ДО будь-якого запису.</summary>
    public static readonly IReadOnlySet<int> GuardErrorNumbers = new HashSet<int> { 50015, 50026 };

    /// <summary>H04: another session transfers, returns or removes right now. Nothing was changed; the return waits for the next night.</summary>
    public const int BusyErrorNumber = 50025;

    /// <summary>Повертає діапазон з архіву і повертає прогін ініціатора; <c>null</c> — рядка прогону немає.</summary>
    /// <param name="projectId">Проєкт-ініціатор (журнал процедура пише всім проєктам діапазону).</param>
    /// <param name="fromPeriodKey">Перший період.</param>
    /// <param name="toPeriodKey">Останній період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="SqlException">Відмова запобіжника або збій процедури.</exception>
    public virtual async Task<ArchiveYearRun?> ExecuteAsync(int projectId, int fromPeriodKey, int toPeriodKey, CancellationToken ct)
    {
        // ⚠ Та сама стеля, що в архівації (S-09), і так само лише на цю команду.
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(ArchiveJob.CommandTimeoutSeconds);
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "EXEC arc.usp_RestoreYear @ProjectId, @FromPeriodKey, @ToPeriodKey, @BatchSize",
                [
                    new SqlParameter("@ProjectId", projectId),
                    new SqlParameter("@FromPeriodKey", fromPeriodKey),
                    new SqlParameter("@ToPeriodKey", toPeriodKey),
                    new SqlParameter("@BatchSize", capabilities.ArchiveBatchSize),
                ],
                ct).ConfigureAwait(false);

            // A year archived by a version before may bring back manual marks that lie at the opened month: moved before the
            // project is opened and its months are recalculated. An error fails the return, and the next night repeats both.
            _ = await new OverrideMarkOwnerRepair(db).MoveAsync(ct).ConfigureAwait(false);

            // Cells connected to a source while the year lay in the archive: the typed numbers get their marks before a load can write.
            await new FieldMapConversionStore(db, months)
                .KeepHumanCellsOfReturnedMonthsAsync(null, fromPeriodKey, toPeriodKey, TimeProvider.System.GetUtcNow().UtcDateTime, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }

        return await db.ArchiveRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Direction == ArchiveRun.FromArchive)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new ArchiveYearRun(r.Id, r.Status, r.RowsMoved, r.LastDonePeriodKey))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }
}
