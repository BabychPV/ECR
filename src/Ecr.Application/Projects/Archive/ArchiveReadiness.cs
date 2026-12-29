using Ecr.Application.Ports;

namespace Ecr.Application.Projects.Archive;

/// <summary>Що заважає позначити рік заархівованим.</summary>
public enum ArchiveBlocker
{
    /// <summary>Вікно проєкту ще відкрите.</summary>
    WindowOpen = 1,

    /// <summary>Є незакриті (зокрема повторно відкриті) періоди.</summary>
    OpenPeriods = 2,

    /// <summary>Є діючі винятки «місяць відкрито для документа».</summary>
    DocumentReopens = 3,

    /// <summary>
    /// Є аркуші, повернуті на доопрацювання (подавали, нині чернетка чи відхилено) і не зняті з очікування. Аркуш, якого
    /// ніколи не подавали, не блокує (рішення власника 16.12).
    /// </summary>
    Returned = 4,

    /// <summary>Є подані, але не погоджені аркуші.</summary>
    SubmittedNotApproved = 5,

    /// <summary>Є перерахунки документів проєкту в черзі чи в роботі.</summary>
    Recalculations = 6,

    /// <summary>Є синхронізації потоків проєкту в черзі чи в роботі.</summary>
    StreamSyncs = 7,
}

/// <summary>Хто ставить позначку архіву.</summary>
public enum ArchiveMode
{
    /// <summary>Людина (кнопка «Archive»): лише незакриті періоди, винятки документів і подані-непогоджені.</summary>
    Manual = 1,

    /// <summary>Завдання (§10.1): повне правило готовності.</summary>
    Automatic = 2,
}

/// <summary>Вхід оцінювача — усе вже прочитане.</summary>
/// <param name="UtcNow">Момент оцінки.</param>
/// <param name="WindowEndsAtUtc">Кінець вікна проєкту (виключно).</param>
/// <param name="OpenPeriodKeys">
/// Періоди, ефективний стан яких не <c>Closed</c> або яких тримає річне вікно (те саме правило, що в ручній архівації).
/// </param>
/// <param name="Data">Факти з бази (<see cref="IArchiveReadinessStore.ReadAsync"/>).</param>
public sealed record ArchiveReadinessFacts(
    DateTime UtcNow,
    DateTime WindowEndsAtUtc,
    IReadOnlyList<int> OpenPeriodKeys,
    ArchiveReadinessData Data);

/// <summary>Оцінка готовності року до архіву.</summary>
/// <param name="WindowEndsAtUtc">Кінець вікна проєкту.</param>
/// <param name="WindowClosed">Вікно закрите.</param>
/// <param name="OpenPeriodKeys">Незакриті періоди.</param>
/// <param name="DocumentReopenPeriodKeys">Місяці діючих винятків документів.</param>
/// <param name="Returned">Повернуті на доопрацювання аркуші (без знятих з очікування й без ніколи не поданих).</param>
/// <param name="SubmittedNotApproved">Подані, але не погоджені аркуші.</param>
/// <param name="WaivedSheets">Скільки аркушів×періодів знято з очікування.</param>
/// <param name="RecalculationsActive">Перерахунків у черзі чи в роботі.</param>
/// <param name="StreamSyncsActive">Синхронізацій потоків у черзі чи в роботі.</param>
public sealed record ArchiveReadiness(
    DateTime WindowEndsAtUtc,
    bool WindowClosed,
    IReadOnlyList<int> OpenPeriodKeys,
    IReadOnlyList<int> DocumentReopenPeriodKeys,
    IReadOnlyList<SheetPeriodStatus> Returned,
    IReadOnlyList<SheetPeriodStatus> SubmittedNotApproved,
    int WaivedSheets,
    int RecalculationsActive,
    int StreamSyncsActive)
{
    /// <summary>Kind of the periods of the project, which names them in a mail.</summary>
    public Domain.Enums.PeriodKind PeriodKind { get; init; }

    /// <summary>Що заважає позначці в режимі <paramref name="mode"/>; порожньо — готово.</summary>
    /// <param name="mode">Хто ставить позначку.</param>
    public IReadOnlyList<ArchiveBlocker> Blockers(ArchiveMode mode)
    {
        var result = new List<ArchiveBlocker>();
        if (mode == ArchiveMode.Automatic && !WindowClosed)
        {
            result.Add(ArchiveBlocker.WindowOpen);
        }

        if (OpenPeriodKeys.Count > 0)
        {
            result.Add(ArchiveBlocker.OpenPeriods);
        }

        if (DocumentReopenPeriodKeys.Count > 0)
        {
            result.Add(ArchiveBlocker.DocumentReopens);
        }

        if (mode == ArchiveMode.Automatic && Returned.Count > 0)
        {
            result.Add(ArchiveBlocker.Returned);
        }

        if (SubmittedNotApproved.Count > 0)
        {
            result.Add(ArchiveBlocker.SubmittedNotApproved);
        }

        if (mode == ArchiveMode.Automatic && RecalculationsActive > 0)
        {
            result.Add(ArchiveBlocker.Recalculations);
        }

        if (mode == ArchiveMode.Automatic && StreamSyncsActive > 0)
        {
            result.Add(ArchiveBlocker.StreamSyncs);
        }

        return result;
    }

    /// <summary>Готовий до автоматичної позначки (§10.1).</summary>
    public bool IsReady => Blockers(ArchiveMode.Automatic).Count == 0;
}

/// <summary>
/// ✎ project-window (план 12.12, етап 7, §10.1): оцінювач готовності року до архіву — чиста функція над фактами одного
/// запиту (<see cref="IArchiveReadinessStore.ReadAsync"/>).
/// </summary>
/// <remarks>
/// Правило плану (рішення людини 12.12, уточнення 1): вікно закрите ∧ немає повторно відкритих місяців і винятків на
/// документ ∧ кожен ПОДАНИЙ аркуш×період погоджений або знятий з очікування ∧ немає перерахунків у черзі чи в роботі ∧
/// немає синхронізацій потоків проєкту в роботі. Ручна позначка (кнопка) з цього правила бере лише незакриті періоди,
/// винятки документів і подані-непогоджені (§10.1, останній пункт).
/// <para>
/// ⚠ Знятий з очікування аркуш («не подається», §10.2) не блокує; поданий чи погоджений аркуш зняття не змінює —
/// позначку <see cref="SheetPeriodStatus.Waived"/> сховище ставить лише не поданому (0/3).
/// </para>
/// <para>
/// ⛔ Рішення власника 16.12: готовність = усі ПОДАНІ аркуші погоджені. Чернетка, яку ніколи не подавали
/// (<see cref="SheetPeriodStatus.WasSubmitted"/> хибне), архів не тримає й у переліках не з'являється. Блокують лише подані
/// й не погоджені (<see cref="ArchiveReadiness.SubmittedNotApproved"/>) і повернуті на доопрацювання — відхилені чи знову
/// в чернетці після подання (<see cref="ArchiveReadiness.Returned"/>, знімаються з очікування, як і раніше).
/// </para>
/// </remarks>
public static class ArchiveReadinessRule
{
    /// <summary>Оцінює готовність.</summary>
    /// <param name="facts">Факти.</param>
    public static ArchiveReadiness Evaluate(ArchiveReadinessFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var sheets = facts.Data.Sheets;
        var returned = sheets
            .Where(s => !s.NoWorkflow && s.IsReturned && !s.Waived)
            .OrderBy(s => s.PeriodKey).ThenBy(s => s.DocumentName, StringComparer.Ordinal).ThenBy(s => s.DocumentSheetId)
            .ToList();
        var submitted = sheets
            .Where(s => !s.NoWorkflow && s.IsSubmittedNotApproved)
            .OrderBy(s => s.PeriodKey).ThenBy(s => s.DocumentName, StringComparer.Ordinal).ThenBy(s => s.DocumentSheetId)
            .ToList();
        var waived = sheets.Count(s => !s.NoWorkflow && s.IsDraftOrRejected && s.Waived);

        return new ArchiveReadiness(
            facts.WindowEndsAtUtc,
            facts.UtcNow >= facts.WindowEndsAtUtc,
            [.. facts.OpenPeriodKeys.Distinct().Order()],
            [.. facts.Data.DocumentReopenPeriodKeys.Distinct().Order()],
            returned,
            submitted,
            waived,
            facts.Data.RecalculationsActive,
            facts.Data.StreamSyncsActive);
    }
}
