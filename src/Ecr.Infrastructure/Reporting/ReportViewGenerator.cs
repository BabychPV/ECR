// src/Ecr.Infrastructure/Reporting/ReportViewGenerator.cs
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Reporting;

/// <summary>
/// Викликає <c>rpt.usp_GenerateTemplateViews</c> (<c>05-rpt-views.sql</c>).
/// </summary>
/// <remarks>
/// ⚠ Викликається ПРОЦЕДУРА, як і <c>arc.usp_ArchiveYear</c> в
/// <c>ArchiveJob</c>: DDL робить вона від імені власника (<c>D-66</c>), а
/// обліковому запису застосунку досить права EXECUTE. ⛔ Публікація версії
/// викликає це ПІСЛЯ коміту й глушить збій (рішення координатора 2026-09-30:
/// SSRS-шар другорядний, публікація — ядро); збій лишається видимим у журналі
/// і на <c>/health/ready</c> (<see cref="IReportViewStatus"/>).
/// </remarks>
public sealed partial class ReportViewGenerator(
    EcrDbContext db,
    IReportViewStatus? status = null,
    ILogger<ReportViewGenerator>? logger = null,
    ICorrelationIdAccessor? correlation = null,
    // ✎ Q-17.7: прапор `Collection:MonthColumnRouting` → процедура будує в'юхи MonthsInColumns із читанням власників;
    // `null` (тести без роутера) = вимкнено, текст в'юх як до Q-17.
    IMonthColumnRouter? monthRouter = null) : IReportViewGenerator
{
    /// <summary>Стеля однієї команди генерації з прапором <c>Collection:MonthColumnRouting</c>, секунди (QA3 D5).</summary>
    public const int RoutedGenerationTimeoutSeconds = 300;

    /// <inheritdoc />
    public Task GenerateAsync(int? templateVersionId, CancellationToken ct)
        => GenerateAsync(templateVersionId, onlyIfChanged: false, ct);

    /// <summary>
    /// AN-155d: <paramref name="onlyIfChanged"/> — лише старт застосунку: процедури самі порівнюють відбиток входів (шаблони,
    /// колонки, прив'язки, прапор, текст процедур) з відбитком останньої успішної повної генерації й пропускають роботу,
    /// якщо нічого не змінилося. <c>false</c> — завжди повна генерація.
    /// </summary>
    public Task GenerateAsync(int? templateVersionId, bool onlyIfChanged, CancellationToken ct)
        => RunAsync(templateVersionId, templateViews: true, stableViews: true, stableTemplateId: null, onlyIfChanged, ct);

    /// <inheritdoc />
    /// <remarks>
    /// A step of the job (<see cref="Infrastructure.Jobs.ReportViewsJob"/>): what is current already isn't made again (the run over all templates at the start and
    /// the job of a template often follow each other), and there is time for the largest template, because nobody waits for the answer.
    /// </remarks>
    public Task GenerateVersionViewsAsync(int templateVersionId, CancellationToken ct)
        => RunAsync(templateVersionId, templateViews: true, stableViews: false, stableTemplateId: null, onlyIfChanged: true, ct, background: true);

    /// <inheritdoc />
    /// <remarks>
    /// From now on a document can be approved without that column and moved there. Views that ask for the column already are left as they are.
    /// </remarks>
    public async Task<IReadOnlyList<int>> OtherVersionsAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateVersionIds);
        var others = new SortedSet<int>();
        foreach (var id in templateVersionIds)
        {
            others.UnionWith(await db.Database.SqlQuery<int>($"SELECT TemplateVersionId AS Value FROM rpt.fn_VersionsWithMoreColumns({id})")
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        others.ExceptWith(templateVersionIds);
        return [.. others];
    }

    /// <inheritdoc />
    /// <remarks>As <see cref="GenerateVersionViewsAsync"/>.</remarks>
    public Task GenerateStableViewsAsync(int templateId, int anchorVersionId, CancellationToken ct)
        => RunAsync(anchorVersionId, templateViews: false, stableViews: true, stableTemplateId: templateId, onlyIfChanged: true, ct, background: true);

    /// <inheritdoc />
    public Task GenerateAllAsync(bool onlyIfChanged, CancellationToken ct)
        => RunAsync(null, templateViews: true, stableViews: true, stableTemplateId: null, onlyIfChanged, ct);

    /// <inheritdoc />
    public Task GenerateAllAsync(bool onlyIfChanged, Func<bool, Task> stableDone, CancellationToken ct)
        => RunAsync(null, templateViews: true, stableViews: true, stableTemplateId: null, onlyIfChanged, ct, stableDone: stableDone);

    /// <summary>
    /// ✎ P-4b P3: стеля команди прогону по ВСІХ шаблонах, секунди. F13 на великому бекапі: генерація на старті впала на
    /// 300 с; тепер вона — у фоновій задачі (<see cref="ReportViewsTarget.All"/>) і нікого не тримає, тож стеля довга.
    /// </summary>
    public const int AllTemplatesTimeoutSeconds = 1800;

    /// <summary>
    /// ✎ P-4b P3: стеля команд генерації. Усі шаблони (<paramref name="templateVersionId"/> = <c>null</c>) — не менше
    /// <see cref="AllTemplatesTimeoutSeconds"/>; одна версія з маршрутизацією місяців — <see cref="RoutedGenerationTimeoutSeconds"/>;
    /// інакше — таймаут контексту без змін.
    /// </summary>
    /// <param name="templateVersionId">Версія або <c>null</c> — усі.</param>
    /// <param name="anyRouting">Чи увімкнено маршрутизацію місяців.</param>
    /// <param name="current">Поточний таймаут контексту (<c>null</c> — типовий провайдера).</param>
    /// <returns>Таймаут для команд; <c>null</c> — не змінювати.</returns>
    public static int? CommandTimeoutFor(int? templateVersionId, bool anyRouting, int? current)
        => templateVersionId is null
            ? Math.Max(current ?? 0, AllTemplatesTimeoutSeconds)
            : anyRouting ? RoutedGenerationTimeoutSeconds : current;

    /// <summary>Спільний прогін: <c>_vN</c> і/або стабільні вʼюхи, з фіксацією збою/успіху для картки <c>reportviews</c>.</summary>
    /// <param name="templateVersionId">Версія (для стабільних — опорна версія шаблону) або <c>null</c> — усі.</param>
    /// <param name="templateViews">Чи кликати <c>rpt.usp_GenerateTemplateViews</c>.</param>
    /// <param name="stableViews">Чи кликати <c>rpt.usp_GenerateStableViews</c>.</param>
    /// <param name="stableTemplateId">Не <c>null</c> — виклик ЛИШЕ стабільних вʼюх цього шаблону (окремий ключ збою).</param>
    /// <param name="onlyIfChanged">AN-155d.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="background">A step of the job: the time limit is the one of the run over all templates.</param>
    /// <param name="stableDone">Not <c>null</c> - the stable views go first, then this, then the views of the versions (F336).</param>
    private async Task RunAsync(
        int? templateVersionId, bool templateViews, bool stableViews, int? stableTemplateId, bool onlyIfChanged, CancellationToken ct,
        bool background = false, Func<bool, Task>? stableDone = null)
    {
        // ✎ Q-17 (QA3 D5): холодна генерація З прапором (~600 в'юх з приєднаннями власників) на живій базі може тривати
        // понад 60 с (41 с у тихій системі, 60 с — стеля команди за конкуренції) → SqlException, `reportviews` = Degraded.
        // Тому з прапором команда отримує окрему стелю; прапор вимкнено — таймаут контексту НЕ змінюється (поведінка як була).
        // Контекст scoped і може жити далі (публікація версії), тож попереднє значення повертається.
        // ✎ D-474: у процедуру йде лише спадковий прапор «усі версії»; версії з розкладкою YearWithMonthColumns
        // процедура впізнає сама (cfg.TemplateVersion.Layout). Стеля команди — за будь-якої маршрутизації.
        // ✎ P-4b P3: прогін по всіх шаблонах — стеля AllTemplatesTimeoutSeconds (CommandTimeoutFor).
        var routed = monthRouter is { AllVersions: true };
        var anyRouting = monthRouter is { Enabled: true };
        var previousTimeout = db.Database.GetCommandTimeout();
        var timeout = CommandTimeoutFor(background ? null : templateVersionId, anyRouting, previousTimeout);
        var changeTimeout = timeout != previousTimeout;
        if (changeTimeout)
        {
            db.Database.SetCommandTimeout(timeout);
        }

        try
        {
            // ✎ RPT-STABLE: спершу _vN (без змін), потім стабільні вʼюхи без версії. Збій першого не відміняє другого
            // (одна задовга таблиця не лишає без вʼюх решту), але перша помилка кидається викликачу.
            SqlException? first = null;
            (int Code, string Reason)? blocked = null;
            if (templateViews && stableDone is null)
            {
                await VersionedAsync().ConfigureAwait(false);
            }

            if (stableViews)
            {
                try
                {
                    var (skipped, blockedRow) =
                        await GenerateStableAsync(templateVersionId, routed, onlyIfChanged, ct).ConfigureAwait(false);
                    blocked = blockedRow;
                    if (logger is not null && onlyIfChanged && !background)
                    {
                        LogStartupViews(logger, skipped ? "пропущено: входи не змінилися" : "перегенеровано");
                    }
                }
                catch (SqlException ex)
                {
                    first ??= ex;
                }
            }

            // The stable views read nothing of a single version: they are made from cfg.*, and the names of the others are worked out, not looked up.
            if (stableDone is not null)
            {
                await stableDone(blocked is null && first?.Number is null or NameClashError or CannotMakeError).ConfigureAwait(false);
                await VersionedAsync().ConfigureAwait(false);
            }

            async Task VersionedAsync()
            {
                try
                {
                    await GenerateVersionedAsync(templateVersionId, routed, onlyIfChanged, background, ct).ConfigureAwait(false);
                }
                catch (SqlException ex)
                {
                    first ??= ex;
                }
            }

            if (first is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }

            if (blocked is { } left)
            {
                // ✎ PSS-10: прогін «усі шаблони» без помилки, але з рядком Blocked (DDL шаблону не дочекався Sch-M за
                // читачами, шаблон лишився старим). Той самий наслідок, що й 50424 нижче: збій на картці й відкладення.
                Report(new ReportViewFailure(templateVersionId, left.Code, WithoutDetail(left.Reason), stableTemplateId));
                throw Deferred(WithoutDetail(left.Reason));
            }
        }
        catch (SqlException ex)
        {
            // ⚠ Збій фіксується для /health/ready (картка `reportviews`) і кидається
            // далі: вирішує викликач — публікація й старт глушать його (найкраще
            // зусилля), тести й DBA бачать помилку.
            // ⛔ SEC (TIER2): та сама кореляція — у тексті для /health/ready і в рядку журналу
            // з повним винятком, інакше оператор не зв'яже одне з другим.
            // ⚠ Усередині HTTP-запиту (публікація версії) беремо ТОЙ САМИЙ id, що в заголовку
            // X-Correlation-Id і в scope логу (CorrelationIdMiddleware), а не TraceId з Activity:
            // інакше текст /health/ready називав би один id, а журнал із заголовком — інший.
            // Поза запитом (старт) accessor дає null — тоді власний id.
            var correlationId = correlation?.CorrelationId ?? SafeErrorText.NewCorrelationId();
            if (logger is not null)
            {
                LogGenerationFailed(logger, templateVersionId, ex.Number, correlationId, ex);
            }

            Report(new ReportViewFailure(templateVersionId, ex.Number, SafeMessage(ex, correlationId), stableTemplateId));

            // ✎ PSS-10: 50424 — DDL вʼюхи не дочекався Sch-M за довгими читачами (SSRS) і відступив, щоб не тримати
            // чергу нових читачів. Це не провал, а «пізніше»: задача (ReportViewsJob) відкладається й повторюється
            // (JobWorker, стеля відкладень JobDeferral). Поза задачею (публікація) виняток так само глушиться викликачем.
            // The same for 50423: another writer has the template.
            if (ex.Number is BlockedError or BusyError)
            {
                throw Deferred(WithoutDetail(ex.Message));
            }

            throw;
        }
        finally
        {
            if (changeTimeout)
            {
                db.Database.SetCommandTimeout(previousTimeout);
            }
        }

        if (stableTemplateId is { } templateId)
        {
            status?.StableSucceeded(templateId);
        }
        else
        {
            status?.Succeeded(templateVersionId);
        }
    }

    /// <summary>
    /// ✎ PSS-10: номер повторюваного збою процедур вʼюх — DDL не дочекався Sch-M за читачами за <c>@DdlLockTimeoutMs</c>
    /// (<c>05-rpt-views.sql</c>); у прогоні «усі шаблони» — рядок <see cref="BlockedAction"/>.
    /// </summary>
    public const int BlockedError = 50424;

    /// <summary>Two views would have one name; the other views are made.</summary>
    private const int NameClashError = 50409;

    /// <summary>A table that cannot be made into a view; the others are made.</summary>
    private const int CannotMakeError = 50422;

    /// <summary>✎ PSS-10: дія в результаті <c>rpt.usp_GenerateStableViews</c> для шаблону, чиї вʼюхи лишилися старими.</summary>
    public const string BlockedAction = "Blocked";

    /// <summary>The row of the run over all templates that names a fault of another template while something waits.</summary>
    private const string FailedAction = "Failed";

    /// <summary>Another writer makes the views of the template now; in the run over all templates it is the row <see cref="BusyAction"/>.</summary>
    public const int BusyError = 50423;

    /// <summary>The row of a template the run over all left out, because another writer had it.</summary>
    public const string BusyAction = "Busy";

    /// <summary>How long a run waits for another writer of the same template, seconds; then it is repeated later (<see cref="BlockedRetryDelay"/>).</summary>
    internal int LockWaitSeconds { get; init; } = 60;

    /// <summary>
    /// ✎ PSS-10 (рев'ю M3): бюджет очікування DDL усього виклику <c>rpt.usp_GenerateTemplateViews</c> — половина стелі
    /// команди (без стелі контексту — типові 30 с SqlClient), друга половина — генерації.
    /// </summary>
    /// <param name="commandTimeoutSeconds">Стеля команди, с; <c>null</c> — типова SqlClient (30 с).</param>
    /// <returns>Мілісекунди (не менше 1 000).</returns>
    internal static int DdlBudgetFor(int? commandTimeoutSeconds)
        => Math.Max(1_000, (commandTimeoutSeconds is > 0 ? commandTimeoutSeconds.Value : 30) * 500);

    /// <summary>✎ PSS-10: через скільки повторити задачу вʼюх, коли DDL відступив перед читачами.</summary>
    public static readonly TimeSpan BlockedRetryDelay = TimeSpan.FromMinutes(2);

    /// <summary>Ресурс у конверті вичерпаної стелі відкладень.</summary>
    private const string BlockedResource = "rpt.views";

    /// <summary>Two runs at once are usual after an update: a template another run has is waited for, it has not failed.</summary>
    private void Report(ReportViewFailure failure)
    {
        if (failure.Code == BusyError)
        {
            status?.Waiting(failure);
        }
        else
        {
            status?.Failed(failure);
        }
    }

    private static Infrastructure.Jobs.JobDeferredException Deferred(string reason)
        => new(BlockedRetryDelay, "Report views were not regenerated, readers or another writer held them; retrying later. " + reason, BlockedResource);

    /// <summary>
    /// The views of the versions (<c>rpt.usp_GenerateTemplateViews</c>); what they had to leave out goes to the log. A plain command, as for the stable
    /// views: a query of the context is repeated by its strategy, and a failure that lasts would come as "the attempts ran out" and not as the error
    /// of the server, which is what the card and the log tell. The job is repeated anyway.
    /// </summary>
    private async Task GenerateVersionedAsync(int? templateVersionId, bool routed, bool onlyIfChanged, bool background, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            await OpenAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId, @MonthRouting, @OnlyIfChanged, @DdlTotalBudgetMs = @DdlTotalBudgetMs";
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.Parameters.Add(new SqlParameter("@TemplateVersionId", System.Data.SqlDbType.Int)
            {
                Value = (object?)templateVersionId ?? DBNull.Value,
            });
            command.Parameters.Add(new SqlParameter("@MonthRouting", System.Data.SqlDbType.Bit) { Value = routed });
            command.Parameters.Add(new SqlParameter("@OnlyIfChanged", System.Data.SqlDbType.Bit) { Value = onlyIfChanged });
            // ✎ PSS-10 (рев'ю M3): бюджет очікування DDL — половина стелі команди, щоб 50424 встиг раніше за -2.
            command.Parameters.Add(new SqlParameter("@DdlTotalBudgetMs", System.Data.SqlDbType.Int)
            {
                // One version: a longer limit is time for the work, not for the readers in the way.
                Value = DdlBudgetFor(templateVersionId is null || !background ? db.Database.GetCommandTimeout() : RoutedGenerationTimeoutSeconds),
            });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // TableDefId, ViewName, Action, Warning
                if (logger is not null && !reader.IsDBNull(3))
                {
                    LogVersionViewWarning(logger, reader.GetString(1), reader.GetString(3));
                }
            }

            // The procedure gives its rows first and then the error: a table that fails does not hide what the others left out.
            _ = await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (wasClosed)
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens the connection of the context; when the attempts ran out, the error is the one of the server.</summary>
    private async Task OpenAsync(CancellationToken ct)
    {
        try
        {
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        }
        catch (RetryLimitExceededException ex) when (ex.InnerException is SqlException cause)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
        }
    }

    /// <summary>
    /// ✎ RPT-STABLE: <c>rpt.usp_GenerateStableViews</c> — вʼюхи без версії (шаблон, аркуш, таблиця) по всіх опублікованих версіях.
    /// Попередження процедури (конфлікт типу колонки між версіями → nvarchar) пишуться в журнал.
    /// </summary>
    /// <returns>
    /// Чи пропущено генерацію (AN-155d) і причина першого рядка <see cref="BlockedAction"/> (PSS-10) або <see cref="BusyAction"/>, якщо такий був.
    /// </returns>
    private async Task<(bool Skipped, (int Code, string Reason)? Blocked)> GenerateStableAsync(
        int? templateVersionId, bool routed, bool onlyIfChanged, CancellationToken ct)
    {
        // perf-report-views-job-blocks-recalc: skipping is per template now - "skipped" only when EVERYTHING was skipped (no other row).
        bool sawSkipped = false, sawOther = false;
        (int Code, string Reason)? blocked = null;
        string? failed = null;
        var connection = db.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            await OpenAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            // ⛔ AN-155d (знахідка Аудиту-2 на живому стенді): параметр @OnlyIfChanged мусить бути в ТЕКСТІ виклику - доданий лише
            // в Parameters, він мовчки ігнорувався, і стабільні вʼюхи перегенеровувались на кожному старті.
            command.CommandText = "EXEC rpt.usp_GenerateStableViews @TemplateVersionId, @MonthRouting, @OnlyIfChanged, @LockTimeoutMs";
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
            // ⛔ B126: очікування замка шаблону й генерація ділять ОДНУ стелю команди - процедурі половина стелі на замок, інакше
            // клієнтський таймаут (без причини) замість названої 50423. Без версії / стеля 0 (без межі) - типове процедури.
            command.Parameters.Add(new SqlParameter("@LockTimeoutMs", System.Data.SqlDbType.Int)
            {
                Value = LockTimeoutFor(templateVersionId, command.CommandTimeout) is { } wait ? Math.Min(wait, LockWaitSeconds * 1000) : DBNull.Value,
            });
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.Parameters.Add(new SqlParameter("@TemplateVersionId", System.Data.SqlDbType.Int)
            {
                Value = (object?)templateVersionId ?? DBNull.Value,
            });
            command.Parameters.Add(new SqlParameter("@MonthRouting", System.Data.SqlDbType.Bit) { Value = routed });
            command.Parameters.Add(new SqlParameter("@OnlyIfChanged", System.Data.SqlDbType.Bit) { Value = onlyIfChanged });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), "Skipped", StringComparison.Ordinal))
                {
                    sawSkipped = true;
                }
                else
                {
                    sawOther = true;
                }

                // A template that was left out isn't done, whoever was in the way.
                var busy = string.Equals(reader.GetString(1), BusyAction, StringComparison.Ordinal);
                if (busy || string.Equals(reader.GetString(1), BlockedAction, StringComparison.Ordinal))
                {
                    blocked ??= (busy ? BusyError : BlockedError, reader.IsDBNull(2) ? $"rpt.{reader.GetString(0)}*" : reader.GetString(2));
                    continue;
                }

                if (string.Equals(reader.GetString(1), FailedAction, StringComparison.Ordinal) && !reader.IsDBNull(2))
                {
                    failed ??= WithoutDetail(reader.GetString(2));
                }

                TellNames(reader.GetString(0), reader.IsDBNull(2) ? null : reader.GetString(2));
                if (string.Equals(reader.GetString(1), "Skipped", StringComparison.Ordinal))
                {
                    continue;   // said again for the card only: the log had it when the view was made
                }

                status?.RowWidth(reader.GetString(0), TooWide(reader.IsDBNull(2) ? null : reader.GetString(2)));

                if (!reader.IsDBNull(2) && logger is not null)
                {
                    LogStableWarning(logger, reader.GetString(0), reader.GetString(2));
                }
            }

            // The procedure gives its rows first and then the error (a table that cannot be made, a name taken twice, or readers in the way).
            _ = await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (wasClosed)
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }

        // Nobody would hear of it until the readers let go: the error itself comes only when nothing waits any more.
        if (blocked is { } waits && failed is not null)
        {
            blocked = (waits.Code, WithoutDetail(waits.Reason) + " Another template could not be made: " + failed);
        }

        return (sawSkipped && !sawOther, blocked);
    }

    /// <summary>Tells the card which views have no room for names; the one row of a run that found nothing to do holds all of them as JSON.</summary>
    private void TellNames(string view, string? warning)
    {
        if (view.Length > 0)
        {
            status?.NamesLeftOut(view, NamesLeftOut(warning));
        }
        else if (warning is not null)
        {
            using var views = System.Text.Json.JsonDocument.Parse(warning);
            foreach (var one in views.RootElement.EnumerateArray())
            {
                status?.NamesLeftOut(one.GetProperty("v").GetString()!, NamesLeftOut(one.GetProperty("w").GetString()));
            }
        }
    }

    /// <summary>How many names the warning of the procedure says were left out; 0 - none.</summary>
    /// <param name="warning">Text of the column <c>Warning</c>.</param>
    /// <returns>The count.</returns>
    internal static int NamesLeftOut(string? warning)
        => warning is not null && LeftOutCount().Match(warning) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    [GeneratedRegex("(?:^|; )([0-9]+) names of links, sheets or rows left out", RegexOptions.CultureInvariant)]
    private static partial Regex LeftOutCount();

    /// <summary>How <c>rpt.usp_GenerateStableViews</c> begins the warning of a row that does not fit.</summary>
    private const string TooWidePrefix = "row too wide: ";

    /// <summary>The table and the bytes out of the warning of the procedure; <c>null</c> - it says nothing about the width.</summary>
    /// <param name="warning">Text of the column <c>Warning</c>.</param>
    /// <returns>The remark or <c>null</c>.</returns>
    internal static string? TooWide(string? warning)
        => warning is null || !warning.StartsWith(TooWidePrefix, StringComparison.Ordinal)
            ? null
            : SaidBeside().Split(warning[TooWidePrefix.Length..], 2)[0];

    /// <summary>Where the procedure goes on to something else about the same view: columns of several types, or names it had no room for.</summary>
    [GeneratedRegex("; (?:type conflict across versions|[0-9]+ names of links, sheets or rows left out)", RegexOptions.CultureInvariant)]
    private static partial Regex SaidBeside();

    /// <summary>
    /// ✎ B126: очікування замка шаблону (<c>@LockTimeoutMs</c>) для виклику з версією — половина стелі команди (друга половина —
    /// генерації); без версії або без стелі (0) — <c>null</c> (типове значення процедури).
    /// </summary>
    /// <param name="templateVersionId">Версія; <c>null</c> — прогін по всіх шаблонах.</param>
    /// <param name="commandTimeoutSeconds">Стеля команди, с.</param>
    /// <returns>Мілісекунди очікування або <c>null</c>.</returns>
    internal static int? LockTimeoutFor(int? templateVersionId, int commandTimeoutSeconds)
        => templateVersionId is null || commandTimeoutSeconds <= 0 ? null : commandTimeoutSeconds * 500;

    [LoggerMessage(Level = LogLevel.Information, Message = "ReportViewGenerator: rpt.v_* views at startup - {Outcome}.")]
    private static partial void LogStartupViews(ILogger logger, string outcome);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewGenerator: стабільна вʼюха rpt.{ViewName}: {Warning}.")]
    private static partial void LogStableWarning(ILogger logger, string viewName, string warning);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewGenerator: the view {ViewName} is made, but not all fitted: {Warning}.")]
    private static partial void LogVersionViewWarning(ILogger logger, string viewName, string warning);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ReportViewGenerator: генерація в'юх (версія {TemplateVersionId}) не вдалася, помилка SQL Server {ErrorNumber}; кореляція {CorrelationId}.")]
    private static partial void LogGenerationFailed(
        ILogger logger, int? templateVersionId, int errorNumber, string correlationId, Exception exception);

    /// <summary>Перший номер користувацьких повідомлень SQL Server (<c>RAISERROR</c>/<c>THROW</c>).</summary>
    private const int FirstUserDefinedError = 50_000;

    /// <summary>Текст збою для <c>/health/ready</c>: без тексту системної помилки SQL Server.</summary>
    /// <remarks>
    /// ⛔ SEC (TIER2): <c>SqlException.Message</c> системної помилки (номер &lt; 50000) —
    /// імена об'єктів і значення з запиту, ім'я сервера; у відповідь вони не йдуть
    /// (повний виняток лишається журналу сервера — викликач його кидає/логує). Власні
    /// повідомлення процедури (<c>50422</c>, <c>50409</c>: шаблон, версія, кількість
    /// колонок) пишемо ми самі, вони й призначені адміністратору — лишаються.
    /// </remarks>
    internal static string SafeMessage(SqlException ex, string correlationId)
        => ex.Number >= FirstUserDefinedError
            ? WithoutDetail(ex.Message)
            : $"SQL Server error {ex.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)}; the details are in the server log (correlation {correlationId})."
              + (ex.Number == MissingProcedureError ? MissingProcedureHint
                 : ex.Number == MissingObjectError ? MissingObjectHint : string.Empty);

    /// <summary>What the server said about a view that was not made stands behind this in the text of the procedure: for the log only (SEC TIER2).</summary>
    private const string DetailPrefix = " Detail: ";

    private static string WithoutDetail(string message)
        => message.IndexOf(DetailPrefix, StringComparison.Ordinal) is var at and >= 0 ? message[..at] + " The details are in the server log." : message;

    /// <summary>SQL Server 2812: «Could not find stored procedure».</summary>
    private const int MissingProcedureError = 2812;

    /// <summary>✎ R-1: SQL Server 208 «Invalid object name» — вʼюхи читають таблицю, якої в базі немає (архів <c>arc.*</c>).</summary>
    private const int MissingObjectError = 208;

    /// <summary>✎ R-1: без імен обʼєктів бази (SEC TIER2) — що виконати оператору.</summary>
    private const string MissingObjectHint =
        " A table the report views read is missing from this database (archive tables from 12-archive-tables.sql): "
        + "the Sql scripts of this release were not applied in order. Run deploy-ecr.ps1 with the schema step "
        + "(without -SkipSchema, runbook section 8) and restart the application.";

    /// <summary>
    /// ✎ Upgrade gap (RPT-STABLE): <c>Sql/*.sql</c> reach a customer database only through step 2 of <c>deploy-ecr.ps1</c>
    /// (every script, idempotent, on each deploy/upgrade; never from the application or EF migrations). A database updated
    /// without that step (<c>-SkipSchema</c>, manual EF-only update) lacks the report-view procedures. The application
    /// has no right to create them (D-66: EXECUTE only), so the message tells the operator what to run. No object names (SEC TIER2).
    /// </summary>
    private const string MissingProcedureHint =
        " The report-view procedures are missing from this database: the Sql scripts of this release were not applied. "
        + "Run deploy-ecr.ps1 with the schema step (without -SkipSchema, runbook section 8) and restart the application.";
}