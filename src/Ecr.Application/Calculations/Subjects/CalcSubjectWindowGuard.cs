// src/Ecr.Application/Calculations/Subjects/CalcSubjectWindowGuard.cs
using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// ✎ project-window (рішення власника 14.12 «закрите вікно блокує все однаково»): під новими правилами потоків
/// (<c>doc.Project.StreamEnforcement = 1</c> на проєкті-власнику місяця) закрите вікно проєкту-власника забороняє запуск
/// розрахунку за цей місяць і зміну запису «рік → проєкт-джерело» року з такими місяцями.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>«Вікно закрите» й «власник місяця» — ті самі, що в синхронізації: <see cref="StreamFreeze.ClosedOwner"/>
/// (<see cref="StreamFreeze.WindowElapsed"/> + <see cref="StreamOwner.OwnerOf"/>) над прив'язками
/// <see cref="ICalcSubjectSyncStore.ProjectsAsync"/>. Власної формули тут немає.</item>
/// <item>⛔ Під старими правилами (жодна прив'язка не <see cref="CalcSubjectProjectLink.Enforced"/>) нічого не блокується:
/// кінець вікна для таких прив'язок навіть не обчислюється. Місяць без єдиного власника цим правилом не блокується.</item>
/// <item>Після продовження вікна адміністратором (зміщення вікна проєкту) кінець вікна знову в майбутньому — усе дозволено.</item>
/// </list>
/// </remarks>
public static class CalcSubjectWindowGuard
{
    /// <summary>Ключ: вікно проєкту-власника місяця закрите — розрахунок за місяць не запускається.</summary>
    public const string RunKey = "err.ECR-CALC-0409.calcSubjectRunWindowClosed";

    /// <summary>Ключ: рік має місяці, чий проєкт-власник поза вікном, — запис «рік → проєкт-джерело» незмінний.</summary>
    public const string SourceYearKey = "err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed";

    /// <summary>
    /// Ключ: те саме, що <see cref="RunKey"/>, але проєкт-власник закритого місяця в архіві — продовження вікна не допоможе
    /// (рішення власника 14.12). Поведінка блокування та сама, відрізняється лише текст.
    /// </summary>
    public const string RunArchivedKey = "err.ECR-CALC-0409.calcSubjectRunProjectArchived";

    /// <summary>Ключ: те саме, що <see cref="SourceYearKey"/>, але всі проєкти-власники закритих місяців року в архіві.</summary>
    public const string SourceYearArchivedKey = "err.ECR-CALC-0409.calcSubjectSourceYearOwnerArchived";

    /// <summary>
    /// ✎ sync-months-outside-project: key — the stream month lies in no linked project (any stream rules): it is not calculated, the
    /// owner decides about its earlier numbers.
    /// </summary>
    public const string RunOutsideProjectsKey = "err.ECR-CALC-0409.calcSubjectMonthOutsideProjects";

    /// <summary>Відмовляє, якщо вікно проєкту-власника місяця закрите (нові правила).</summary>
    /// <param name="links">Сховище прив'язок.</param>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="periodKey">Місяць РРРРММ.</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="BusinessRuleException">409 <see cref="RunKey"/>.</exception>
    public static async Task EnsureRunAllowedAsync(
        ICalcSubjectSyncStore links, CalcSubjectInfo subject, int periodKey, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(subject);
        var all = await links.ProjectsAsync(subject.Id, ct).ConfigureAwait(false);
        if (StreamFreeze.ClosedOwner(periodKey, all, utcNow) is { } owner)
        {
            throw RunRefused(subject, periodKey, owner);
        }

        // ✎ sync-months-outside-project: the same months the sync does not queue; a subject without a stream has no links.
        if (subject.SourceEntityId is not null && StreamOwner.OutsideProjects(periodKey, all))
        {
            throw OutsideProjectsRefused(subject, periodKey);
        }
    }

    private static BusinessRuleException OutsideProjectsRefused(CalcSubjectInfo subject, int periodKey)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Month {periodKey} of calculation {subject.Code} belongs to no linked project: it is not calculated.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = RunOutsideProjectsKey,
                ["code"] = subject.Code,
                ["periodKey"] = Text(periodKey),
            });

    /// <summary>Detail of a refusal: the run whose results were not written (absent — no run was started).</summary>
    public const string RefusedRunDetail = "runId";

    /// <summary>
    /// ✎ integ-recalc-self-heal: the same refusal for a run during which the window closed
    /// (<see cref="CalcSubjectCompleteOutcome.WindowClosed"/>), with the run in <see cref="RefusedRunDetail"/>.
    /// </summary>
    /// <param name="links">Links of streams to projects.</param>
    /// <param name="subject">Subject.</param>
    /// <param name="periodKey">Month YYYYMM.</param>
    /// <param name="runId">The run whose results were not written.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<BusinessRuleException> ResultsRefusedAsync(
        ICalcSubjectSyncStore links, CalcSubjectInfo subject, int periodKey, long runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(subject);

        // The owner, not «the closed owner»: the window may have been extended again since the write was refused.
        var all = await links.ProjectsAsync(subject.Id, ct).ConfigureAwait(false);
        var ownerId = StreamOwner.OwnerOf(periodKey, all);
        var refusal = all.FirstOrDefault(l => l.ProjectId == ownerId) is { } owner
            ? RunRefused(subject, periodKey, owner)
            : OutsideProjectsRefused(subject, periodKey);
        return new BusinessRuleException(
            refusal.ErrorCode,
            refusal.Message,
            new Dictionary<string, object?>(refusal.Details!) { [RefusedRunDetail] = runId.ToString(CultureInfo.InvariantCulture) });
    }

    /// <summary>Відмова «вікно проєкту-власника місяця закрите — розрахунок не запускається».</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="owner">Проєкт-власник місяця.</param>
    public static BusinessRuleException RunRefused(CalcSubjectInfo subject, int periodKey, CalcSubjectProjectLink owner)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(owner);
        return new BusinessRuleException(
            ErrorCodes.MethodologyConflict,
            owner.Archived
                ? $"Проєкт {owner.ProjectCode} — власник місяця {periodKey} розрахунку {subject.Code} — в архіві: розрахунок за цей місяць "
                  + "не запускається."
                : $"Вікно проєкту {owner.ProjectCode} — власника місяця {periodKey} розрахунку {subject.Code} — закрите: розрахунок за цей місяць "
                  + "не запускається. Адміністратор може продовжити вікно проєкту.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = owner.Archived ? RunArchivedKey : RunKey,
                ["code"] = subject.Code,
                ["periodKey"] = Text(periodKey),
                ["projectCode"] = owner.ProjectCode,
            });
    }

    /// <summary>
    /// Чи це відмова <see cref="RunKey"/> або <see cref="RunArchivedKey"/> (автоматичний запуск її не вважає збоєм — пропускає місяць).
    /// </summary>
    /// <param name="exception">Виняток запуску.</param>
    public static bool IsRunRefusal(Exception? exception)
        => exception is BusinessRuleException { Details: { } details }
           && details.TryGetValue("messageKey", out var key)
           && key is string text
           && (string.Equals(text, RunKey, StringComparison.Ordinal) || string.Equals(text, RunArchivedKey, StringComparison.Ordinal)
               || string.Equals(text, RunOutsideProjectsKey, StringComparison.Ordinal));

    /// <summary>✎ sync-months-outside-project: the refusal is <see cref="RunOutsideProjectsKey"/>.</summary>
    /// <param name="exception">Exception of the run.</param>
    public static bool IsOutsideProjectsRefusal(Exception? exception)
        => exception is BusinessRuleException { Details: { } details }
           && details.TryGetValue("messageKey", out var key) && key is RunOutsideProjectsKey;

    /// <summary>Чи відмова запуску — через архівного власника (<see cref="RunArchivedKey"/>).</summary>
    /// <param name="exception">Виняток запуску.</param>
    public static bool IsRunArchivedRefusal(Exception? exception)
        => exception is BusinessRuleException { Details: { } details }
           && details.TryGetValue("messageKey", out var key)
           && key is string text
           && string.Equals(text, RunArchivedKey, StringComparison.Ordinal);

    /// <summary>
    /// Місяці року, які закрите вікно вже зупинило: місяць рахується, якщо його проєкт-власник під новими правилами й поза
    /// вікном. Хоч один такий місяць — запис року незмінний (так само, як хоч один погоджений місяць року).
    /// </summary>
    /// <param name="links">Прив'язки суб'єкта.</param>
    /// <param name="year">Рік запису.</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    /// <returns>Закриті місяці року з власниками, за зростанням.</returns>
    public static IReadOnlyList<(int PeriodKey, CalcSubjectProjectLink Owner)> ClosedMonthsOfYear(
        IReadOnlyList<CalcSubjectProjectLink> links, int year, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(links);
        var closed = new List<(int, CalcSubjectProjectLink)>();
        if (!links.Any(l => l.Enforced))
        {
            return closed;
        }

        for (var month = 1; month <= 12; month++)
        {
            var key = (year * 100) + month;
            if (StreamFreeze.ClosedOwner(key, links, utcNow) is { } owner)
            {
                closed.Add((key, owner));
            }
        }

        return closed;
    }

    /// <summary>Відмова «рік має місяці із закритим вікном проєкту — запис проєкту-джерела року незмінний».</summary>
    /// <param name="subject">Суб'єкт.</param>
    /// <param name="year">Рік запису.</param>
    /// <param name="closed">Закриті місяці року (<see cref="ClosedMonthsOfYear"/>), непорожньо.</param>
    public static BusinessRuleException SourceYearRefused(
        CalcSubjectInfo subject, int year, IReadOnlyList<(int PeriodKey, CalcSubjectProjectLink Owner)> closed)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(closed);
        var projects = string.Join(", ", closed.Select(c => c.Owner.ProjectCode).Distinct(StringComparer.Ordinal));
        var periods = string.Join(", ", closed.Select(c => Text(c.PeriodKey)));
        var archived = closed.All(c => c.Owner.Archived);
        return new BusinessRuleException(
            ErrorCodes.MethodologyConflict,
            archived
                ? $"Розрахунок {subject.Code}: проєкт {projects} в архіві, місяці {year} року ({periods}) більше не рахуються — "
                  + "проєкт-джерело цього року не додається, не заміняється й не видаляється."
                : $"Розрахунок {subject.Code}: вікно проєкту {projects} закрите, місяці {year} року ({periods}) більше не рахуються — "
                  + "проєкт-джерело цього року не додається, не заміняється й не видаляється. Адміністратор може продовжити вікно проєкту.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = archived ? SourceYearArchivedKey : SourceYearKey,
                ["code"] = subject.Code,
                ["year"] = Text(year),
                ["projectCode"] = projects,
                ["count"] = Text(closed.Count),
                ["periods"] = periods,
            });
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
