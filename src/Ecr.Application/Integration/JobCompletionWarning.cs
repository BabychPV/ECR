// src/Ecr.Application/Integration/JobCompletionWarning.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Integration;

/// <summary>
/// Похідний стан «виконано з попередженням» для задач, що завершуються
/// <c>Succeeded</c>, але нічого корисного не зробили (<c>NotificationJob</c>:
/// «Failures in digest: N; sent: 0» — транспорт сповіщень не налаштований).
/// </summary>
/// <remarks>
/// ⛔ Не новий стан автомата і не виняток із задачі: <c>Failed</c> змусив би
/// політику повторів перезапустити дайджест і задублювати
/// <c>NotificationOutbox</c>. Попередження виводиться при ЧИТАННІ з конверта
/// повідомлення (<c>jobs.notificationDone</c>), як і <c>FanOutStatus</c>, — схема
/// не змінюється; клієнт показує його наявним бейджем <c>SucceededWithErrors</c>.
/// </remarks>
public static class JobCompletionWarning
{
    /// <summary>Значення <c>EffectiveState</c> для попередження.</summary>
    public const string SucceededWithErrors = "SucceededWithErrors";

    /// <summary>
    /// ✎ AC-5: значення <c>EffectiveState</c> перерахунку, що завершився, але частину рядків НЕ порахував
    /// (бракує входів, немає правила, правило категорії відхилило) — «Succeeded with issues», той самий сенс,
    /// що й позначка документа «Calculated with issues». Не помилка: решта рядків порахована.
    /// </summary>
    public const string SucceededWithIssues = "SucceededWithIssues";

    /// <summary>
    /// Підсумки <c>RecalculationJob</c> «рядки не пораховано» (AN-180, L-4, L2-6). Кожен — лише коли таких рядків
    /// більше нуля (задача кладе конверт тільки тоді).
    /// </summary>
    public static readonly IReadOnlySet<string> RecalcIssueKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "jobs.recalcMissingInputs",
        "jobs.recalcNoMatchingRule",
        "jobs.recalcCategoryRuleRejected",
    };

    /// <summary>Ключ підсумку <c>NotificationJob</c>.</summary>
    public const string NotificationDoneKey = "jobs.notificationDone";

    /// <summary>
    /// Параметр підсумку: збоїв, що мали дійти до адресатів (CL-5). На відміну від <c>count</c>,
    /// без інформаційного рядка «адресатів немає» — такий прогін нічого не мав надсилати.
    /// </summary>
    public const string FailuresParam = "failures";

    /// <summary>
    /// <c>SucceededWithErrors</c> для <c>Succeeded</c> дайджесту зі збоями
    /// (<c>count</c> &gt; 0) і нулем відправлених (<c>sent</c> = 0); інакше <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ✎ AC-5: <c>Succeeded</c> перерахунок, чий підсумок — «рядки не пораховано» (<see cref="RecalcIssueKeys"/>,
    /// зокрема всередині префікса документа <c>jobs.documentPrefix</c>), — <see cref="SucceededWithIssues"/>.
    /// </remarks>
    public static string? EffectiveStateOf(string state, string? rawMessage)
    {
        if (string.Equals(state, "Succeeded", StringComparison.Ordinal)
            && JobProgressMessageCodec.TryDecode(rawMessage, out var decoded)
            && HasRecalcIssue(decoded))
        {
            return SucceededWithIssues;
        }

        if (!string.Equals(state, "Succeeded", StringComparison.Ordinal)
            || !JobProgressMessageCodec.TryDecode(rawMessage, out var envelope)
            || !string.Equals(envelope.Key, NotificationDoneKey, StringComparison.Ordinal)
            || envelope.Params is not { } p
            // ⚠ Старі конверти (до CL-5) без `failures` — як і раніше, за `count`.
            || !(TryInt(p, FailuresParam, out var failures) || TryInt(p, "count", out failures))
            || !TryInt(p, "sent", out var sent))
        {
            return null;
        }

        return failures > 0 && sent == 0 ? SucceededWithErrors : null;
    }

    /// <summary>Чи конверт (або вкладений у нього) — підсумок «рядки не пораховано».</summary>
    private static bool HasRecalcIssue(JobProgressMessageEnvelope? envelope)
    {
        // ⚠ Глибина конверта мала (префікс документа → підсумок); межа — від зіпсованого входу з бази.
        for (var depth = 0; envelope is not null && depth < 4; depth++, envelope = envelope.Inner)
        {
            if (RecalcIssueKeys.Contains(envelope.Key))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryInt(IReadOnlyDictionary<string, string> p, string name, out int value)
    {
        value = 0;

        return p.TryGetValue(name, out var s)
               && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
