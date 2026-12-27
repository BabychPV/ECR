using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Архівація закритого року.
/// </summary>
/// <remarks>
/// ⚠ Сам DDL і <c>TRUNCATE … WITH (PARTITIONS)</c> виконує **збережена
/// процедура під окремим principal** (`D-66`): обліковий запис застосунку не
/// має ані DDL-прав, ані права запису в <c>arc.*</c>. Ця задача лише **викликає**
/// процедуру, стежить за прогресом і алертить.
/// </remarks>
[RunsDuringMaintenance] // P3: саме перенесення — виняток з паузи вікна обслуговування.
public sealed class ArchiveJob(
    EcrDbContext db,
    ISqlCapabilities capabilities,
    IClock clock,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; без них (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null) : IBackgroundJob
{
    /// <summary>Код задачі в журналі обслуговування.</summary>
    public static string Code => "archive-year";

    /// <summary>
    /// Скільки секунд дається команді <c>EXEC arc.usp_ArchiveYear</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>S-09</c>. Глобальний <c>Database:CommandTimeoutSeconds = 60</c>
    /// (<c>DependencyInjection.cs:58</c>) поставлений під ІНТЕРАКТИВНИЙ запит,
    /// і архівація року йшла під ним же. Рік — це десятки мільйонів рядків
    /// (<c>14-performance.md</c> §6 п. 4), тобто таймаут був не ризиком, а
    /// ГАРАНТІЄЮ: кожен прогін падав і кожне падіння вело до ретраю
    /// (<see cref="QuartzJobAdapter.MaxRetryAttempts"/> — три), а ретрай
    /// запускав другу архівацію того самого року поверх першої, яка на сервері
    /// ще котиться.
    /// <para>
    /// ⚠ Чотири години — СТЕЛЯ, а не бюджет: процедура має вкластися у вікно
    /// низької активності, і якщо вона його проїла, це аварія, про яку треба
    /// дізнатися, а не чекати далі. Число — судження: жоден документ не
    /// називає тривалості архівації (<c>14-performance.md</c> §6 п. 4 дає
    /// критерій «без блокування робочих запитів» і не дає часу).
    /// </para>
    /// <para>
    /// ⚠ Константа В КОДІ навмисно. Ключ конфігурації сюди просився б, але
    /// <c>appsettings.json</c> тримає інший рядок директиви разом зі сторожем
    /// <c>ConfigurationKeysTests</c> (ключ без читача і читач без ключа —
    /// обидва червоні). Потреба названа окремим <c>[debt]</c>.
    /// </para>
    /// </remarks>
    public const int CommandTimeoutSeconds = 4 * 60 * 60;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = ArchiveRequest.Parse(payload);

        var project = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == request.ProjectId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Project {request.ProjectId} does not exist.");

        // ⛔ Фізична архівація йде лише для проєкту, ВЖЕ позначеного
        // заархівованим, і лише після того, як сплив річний грейс (ФВ-1.9).
        // Архівація відкритого року означала б, що дані зникають із-під рук
        // того, хто їх зараз заповнює.
        //
        // ⚠ Два кроки навмисно різні: позначку ставить людина через
        // `POST /api/v1/projects/{id}/archive` (перевіряючи, що всі періоди
        // закриті), а фізичне перенесення в `arc.*` робить ця задача. Стан
        // `Closed` на рівні проєкту прибрано (`D-123`): він мав сенс лише для
        // періоду.
        if (project.Status != ProjectStatus.Archived)
        {
            throw new InvalidOperationException(
                $"Project {request.ProjectId} is in state {project.Status}: "
                + "physical archiving runs only for a project marked as archived.");
        }

        // ⛔ ФВ-1.8 / АРХ-1: відлік — від КІНЦЯ РОКУ проєкту (`PeriodEnd`, 31.12)
        // у поясі майданчика, а не від `ClosedAt`. Доти ворота рахувались від
        // моменту позначки «заархівовано»: пізня позначка відсувала архівацію
        // без причини, а рання (одразу після 31.12, якби всі періоди вже
        // закрились) — ні від чого не залежала. Вікно — те саме, що тримає
        // періоди року в `Grace` (`YearGraceWindow`), тож архівація не
        // починається, доки дані року ще правляться.
        var resolved = await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
            .ConfigureAwait(false);
        var window = resolved.Grace;

        if (clock.UtcNow < window.EndsAtUtc)
        {
            throw new InvalidOperationException(
                $"Yearly grace of project {request.ProjectId} lasts until {window.LastDay:yyyy-MM-dd} inclusive "
                + $"(year end {project.PeriodEnd:yyyy-MM-dd} + {resolved.OffsetDays} days): "
                + "archiving is premature.");
        }

        var range = ArchiveRange.ForYear(request.Year, project.PeriodKind);

        await progress
            .ReportKeyAsync(
                0,
                "jobs.archiveRange",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["from"] = range.From.ToString(CultureInfo.InvariantCulture),
                    ["to"] = range.To.ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);

        // ✎ P7a: виклик процедури й читання прогону — ArchiveYearExecutor (той самий для нічного диригента).
        var run = await new ArchiveYearExecutor(db, capabilities)
            .ExecuteAsync(request.ProjectId, range.From, range.To, ct)
            .ConfigureAwait(false);

        // ⚠ При провалі — алерт і ЗУПИНКА, не повторна спроба. Дані джерела на
        // місці: процедура не видаляє нічого, поки суми не збіглися. Повторний
        // запуск продовжить із LastDonePeriodKey (АРХ-3a), а не почне спочатку
        // — рік це десятки мільйонів рядків, і другий прохід не вкладеться у
        // вікно низької активності.
        await progress
            .ReportAsync(
                100,
                run is null
                    ? JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope("jobs.archiveRunMissing"))
                    : JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                        "jobs.archiveResult",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["status"] = run.Status,
                            ["rowsMoved"] = run.RowsMoved.ToString(CultureInfo.InvariantCulture),
                            ["lastPeriod"] = run.LastDonePeriodKey?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                        })),
                ct)
            .ConfigureAwait(false);
    }

}

/// <summary>Підсумок прогону архівації (рядок <c>itg.ArchiveRun</c> проєкту-ініціатора).</summary>
/// <param name="RunId">Прогін.</param>
/// <param name="Status">Стан: <c>Completed</c>, <c>Failed</c>, <c>Running</c>.</param>
/// <param name="RowsMoved">Перенесено рядків.</param>
/// <param name="LastDonePeriodKey">Останній завершений період.</param>
public sealed record ArchiveYearRun(long RunId, string Status, long RowsMoved, int? LastDonePeriodKey);

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a): виклик <c>arc.usp_ArchiveYear</c> на діапазон і читання прогону — спільне ядро
/// <see cref="ArchiveJob"/> (ручна задача на проєкт) і нічного диригента (<see cref="ArchiveTransferJob"/>, один виклик на рік:
/// процедура однаково переносить партицію цілком).
/// </summary>
/// <remarks>
/// ⛔ Перевірок «можна чи ні» тут немає: їх роблять викликачі (стан і грейс — <see cref="ArchiveJob"/>, план —
/// диригент) і, остаточно, ЗАПОБІЖНИКИ процедури (50012/50013/50016/50017 — відмова до будь-якого запису).
/// </remarks>
/// <param name="db">Контекст (scoped задачі).</param>
/// <param name="capabilities">Розмір пакета копіювання.</param>
public class ArchiveYearExecutor(EcrDbContext db, ISqlCapabilities capabilities)
{
    /// <summary>Переносить діапазон в архів і повертає прогін ініціатора; <c>null</c> — рядка прогону немає.</summary>
    /// <param name="projectId">Проєкт-ініціатор (журнал процедура пише всім проєктам діапазону).</param>
    /// <param name="fromPeriodKey">Перший період.</param>
    /// <param name="toPeriodKey">Останній період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="SqlException">Відмова запобіжника або збій процедури.</exception>
    public virtual async Task<ArchiveYearRun?> ExecuteAsync(int projectId, int fromPeriodKey, int toPeriodKey, CancellationToken ct)
    {
        // ⚠ Таймаут ставиться на КОНТЕКСТ і повертається назад. Контекст задачі
        // scoped (QuartzJobAdapter створює scope на прогін), тож чужого запиту
        // ця стеля не зачепить; але лишити її на решту запитів САМОЇ задачі
        // означало б сховати за чотирма годинами зависання читання нижче —
        // читання журналу прогонів мусить далі падати швидко.
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(ArchiveJob.CommandTimeoutSeconds);

        try
        {
            // ⚠ Викликається ПРОЦЕДУРА. Копіювання, звірка сум і звільнення
            // партицій — усе там, під окремим principal (D-66). Спроба зробити
            // те саме з застосунку впала б на правах, і — гірше — зробила б
            // половину.
            await db.Database.ExecuteSqlRawAsync(
                "EXEC arc.usp_ArchiveYear @ProjectId, @FromPeriodKey, @ToPeriodKey, @BatchSize, @RemoveResults",
                [
                    new SqlParameter("@ProjectId", projectId),
                    new SqlParameter("@FromPeriodKey", fromPeriodKey),
                    new SqlParameter("@ToPeriodKey", toPeriodKey),
                    new SqlParameter("@BatchSize", capabilities.ArchiveBatchSize),
                    // H04: the live results go in portions with the next nightly conductor (ArchivedResultRemoval).
                    new SqlParameter("@RemoveResults", false),
                ],
                ct).ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }

        return await db.ArchiveRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new ArchiveYearRun(r.Id, r.Status, r.RowsMoved, r.LastDonePeriodKey))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Діапазон ключів періодів року.
/// </summary>
/// <remarks>
/// ⛔ Виводиться з <see cref="PeriodKind"/>, а не жорстко як
/// <c>YYYY01…YYYY12</c>. <c>PeriodKey = Year*100 + Sequence</c> (R-A6), і
/// <c>Sequence</c> — порядковий номер періоду в році: у квартальному проєкті
/// їх чотири. Жорсткий діапазон до дванадцяти пройшовся б по восьми
/// неіснуючих партиціях — і кожна з них зробила б `TRUNCATE` по чужих даних,
/// якби ключ випадково збігся з іншим проєктом.
/// </remarks>
public static class ArchiveRange
{
    /// <summary>Скільки періодів має рік за гранулярністю.</summary>
    /// <param name="kind">Гранулярність періодів проєкту.</param>
    /// <exception cref="ArgumentOutOfRangeException">Невідома гранулярність.</exception>
    public static int PeriodsInYear(PeriodKind kind)
        => kind switch
        {
            PeriodKind.Monthly => 12,
            PeriodKind.Quarterly => 4,
            PeriodKind.Yearly => 1,

            // ⚠ Custom не має відомого наперед числа періодів (R-B5): діапазон
            // для нього рахується з календаря проєкту, а не з гранулярності.
            // Мовчазна дванадцятка тут була б здогадкою про чужі дані.
            _ => throw new ArgumentOutOfRangeException(
                nameof(kind), kind, "The number of periods in a year is unknown for this granularity."),
        };

    /// <summary>Діапазон ключів року.</summary>
    /// <param name="year">Рік.</param>
    /// <param name="kind">Гранулярність періодів проєкту.</param>
    public static (int From, int To) ForYear(int year, PeriodKind kind)
    {
        var count = PeriodsInYear(kind);
        return ((year * 100) + 1, (year * 100) + count);
    }
}

/// <summary>Завдання на архівацію.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Year">Рік, який архівують.</param>
public sealed record ArchiveRequest(int ProjectId, int Year)
{
    /// <summary>Налаштування розбору; спільні на всі виклики.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги.</summary>
    /// <param name="payload">Завдання: типізоване або JSON.</param>
    public static ArchiveRequest Parse(object? payload)
    {
        if (payload is ArchiveRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        return System.Text.Json.JsonSerializer.Deserialize<ArchiveRequest>(json, Options)
               ?? throw new InvalidOperationException(
                   "Archive job cannot be parsed: unknown payload shape.");
    }
}
