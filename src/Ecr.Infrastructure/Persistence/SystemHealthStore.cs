// src/Ecr.Infrastructure/Persistence/SystemHealthStore.cs

using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ISystemHealthStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⛔ Віддаються лише числа й мітки часу (див. <see cref="ISystemHealthStore"/>).
/// Два запити до СИСТЕМНИХ уявлень СУБД (<c>msdb</c>, <c>sys.dm_os_volume_stats</c>)
/// потребують прав, яких застосунок може не мати, тож кожен обгорнуто: відмова —
/// <c>null</c> і запис у журнал (лише тип винятку), а не 500 і не текст помилки
/// клієнтові.
/// </remarks>
public sealed partial class SystemHealthStore(
    EcrDbContext db,
    ILogger<SystemHealthStore> logger,
    HealthProbeSql? probes = null,
    HealthCountCache? failedCache = null,
    string hse400TemplateCode = Hse400CompositionMapping.TemplateCode,
    string hse400RegistryCode = Hse400CompositionMapping.RegistryCode) : ISystemHealthStore
{
    /// <summary>Вікно «прогалин покриття».</summary>
    private static readonly TimeSpan GapWindow = TimeSpan.FromDays(7);

    /// <summary>Події покриття, після яких дані за інтервал НЕ перенесено.</summary>
    private static readonly string[] GapStatuses =
    [
        CollectionCoverage.SkippedPeriodClosed,
        CollectionCoverage.SkippedPointCeiling,
        CollectionCoverage.SkippedWriteConflict,
        CollectionCoverage.SkippedNeedsConfirmation,
        CollectionCoverage.SkippedDependency,
        CollectionCoverage.SourceDataRefused,

        // D2-02: за скінчений період придатних точок немає — комірку не оновлено.
        // `PartialCoverage` сюди НЕ входить: число перенесено, хоч і неповне.
        CollectionCoverage.SkippedNoData,
    ];

    /// <summary>
    /// Число активних джерел, у яких ОСТАННІЙ запуск якоїсь сутності — провал. «Останній»
    /// — <c>ROW_NUMBER</c> за (<c>StartedAt DESC, Id DESC</c>): один прохід і один рядок на
    /// сутність замість <c>NOT EXISTS</c> по кожному провалу (O(N·k)). Сталий текст, без вводу.
    /// </summary>
    private const string FailedSourcesSql = """
        SELECT COUNT(DISTINCT s.Id) AS Value
          FROM (SELECT r.SourceEntityId, r.Status,
                       ROW_NUMBER() OVER (PARTITION BY r.SourceEntityId ORDER BY r.StartedAt DESC, r.Id DESC) AS rn
                  FROM itg.CollectionRun AS r) AS x
          JOIN ext.SourceEntity AS e ON e.Id = x.SourceEntityId
          JOIN ext.DataSource AS s ON s.Id = e.DataSourceId
         WHERE x.rn = 1 AND x.Status = 'Failed' AND s.IsActive = 1
        """;

    /// <summary>Скільки чекаємо на один зонд до системного уявлення СУБД.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    private readonly HealthProbeSql _probes = probes ?? HealthProbeSql.Default;

    // Без переданого кешу (прямі виклики в тестах) — власний, на екземпляр: між викликами
    // одного store діє, між різними — ні. У DI — синглтон хоста.
    private readonly HealthCountCache _failedCache = failedCache ?? new HealthCountCache();

    /// <inheritdoc />
    public Task<SystemHealthSnapshot> ReadAsync(DateTime utcNow, CancellationToken ct)
        // ⚠ Знімок спільний для всіх, хто має System.ViewHealth: холодний прохід по
        // CollectionRun/Coverage + msdb займав 12–16 с, тож його рахує один виклик на 30 с,
        // а при збої віддається попередній знімок (HealthCountCache.GetOrComputeSnapshotAsync).
        => _failedCache.GetOrComputeSnapshotAsync(utcNow, token => ReadCoreAsync(utcNow, token), ct);

    private async Task<SystemHealthSnapshot> ReadCoreAsync(DateTime utcNow, CancellationToken ct)
    {
        var day = utcNow.AddHours(-24);
        var week = utcNow - GapWindow;

        // Один агрегат: лічильники черги (стан Running/Queued — без вікна, Failed — за добу).
        var jobs = await db.JobProgresses.AsNoTracking()
            .Where(p => p.State == "Running" || p.State == "Queued" || (p.State == "Failed" && p.UpdatedAt >= day))
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Running = g.Count(p => p.State == "Running"),
                Queued = g.Count(p => p.State == "Queued"),
                Failed = g.Count(p => p.State == "Failed"),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var active = await db.DataSources.AsNoTracking().CountAsync(s => s.IsActive, ct).ConfigureAwait(false);

        // Активне джерело «провалене», якщо для якоїсь його сутності останній запуск
        // збору завершився провалом (новіших запусків тієї ж сутності немає).
        // ⚠ Дорогий запит (скан усіх запусків). Власного кешу тут немає навмисно: ReadAsync уже
        // віддає знімок з кешу на 30 с (HealthCountCache.SnapshotTtl) — другий рівень зверху давав б
        // число віком до 90 с і розходився б із тестом на TTL.
        var failedSources = await db.Database
            .SqlQueryRaw<int>(FailedSourcesSql)
            .SingleAsync(ct)
            .ConfigureAwait(false);

        var gaps = await db.CollectionCoverages.AsNoTracking()
            .CountAsync(c => c.CoveredTo >= week && c.Status != null && GapStatuses.Contains(c.Status), ct)
            .ConfigureAwait(false);

        // Момент останньої помилки — максимум із трьох джерел правди про провал.
        var lastJobError = await db.JobProgresses.AsNoTracking()
            .Where(p => p.State == "Failed")
            .MaxAsync(p => (DateTime?)p.UpdatedAt, ct)
            .ConfigureAwait(false);
        var lastRunError = await db.CollectionRuns.AsNoTracking()
            .Where(r => r.Status == "Failed")
            .MaxAsync(r => r.FinishedAt, ct)
            .ConfigureAwait(false);
        var lastScheduleError = await db.CollectionSchedules.AsNoTracking()
            .MaxAsync(s => s.LastErrorAt, ct)
            .ConfigureAwait(false);

        var freeGb = await ProbeAsync<long?>(_probes.FreeSpaceGb, ct).ConfigureAwait(false);
        var backup = await ProbeAsync<DateTime?>(_probes.LastBackupUtc, ct).ConfigureAwait(false);
        var hse400 = await Hse400DocumentInYearAsync(utcNow.Year, ct).ConfigureAwait(false);
        var hse400Source = await Hse400SourceAsync(utcNow.Year, ct).ConfigureAwait(false);

        return new SystemHealthSnapshot(
            new HealthJobCounts(jobs?.Running ?? 0, jobs?.Queued ?? 0, jobs?.Failed ?? 0),
            new HealthSourceCounts(active, failedSources, gaps),
            freeGb is { } gb ? Math.Max(0, gb) : null,
            backup is { } b ? DateTime.SpecifyKind(b, DateTimeKind.Utc) : null,
            Latest(lastJobError, lastRunError, lastScheduleError),
            hse400,
            hse400Source);
    }

    /// <summary>
    /// B80 (N1, RW.5): зв'язка HSE400 → склад Land за рік <paramref name="year"/>: стан-ворота, скільки місяців обраного
    /// документа затверджено і чи є місяць із введеними даними без затвердження. Той самий вибір документа і ті самі
    /// ворота, що в <see cref="Hse400CompositionSnapshotLoader"/>.
    /// </summary>
    private async Task<HealthHse400SourceFacts?> Hse400SourceAsync(int year, CancellationToken ct)
    {
        // ✎ hse400-direct-ref P2 (AC-8): джерело — шаблон HSE400: зв'язка B80 (до P4), інакше налаштування шаблону, коли його
        // документ читають напряму (DOCVALUE, ребра виду 6). Ні того, ні іншого — фактів джерела немає, як доти без зв'язки.
        var binding = await DocumentSourceGate.FindBindingAsync(db, hse400TemplateCode, hse400RegistryCode, ct)
            .ConfigureAwait(false);
        if (binding is null)
        {
            var direct = await SourceLinks.DirectSourcesAsync(db, null, ct).ConfigureAwait(false);
            var link = (await SourceLinks.LoadAsync(db, direct, ct).ConfigureAwait(false))
                .Find(l => l.BindingId is null && string.Equals(l.TemplateCode, hse400TemplateCode, StringComparison.OrdinalIgnoreCase));
            if (link is null)
            {
                return null;
            }

            binding = new DocumentSourceBindingRow(0, 0, link.State, link.ReadFromDocument, link.RecalculateDependents);
        }

        var approvedOnly = binding.SourceState == Domain.Entities.Configuration.DocumentSourceState.ApprovedOnly;
        var tables = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == hse400TemplateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                where !d.IsDeleted
                select new { d.Id, d.Code })
            .ToListAsync(ct).ConfigureAwait(false);
        var tableIds = tables
            .Where(t => Hse400CompositionMapping.Streams.Any(s => string.Equals(s, t.Code, StringComparison.OrdinalIgnoreCase)))
            .Select(t => t.Id)
            .ToList();

        var yearStart = year * 100;
        var yearEnd = (year + 1) * 100;
        var documentId = tableIds.Count == 0
            ? null
            : await (
                    from i in db.TableInstances.AsNoTracking()
                    where tableIds.Contains(i.TableDefId) && i.SheetCopyId == null
                          && i.PeriodKeyValue >= yearStart && i.PeriodKeyValue < yearEnd
                    join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                    join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                    where project.Code != Hse400CompositionMapping.GoldProjectCode
                    select (long?)i.DocumentId)
                .MaxAsync(ct).ConfigureAwait(false);
        if (documentId is not { } chosen)
        {
            return new HealthHse400SourceFacts(approvedOnly, binding.ReadFromDocument, null, false);
        }

        var approved = (await DocumentSourceGate.ApprovedMonthsAsync(db, [chosen], tableIds, ct).ConfigureAwait(false))
            .Where(a => a.Year == year)
            .Select(a => a.Month)
            .ToHashSet();

        var monthsWithData = await (
                from c in db.CellValues.AsNoTracking()
                where c.PeriodKeyValue >= yearStart && c.PeriodKeyValue < yearEnd
                      && tableIds.Contains(c.TableDefId) && !c.IsEmpty
                join r in db.TableRows.AsNoTracking()
                    on new { Id = c.TableRowId, c.PeriodKeyValue } equals new { r.Id, r.PeriodKeyValue }
                join i in db.TableInstances.AsNoTracking()
                    on new { Id = r.TableInstanceId, r.PeriodKeyValue } equals new { i.Id, i.PeriodKeyValue }
                where i.DocumentId == chosen && i.SheetCopyId == null
                join col in db.ColumnDefs.AsNoTracking() on c.ColumnDefId equals col.Id
                where col.IsMonthColumn && col.MonthNumber != null
                select (int)col.MonthNumber!.Value)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

        return new HealthHse400SourceFacts(
            approvedOnly,
            binding.ReadFromDocument,
            approved.Count,
            monthsWithData.Exists(m => !approved.Contains(m)));
    }

    /// <summary>
    /// B105: чи є опублікована версія шаблону HSE400 і документ HSE400 (екземпляр таблиці будь-якої його версії)
    /// з періодом року <paramref name="year"/> — те, що <see cref="Hse400CompositionSnapshotLoader"/> підставив би
    /// замість довідника. Документ проєкту золотих тестів не рахується, як і там.
    /// </summary>
    private async Task<bool> Hse400DocumentInYearAsync(int year, CancellationToken ct)
    {
        var published = await (
                from t in db.Templates.AsNoTracking()
                where t.Code == hse400TemplateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                where v.Status == TemplateVersionStatus.Published
                select v.Id)
            .AnyAsync(ct).ConfigureAwait(false);
        if (!published)
        {
            return false;
        }

        // Період HSE400 — yyyyMM (як у завантажувачі: рік = PeriodKeyValue / 100); межі року — діапазон ключа.
        var yearStart = year * 100;
        var yearEnd = (year + 1) * 100;
        return await (
                from t in db.Templates.AsNoTracking()
                where t.Code == hse400TemplateCode
                join v in db.TemplateVersions.AsNoTracking() on t.Id equals v.TemplateId
                join s in db.SheetDefs.AsNoTracking() on v.Id equals s.TemplateVersionId
                join d in db.TableDefs.AsNoTracking() on s.Id equals d.SheetDefId
                join i in db.TableInstances.AsNoTracking() on d.Id equals i.TableDefId
                where i.PeriodKeyValue >= yearStart && i.PeriodKeyValue < yearEnd && i.SheetCopyId == null
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                where project.Code != Hse400CompositionMapping.GoldProjectCode
                select i.Id)
            .AnyAsync(ct).ConfigureAwait(false);
    }

    private static DateTime? Latest(params DateTime?[] values)
    {
        var present = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();

        return present.Count == 0
            ? null
            : DateTime.SpecifyKind(present.Max(), DateTimeKind.Utc);
    }

    /// <summary>Скалярний запит до системного уявлення; відмова або відсутність права — <c>null</c>.</summary>
    private async Task<T?> ProbeAsync<T>(string sql, CancellationToken ct)
    {
        // ⚠ Таймаут зонда: системні уявлення (msdb, dm_os_volume_stats) бувають повільними;
        // один такий зонд не має тримати всю відповідь — «не відомо» (null), як і за браку права.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            // ⚠ `SELECT … AS Value` — вимога `SqlQueryRaw` для скалярів.
            return await db.Database.SqlQueryRaw<T>(sql).FirstOrDefaultAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // ⛔ Лише ТИП винятку: текст помилки SQL Server містить ім'я сервера, бази
            // чи об'єкта, і це не те, що має опинитися навіть в журналі «для зручності».
            LogProbeSkipped(logger, ex.GetType().Name);

            return default;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Health probe skipped: {ExceptionType}.")]
    private static partial void LogProbeSkipped(ILogger logger, string exceptionType);
}

/// <summary>
/// Тексти двох зондів до системних уявлень СУБД. Окремий тип — щоб тест міг підставити
/// запит, який падає, і довести, що відмова дає <c>null</c>, а не виняток.
/// </summary>
/// <param name="FreeSpaceGb">Скаляр <c>Value</c>: вільні ГБ найповнішого диска файлів даних поточної БД.</param>
/// <param name="LastBackupUtc">Скаляр <c>Value</c>: завершення останньої повної/різницевої копії поточної БД, UTC.</param>
public sealed record HealthProbeSql(string FreeSpaceGb, string LastBackupUtc)
{
    /// <summary>Робочі запити.</summary>
    /// <remarks>
    /// ⚠ <c>sys.dm_os_volume_stats</c> від поточної БД (<c>DB_ID()</c>) — без шляху чи
    /// літери диска у виході; потребує <c>VIEW SERVER STATE</c>. <c>msdb.dbo.backupset</c>
    /// пише локальний час сервера — перераховується в UTC різницею <c>GETDATE</c> і
    /// <c>GETUTCDATE</c>. Копії різницевого типу (<c>I</c>) рахуються, журнал (<c>L</c>) — ні.
    /// </remarks>
    public static HealthProbeSql Default { get; } = new(
        """
        SELECT CAST(MIN(vs.available_bytes) / 1073741824 AS bigint) AS Value
          FROM sys.database_files AS f
         CROSS APPLY sys.dm_os_volume_stats(DB_ID(), f.file_id) AS vs
         WHERE f.type = 0
        """,
        """
        SELECT DATEADD(MINUTE, DATEDIFF(MINUTE, GETDATE(), GETUTCDATE()), MAX(b.backup_finish_date)) AS Value
          FROM msdb.dbo.backupset AS b
         WHERE b.database_name = DB_NAME() AND b.type IN ('D', 'I')
        """);
}
