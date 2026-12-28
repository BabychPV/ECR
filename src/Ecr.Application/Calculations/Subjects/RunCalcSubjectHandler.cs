// src/Ecr.Application/Calculations/Subjects/RunCalcSubjectHandler.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// Прогін суб'єкта розрахунку за період (DESIGN-pi-composition-methodology §4.4): прочитати рядки джерела, порахувати
/// методологією без документа, записати результати й зробити прогін актуальним — однією транзакцією запису.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Джерело — <see cref="IExternalTableSource"/> транспорту суб'єкта; межі періоду — параметри <c>@PeriodStart</c>
/// (перший день, включно) і <c>@PeriodEnd</c> (перший день наступного місяця, виключно).</item>
/// <item>⛔ Погоджений період (B69, AC-3) — відмова 409 до читання джерела, і ще раз під блокуванням у
/// <see cref="ICalcSubjectStore.CompleteRunAsync"/>: погодження між читанням і записом теж не дає замінити числа.</item>
/// <item>⛔ project-window (рішення власника 14.12): під новими правилами потоків закрите вікно проєкту-власника місяця —
/// відмова 409 <see cref="CalcSubjectWindowGuard.RunKey"/> ДО створення прогону (<see cref="CalcSubjectWindowGuard"/>). Через
/// цей метод іде КОЖЕН запуск (кнопка, синхронізація потоку, прохід перерахунку), тож обійти заборону немає чим; задача
/// автоматичного запуску таку відмову не вважає збоєм — пропускає місяць (<c>CalcSubjectRunJob</c>).</item>
/// <item>Права тут не перевіряються: їх перевіряє <see cref="CalcSubjectService"/> перед постановкою задачі.</item>
/// </list>
/// </remarks>
public sealed class RunCalcSubjectHandler(
    ICalcSubjectStore store,
    ICalcSubjectEvaluator evaluator,
    IEnumerable<IExternalTableSource> sources,
    IClock clock,
    ICalcSubjectRowSource streamRows,
    ICalcSubjectSyncStore streamLinks)
{
    /// <summary>Стеля рядків джерела за період; більше — відмова (знімок неповний).</summary>
    public const int MaxSourceRows = 200_000;

    /// <summary>Ключ запиту в каналі налаштувань: <c>Sql:CalcSubject:{Code}</c> (без нього — текст суб'єкта).</summary>
    public const string QueryKeyPrefix = "Sql:CalcSubject:";

    /// <summary>Ключ: період погоджено.</summary>
    public const string PeriodApprovedKey = "err.ECR-CALC-0409.calcSubjectPeriodApproved";

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): ключ — місяць без проєкту-власника (або власник — чернетка) під новими правилами
    /// потоків: не рахується й не погоджується.
    /// </summary>
    public const string PeriodWithoutProjectKey = "err.ECR-CALC-0409.calcSubjectPeriodWithoutProject";

    /// <summary>✎ calc-pi-2b (AC-L): ключ — довідковий потік не рахується.</summary>
    public const string ReferenceKey = "err.ECR-CALC-0409.calcSubjectReference";

    /// <summary>Ключ: суб'єкт вимкнено.</summary>
    public const string InactiveKey = "err.ECR-CALC-0409.calcSubjectInactive";

    /// <summary>Ключ: суб'єкта немає.</summary>
    public const string NotFoundKey = "err.ECR-CALC-0404.calcSubject";

    /// <summary>Ключ: ключ періоду не місяць РРРРММ.</summary>
    public const string PeriodKeyInvalidKey = "err.ECR-CALC-0422.calcSubjectPeriodKey";

    /// <summary>Ключ: у результаті запиту немає колонки ключа чи дати.</summary>
    public const string SourceColumnKey = "err.ECR-CALC-0422.calcSubjectSourceColumn";

    /// <summary>Ключ: рядки джерела є, а результату не дав жоден (усі відхилено чи без версії).</summary>
    public const string NoResultsKey = "err.ECR-CALC-0422.calcSubjectNoResults";

    /// <summary>Скільки відхилених рядків (ключ і причина) пишеться в підсумок прогону й у журнал задачі.</summary>
    public const int MaxReportedRejections = 100;

    /// <summary>✎ fx-calc-subject-followups AC-3: актуальним уже є новіший прогін — результати старішого не записано.</summary>
    public const string NewerRunKey = "err.ECR-CALC-0409.calcSubjectNewerRun";

    /// <summary>✎ project-window (§7.7): на рік періоду не задано проєкт-джерело документів.</summary>
    public const string SourceProjectMissingKey = "err.ECR-CALC-4091.sourceProjectMissing";

    /// <summary>✎ project-window (§7.7): проєкт-джерело документів року в архіві.</summary>
    public const string SourceProjectArchivedKey = "err.ECR-CALC-4091.sourceProjectArchived";

    /// <summary>Ключ: рядків джерела більше за стелю.</summary>
    public const string SourceTruncatedKey = "err.ECR-CALC-0422.calcSubjectSourceTruncated";

    /// <summary>Рахує суб'єкт за період.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — автоматично.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Підсумок прогону.</returns>
    /// <exception cref="NotFoundException">Суб'єкта немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Період погоджено, вікно проєкту-власника місяця закрите (нові правила), суб'єкт вимкнено, неправильний період чи джерело.
    /// </exception>
    public async Task<CalcSubjectRunResult> RunAsync(int subjectId, int periodKey, int? userId, CancellationToken ct)
    {
        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw NotFound(subjectId);
        var bounds = Bounds(periodKey);
        if (!subject.IsActive)
        {
            throw Rule(ErrorCodes.MethodologyConflict, InactiveKey, $"Calculation {subject.Code} is disabled.", subject.Code, periodKey);
        }

        // ✎ calc-pi-2b (AC-L): довідковий потік (без методології й без правил рядка) не рахується — його рядки читають інші
        // методології функцією STREAMVALUE.
        // ✎ debts-1216: той самий предикат, що й синк і перевірка скрипта (RuleMatcher.IsReference).
        var isStream = subject.SourceEntityId is not null;
        if (subject.MethodologyId is null && CalcSubjectSync.RuleMatcher.IsReference(
                isStream ? await streamRows.ReadMethodologyRulesAsync(subject.Id, ct).ConfigureAwait(false) : [],
                subject.MethodologyId, isStream))
        {
            throw Rule(ErrorCodes.MethodologyConflict, ReferenceKey, $"Stream {subject.Code} is a reference stream: it has no methodology and is not calculated.", subject.Code, periodKey);
        }

        await EnsureOpenAsync(subject, periodKey, ct).ConfigureAwait(false);

        // ✎ project-window (етап 4d, §7.5): місяць «без проєкту» під новими правилами потоків не рахується — ні кнопкою, ні
        // задачею, що вже стояла в черзі, коли власник зник. До створення прогону: в історії відмова прогоном не лишається.
        if ((await store.PeriodsWithoutProjectAsync(subjectId, [periodKey], ct).ConfigureAwait(false)).Contains(periodKey))
        {
            throw WithoutProject(subject, periodKey);
        }

        // ✎ project-window (рішення власника 14.12): закрите вікно проєкту-власника місяця під новими правилами — прогону немає
        // (ні рядка прогону, ні читання джерела). Єдине місце заборони для всіх шляхів запуску.
        try
        {
            await CalcSubjectWindowGuard.EnsureRunAllowedAsync(streamLinks, subject, periodKey, clock.UtcNow, ct).ConfigureAwait(false);
        }
        catch (BusinessRuleException refusal) when (isStream && CalcSubjectWindowGuard.IsRunRefusal(refusal))
        {
            // ✎ sync-months-outside-project: the run was queued while the month still had a project (integ-recalc-self-heal: or while its
            // window was open), and queuing took the month off the dirty list. Without a run the change would be forgotten and the
            // earlier numbers would look current.
            await streamLinks.MarkDirtyAsync(subjectId, periodKey, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // ✎ integ-flert-ui (AC-4): штамп складу — ДО читання джерела: правка складу під час прогону лишить період застарілим, і
        // наступний прохід перерахунку (CalcSubjectCompositionSweep) порахує його знову, а не навпаки.
        var stamp = (await store.CompositionStampsAsync(subjectId, [periodKey], ct).ConfigureAwait(false))[periodKey];
        var runId = await store.StartRunAsync(subjectId, periodKey, userId, clock.UtcNow, ct).ConfigureAwait(false);
        await store.RecordAttemptStampAsync(runId, stamp, ct).ConfigureAwait(false);
        string? summary = null;
        IReadOnlyList<CalcSubjectRejection> rejections = [];
        try
        {
            // ✎ project-window (§7.7): проєкт документів-джерел — за роком періоду; немає запису чи проєкт в архіві —
            // відмова з поясненням (прогін Failed, чинні числа періоду лишаються), а не мовчазні порожні входи.
            var sourceProjectId = await SourceProjectAsync(subject, periodKey, ct).ConfigureAwait(false);
            IReadOnlyList<CalcSubjectRow> rows;
            CalcSubjectEvaluation evaluation;
            if (subject.SourceEntityId is null)
            {
                var table = await ReadSourceAsync(subject, bounds, ct).ConfigureAwait(false);
                rows = RowsOf(subject, table, periodKey);
                evaluation = await evaluator
                    .EvaluateAsync(new CalcSubjectEvaluationRequest(subject.MethodologyId!.Value, periodKey, bounds, sourceProjectId, rows), ct)
                    .ConfigureAwait(false);
            }
            else
            {
                (rows, evaluation) = await EvaluateStreamAsync(subject, periodKey, bounds, sourceProjectId, ct).ConfigureAwait(false);
            }

            var resultRows = evaluation.Outputs.Sum(o => o.Values.Count);
            rejections = evaluation.Rejections;
            summary = Summary(rows.Count, resultRows, evaluation, null);

            // ✎ integ-flert-methodologies: рядки є, а результату не дав жоден (усі відхилено чи без версії) — прогін Failed і
            // НЕ заміняє попередній актуальний: порожній прогін не може стерти чинні числа періоду.
            if (rows.Count > 0 && resultRows == 0)
            {
                throw NoResults(subject, periodKey, rows.Count, evaluation);
            }

            // ✎ fx-calc-subject-followups AC-8: частково відхилений прогін заміщує попередній результат періоду — не мовчки:
            // попередження з кількістю відхилених — у підсумку прогону й у журналі задачі.
            var warning = evaluation.RowsRejected > 0
                          && await store.FindPeriodAsync(subjectId, periodKey, ct).ConfigureAwait(false) is { LastRunId: { } previousRun } previous
                ? ReplacementWarning(rows.Count, evaluation.RowsRejected, previousRun, previous.ResultRows)
                : null;
            summary = Summary(rows.Count, resultRows, evaluation, warning);

            var outcome = await store
                .CompleteRunAsync(runId, subjectId, periodKey, evaluation.Outputs, rows.Count, rejections, summary, stamp, clock.UtcNow, ct)
                .ConfigureAwait(false);
            switch (outcome)
            {
                case CalcSubjectCompleteOutcome.PeriodApproved:
                    // Погоджено між перевіркою й записом: нічого не записано, прогін уже Failed.
                    throw Approved(subject, periodKey);
                case CalcSubjectCompleteOutcome.NewerRunCurrent:
                    throw Rule(ErrorCodes.MethodologyConflict, NewerRunKey,
                        $"Period {periodKey} of calculation {subject.Code} was already calculated by a newer run: results of run {runId} were not written.",
                        subject.Code, periodKey);
                case CalcSubjectCompleteOutcome.WindowClosed:
                    // The window closed between the guard above and the write: nothing was written, the run is already Failed. The
                    // month goes back on the list for the same reason as above.
                    if (isStream)
                    {
                        await streamLinks.MarkDirtyAsync(subjectId, periodKey, CancellationToken.None).ConfigureAwait(false);
                    }

                    throw await CalcSubjectWindowGuard.ResultsRefusedAsync(streamLinks, subject, periodKey, runId, ct).ConfigureAwait(false);
            }

            return new CalcSubjectRunResult(
                runId,
                rows.Count,
                resultRows,
                evaluation.RowsWithoutVersion,
                evaluation.RowsWithErrors)
            {
                RowsRejected = evaluation.RowsRejected,
                Rejections = [.. evaluation.Rejections.Take(MaxReportedRejections)],
                Warning = warning,
            };
        }
        catch (Exception ex)
        {
            // ✎ fx-calc-subject-followups AC-2: будь-яка відмова (і 0409 з рушія чи сховища) — прогін Failed, а не вічний Running.
            // Прогін, який сховище вже завершило (погоджено / новіший актуальний), FailRunAsync не чіпає.
            // ✎ sync-months-outside-project (AC-D): a known cause goes to the summary as a code - the screen names it, not the text.
            if (CalcSubjectRunFailure.Of(ex) is { } failure)
            {
                summary = CalcSubjectRunFailure.WithCode(summary, failure);
            }

            await store.FailRunAsync(runId, Trim(ex.Message), rejections, summary, clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// ✎ integ-calc-pi-1 (AC-5): потік рахується зі збережених рядків (<c>calc.CalcSubjectSourceRow</c>), без звернення до
    /// джерела; методологія рядка — за правилами потоку (перше, що збіглося), рядки однієї методології — одним викликом
    /// рушія. Рядок без методології — відхилений з причиною, як рядок, відхилений скриптом.
    /// </summary>
    private async Task<(IReadOnlyList<CalcSubjectRow> Rows, CalcSubjectEvaluation Evaluation)> EvaluateStreamAsync(
        CalcSubjectInfo subject, int periodKey, PeriodBounds bounds, int? sourceProjectId, CancellationToken ct)
    {
        var stored = await streamRows.ReadRowsAsync(subject.Id, periodKey, ct).ConfigureAwait(false);
        var rules = await streamRows.ReadMethodologyRulesAsync(subject.Id, ct).ConfigureAwait(false);
        var rows = new List<CalcSubjectRow>(stored.Count);
        var groups = new Dictionary<int, List<int>>();
        var rejections = new List<CalcSubjectRejection>();
        for (var i = 0; i < stored.Count; i++)
        {
            var values = CalcSubjectSync.CalcSubjectValues.FromJson(stored[i].ValuesJson);
            var date = stored[i].RowDate is { } d ? DateOnly.FromDateTime(d) : (DateOnly?)null;
            rows.Add(new CalcSubjectRow(stored[i].RowKey, date, [.. values.Select(v => Argument(v.Key, v.Value))]));
            var methodology = CalcSubjectSync.RuleMatcher.RunMethodologyFor(rules, CalcSubjectSync.RowUnpacker.Lookup(values), subject.MethodologyId, isStream: true);
            if (methodology is null)
            {
                rejections.Add(new CalcSubjectRejection(stored[i].RowKey, NoMethodologyReason, i + 1));
                continue;
            }

            if (!groups.TryGetValue(methodology.Value, out var group))
            {
                groups[methodology.Value] = group = [];
            }

            group.Add(i);
        }

        var outputs = new List<CalculationOutput>();
        var withoutVersion = 0;
        var withErrors = 0;
        var compositions = new List<CalcSubjectComposition>();
        foreach (var (methodologyId, indexes) in groups.OrderBy(g => g.Key))
        {
            var groupRows = indexes.Select(i => rows[i]).ToList();
            var evaluation = await evaluator
                .EvaluateAsync(new CalcSubjectEvaluationRequest(methodologyId, periodKey, bounds, sourceProjectId, groupRows), ct)
                .ConfigureAwait(false);
            outputs.AddRange(evaluation.Outputs);
            withoutVersion += evaluation.RowsWithoutVersion;
            withErrors += evaluation.RowsWithErrors;
            compositions.AddRange(evaluation.Compositions);
            rejections.AddRange(evaluation.Rejections.Select(r => r.RowNumber is > 0 and var n && n <= indexes.Count
                ? r with { RowNumber = indexes[n - 1] + 1 }
                : r));
        }

        return (rows, new CalcSubjectEvaluation(outputs, withoutVersion, withErrors)
        {
            Rejections = [.. rejections.OrderBy(r => r.RowNumber)],
            Compositions = [.. compositions.DistinctBy(c => c.CaseEntryId)],
        });
    }

    /// <summary>Причина відхилення: жодне правило методології потоку не збіглося.</summary>
    public const string NoMethodologyReason = "no methodology rule of the stream matched the row";

    /// <summary>Межі місяця РРРРММ: перший і останній день (включно).</summary>
    /// <param name="periodKey">Період.</param>
    /// <exception cref="BusinessRuleException">Не місяць.</exception>
    public static PeriodBounds Bounds(int periodKey)
    {
        var year = periodKey / 100;
        var month = periodKey % 100;
        if (year is < 2000 or > 2100 || month is < 1 or > 12)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Період {periodKey} не є місяцем РРРРММ.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = PeriodKeyInvalidKey,
                    ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                });
        }

        var start = new DateOnly(year, month, 1);
        return new PeriodBounds(start, start.AddMonths(1).AddDays(-1));
    }

    /// <summary>Відмова «період погоджено».</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    public static BusinessRuleException Approved(CalcSubjectInfo subject, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return Rule(
            ErrorCodes.MethodologyConflict,
            PeriodApprovedKey,
            $"Період {periodKey} розрахунку {subject.Code} погоджено: результати незмінні.",
            subject.Code,
            periodKey);
    }

    /// <summary>✎ project-window (етап 4d, §7.5): відмова «місяць без проєкту» — прогін і погодження.</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    public static BusinessRuleException WithoutProject(CalcSubjectInfo subject, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return Rule(
            ErrorCodes.MethodologyConflict,
            PeriodWithoutProjectKey,
            $"Місяць {periodKey} розрахунку {subject.Code} не належить жодному активному проєкту: рядки збережено, але вони не рахуються й не погоджуються.",
            subject.Code,
            periodKey);
    }

    /// <summary>Відмова «суб'єкта немає».</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    public static NotFoundException NotFound(int subjectId)
        => new(
            ErrorCodes.MethodologyVersionNotFound,
            $"Розрахунку {subjectId} не існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = NotFoundKey,
                ["calcSubjectId"] = subjectId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// ✎ project-window (етап 4, §7.7; рішення 15-A): проєкт документів-джерел суб'єкта на рік періоду
    /// (<c>calc.CalcSubjectSourceProject</c>); <c>null</c> — методології документів не читають.
    /// </summary>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-4091</c>: запису на рік немає або проєкт року в архіві.</exception>
    private async Task<int?> SourceProjectAsync(CalcSubjectInfo subject, int periodKey, CancellationToken ct)
    {
        var year = periodKey / 100;
        var choice = await store.SourceProjectAsync(subject.Id, year, ct).ConfigureAwait(false);
        return choice.State switch
        {
            CalcSubjectSourceState.Missing => throw SourceProject(
                SourceProjectMissingKey,
                $"Розрахунок {subject.Code} за {periodKey}: на {year} рік не задано проєкт-джерело документів — запуск неможливий.",
                subject.Code, periodKey, null),
            CalcSubjectSourceState.Archived => throw SourceProject(
                SourceProjectArchivedKey,
                $"Розрахунок {subject.Code} за {periodKey}: проєкт-джерело документів {choice.ProjectCode} на {year} рік в архіві — запуск неможливий.",
                subject.Code, periodKey, choice.ProjectCode),
            _ => choice.ProjectId,
        };
    }

    private static BusinessRuleException SourceProject(string key, string message, string subjectCode, int periodKey, string? projectCode)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = key,
            ["code"] = subjectCode,
            ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
            ["year"] = (periodKey / 100).ToString(CultureInfo.InvariantCulture),
        };
        if (projectCode is not null)
        {
            details["projectCode"] = projectCode;
        }

        return new BusinessRuleException(ErrorCodes.CalcSubjectSourceProject, message, details);
    }

    private async Task EnsureOpenAsync(CalcSubjectInfo subject, int periodKey, CancellationToken ct)
    {
        var period = await store.FindPeriodAsync(subject.Id, periodKey, ct).ConfigureAwait(false);
        if (period?.Status == Domain.Entities.Calculations.CalcSubjectPeriodStatus.Approved)
        {
            throw Approved(subject, periodKey);
        }
    }

    private async Task<ExternalTable> ReadSourceAsync(CalcSubjectInfo subject, PeriodBounds bounds, CancellationToken ct)
    {
        var adapter = sources.FirstOrDefault(s => s.Transport == subject.Transport)
            ?? throw new BusinessRuleException(
                ErrorCodes.SourceUnavailable,
                $"Немає адаптера транспорту {subject.Transport} для джерела {subject.DataSourceCode}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0503.queryNotConfigured",
                    ["dataSource"] = subject.DataSourceCode,
                    ["settingKey"] = QueryKeyPrefix + subject.Code,
                });

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["PeriodStart"] = bounds.PeriodStart,
            ["PeriodEnd"] = bounds.PeriodEnd.AddDays(1),
        };

        var table = await adapter
            .ReadTableAsync(subject.DataSourceId, QueryKeyPrefix + subject.Code, subject.SourceQuery, parameters, MaxSourceRows, ct)
            .ConfigureAwait(false);
        if (table.Truncated)
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Джерело розрахунку {subject.Code} повернуло більше {MaxSourceRows} рядків за період: знімок неповний.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceTruncatedKey,
                    ["code"] = subject.Code,
                    ["max"] = MaxSourceRows.ToString(CultureInfo.InvariantCulture),
                });
        }

        return table;
    }

    /// <summary>Рядки джерела → рядки розрахунку: ключ, дата, аргументи (усі колонки).</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="table">Результат запиту.</param>
    /// <param name="periodKey">Період (для тексту відмови).</param>
    /// <exception cref="BusinessRuleException">Немає колонки ключа чи дати.</exception>
    public static IReadOnlyList<CalcSubjectRow> RowsOf(CalcSubjectInfo subject, ExternalTable table, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(table);

        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < table.Columns.Count; i++)
        {
            index.TryAdd(table.Columns[i], i);
        }

        var keyIdx = subject.KeyColumns.Select(c => ColumnIndex(subject, index, c, periodKey)).ToArray();
        var dateIdx = subject.DateColumn is { } dateColumn ? ColumnIndex(subject, index, dateColumn, periodKey) : (int?)null;

        var rows = new List<CalcSubjectRow>(table.Rows.Count);
        foreach (var values in table.Rows)
        {
            var key = string.Join(';', keyIdx.Select(i => Text(values[i])));
            var date = dateIdx is { } d ? DateOf(values[d]) : null;
            var arguments = new List<CalculationArgument>(table.Columns.Count);
            for (var i = 0; i < table.Columns.Count; i++)
            {
                arguments.Add(Argument(table.Columns[i], values[i]));
            }

            rows.Add(new CalcSubjectRow(key, date, arguments));
        }

        return rows;
    }

    /// <summary>Значення колонки джерела як аргумент: число, дата або текст.</summary>
    /// <param name="column">Ім'я колонки.</param>
    /// <param name="value">Значення.</param>
    /// <remarks>
    /// ✎ integ-flert-methodologies: дата — лише <c>ValueDate</c>, без тексту, як комірка-дата документа
    /// (<c>CalculationInputBuilder</c>): рушій скриптів дає значення-дату лише аргументу без тексту, і з текстом
    /// <c>registry as of row.&lt;дата&gt;</c> відхиляв КОЖЕН рядок суб'єкта («registry as of date is empty»).
    /// </remarks>
    public static CalculationArgument Argument(string column, object? value) => value switch
    {
        null => new CalculationArgument(column, null, null, null),
        bool b => new CalculationArgument(column, b ? 1m : 0m, null, null),
        decimal m => new CalculationArgument(column, m, null, null),
        double f when double.IsFinite(f) => new CalculationArgument(column, (decimal)f, null, null),
        float f when float.IsFinite(f) => new CalculationArgument(column, (decimal)f, null, null),
        byte or short or int or long or sbyte or ushort or uint or ulong
            => new CalculationArgument(column, Convert.ToDecimal(value, CultureInfo.InvariantCulture), null, null),
        DateTime t => new CalculationArgument(column, null, null, null, ValueDate: t),
        DateTimeOffset o => new CalculationArgument(column, null, null, null, ValueDate: o.DateTime),
        DateOnly d => new CalculationArgument(column, null, null, null, ValueDate: d.ToDateTime(TimeOnly.MinValue)),
        _ => new CalculationArgument(column, null, Text(value), null),
    };

    private static int ColumnIndex(CalcSubjectInfo subject, Dictionary<string, int> index, string column, int periodKey)
        => index.TryGetValue(column, out var i)
            ? i
            : throw new BusinessRuleException(
                ErrorCodes.MethodologyInvalid,
                $"Запит розрахунку {subject.Code} за {periodKey} не повернув колонки {column}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SourceColumnKey,
                    ["code"] = subject.Code,
                    ["column"] = column,
                });

    private static DateOnly? DateOf(object? value) => value switch
    {
        DateTime t => DateOnly.FromDateTime(t),
        DateTimeOffset o => DateOnly.FromDateTime(o.DateTime),
        DateOnly d => d,
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) => DateOnly.FromDateTime(parsed),
        _ => null,
    };

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        DateTime t => t.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string Trim(string message) => message.Length <= 2000 ? message : message[..2000];

    /// <summary>
    /// ✎ integ-flert-methodologies: підсумок прогону в профіль <c>calc.CalculationRun</c>: лічильники й відхилені рядки як
    /// проблеми <c>CategoryRuleRejected</c> (ключ рядка, причина; перші <see cref="MaxReportedRejections"/>).
    /// </summary>
    /// <remarks>
    /// ✎ fx-calc-subject-followups AC-7: відхилені рядки ще й справжні рядки <c>calc.CalculationIssue</c> прогону
    /// (<see cref="ICalcSubjectStore.CompleteRunAsync"/>, <see cref="ICalcSubjectStore.FailRunAsync"/>); тут — підсумок.
    /// </remarks>
    internal static string Summary(int sourceRows, int resultRows, CalcSubjectEvaluation evaluation, string? warning)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            calcSubject = new
            {
                sourceRows,
                resultRows,
                warning,
                rowsWithoutVersion = evaluation.RowsWithoutVersion,
                rowsWithErrors = evaluation.RowsWithErrors,
                rowsRejected = evaluation.RowsRejected,
                issues = evaluation.Rejections.Take(MaxReportedRejections)
                    .Select(r => new { kind = "CategoryRuleRejected", rowKey = r.RowKey, reason = r.Reason }),
                compositions = CalcSubjectCompositions.ToStore(evaluation.Compositions),
            },
        });

    /// <summary>✎ AC-8: попередження «частково відхилений прогін заміщує попередній результат періоду».</summary>
    /// <remarks>
    /// ✎ fx-calc-issues-purge AC-4 (огляд L #1102): попередній результат читається ДО транзакції запису
    /// (<see cref="ICalcSubjectStore.CompleteRunAsync"/> бере блокування періоду пізніше), тож між читанням і записом його може
    /// замінити інший прогін. Тому текст — «may replace … last seen», а не твердження про конкретний прогін.
    /// </remarks>
    internal static string ReplacementWarning(int sourceRows, int rowsRejected, long previousRunId, int previousResults)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"partial run: {rowsRejected} of {sourceRows} rows rejected, may replace previous result of the period "
            + $"(last seen before write: run {previousRunId}, {previousResults} results)");

    private static BusinessRuleException NoResults(CalcSubjectInfo subject, int periodKey, int sourceRows, CalcSubjectEvaluation evaluation)
    {
        var first = evaluation.Rejections.Count > 0 ? evaluation.Rejections[0] : null;
        var counts = string.Create(
            CultureInfo.InvariantCulture,
            $"Розрахунок {subject.Code} за {periodKey}: жоден із {sourceRows} рядків не дав результату "
            + $"(відхилено {evaluation.RowsRejected}, без версії {evaluation.RowsWithoutVersion}");
        return new BusinessRuleException(
            ErrorCodes.MethodologyInvalid,
            counts + (first is null ? ")" : $"; перший: {first.RowKey} — {first.Reason})")
            + "; попередні результати періоду лишаються чинними.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = NoResultsKey,
                ["code"] = subject.Code,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
                ["sourceRows"] = sourceRows.ToString(CultureInfo.InvariantCulture),
                ["rowsRejected"] = evaluation.RowsRejected.ToString(CultureInfo.InvariantCulture),
                ["rowsWithoutVersion"] = evaluation.RowsWithoutVersion.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static BusinessRuleException Rule(string code, string key, string message, string subjectCode, int periodKey)
        => new(
            code,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["code"] = subjectCode,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
            });
}

/// <summary>Підсумок прогону суб'єкта.</summary>
/// <param name="RunId">Прогін.</param>
/// <param name="SourceRows">Рядків джерела.</param>
/// <param name="ResultRows">Записано результатів.</param>
/// <param name="RowsWithoutVersion">Рядків без чинної версії методології.</param>
/// <param name="RowsWithErrors">Рядків, де хоч один вихід не порахувався.</param>
public sealed record CalcSubjectRunResult(long RunId, int SourceRows, int ResultRows, int RowsWithoutVersion, int RowsWithErrors)
{
    /// <summary>✎ integ-flert-methodologies: рядків, відхилених скриптом (без результату).</summary>
    public int RowsRejected { get; init; }

    /// <summary>Перші відхилені рядки (ключ і причина) — для журналу задачі.</summary>
    public IReadOnlyList<CalcSubjectRejection> Rejections { get; init; } = [];

    /// <summary>✎ fx-calc-subject-followups AC-8: попередження (частковий прогін заміщує попередній результат); <c>null</c> — немає.</summary>
    public string? Warning { get; init; }
}
