// src/Ecr.Application/Security/EditDecision.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// Рішення про доступ. Повертає <b>причину</b>, а не <c>bool</c>: користувач має
/// розуміти, чому комірка сіра, інакше він піде до адміністратора, а той —
/// до розробника.
/// </summary>
/// <param name="IsAllowed">Чи дозволена дія.</param>
/// <param name="Reason">Причина відмови; <see cref="EditDenyReason.None"/> при дозволі.</param>
/// <param name="Detail">Уточнення для UI (напр. дата закриття періоду). Не для логіки.</param>
/// <param name="RequiresConfirmation">
/// Дозволено, але лише після ЯВНОГО підтвердження оператора
/// (<c>ФВ-2.16</c>, <c>AllowWithConfirmation</c>, <c>#43</c>). Завжди
/// <c>false</c> при відмові: підтверджувати нема чого, коли дія й так
/// заборонена.
/// </param>
/// <param name="OutOfWindowMark">
/// Дозволено поза вікном доступу за політикою <c>Warn</c> («дозволити з
/// позначкою», <c>ФВ-2.16</c>, <c>D-239</c>): правка проходить без
/// підтвердження, але в журналі стає <c>IsOutOfWindow = 1</c>.
/// </param>
public readonly record struct EditDecision(
    bool IsAllowed, EditDenyReason Reason, string? Detail = null, bool RequiresConfirmation = false,
    bool OutOfWindowMark = false)
{
    /// <summary>
    /// Дозвіл дала САМЕ передача зрізу (EA-B): без неї рівень був би
    /// <c>Read</c> і рішення — <c>InsufficientGrantLevel</c>. Потрібен запису,
    /// щоб повторити перевірку передачі під блокуванням аркуша: відкликання
    /// чи «Заповнено» між рішенням і комітом не мають пропустити правку.
    /// </summary>
    public bool ViaAssignment { get; init; }

    /// <summary>
    /// У документа цього рішення є передачі зрізу (EA-B): запис мусить повторно перевірити їх
    /// під блокуванням аркуша, навіть якщо САМЕ це рішення передачею не піднято (заборона
    /// «Заповнено»/ексклюзивність могла з'явитися між рішенням і комітом). Документ без передач —
    /// <c>false</c>: повторного читання немає.
    /// </summary>
    public bool AssignmentsPresent { get; init; }

    /// <summary>
    /// P2-A (рішення людини 26.10): ключ періоду місячної колонки (<c>MonthsInColumns</c>), стан якого діяв у цьому
    /// рішенні ЗАМІСТЬ стану періоду екземпляра таблиці; <c>null</c> — рішення про період екземпляра. Запис повторює
    /// перевірку стану аркуша саме цього періоду під його блокуванням (<c>sheetGate</c>) і ставить <c>IsLateEdit</c>
    /// за його станом.
    /// </summary>
    public int? ColumnPeriod { get; init; }

    /// <summary>
    /// fx-integration-approved-month: a write of an integration into a year sheet is governed by the state of its own period,
    /// but the value belongs to other months too: the owner month of a month column, all months of the year for a shared value.
    /// The write takes the locks of these months and reads their states again under them. <c>null</c> — nothing but its own
    /// period (also for every write of a person: there <see cref="ColumnPeriod"/> and <see cref="AnnualPeriods"/> do this).
    /// </summary>
    public IntegrationMonths? IntegrationMonths { get; init; }

    /// <summary>
    /// fx-permit-rows-year-locks: months that would show a NEW row of an integration in a year sheet: only locked, not refused - a row
    /// added after an approval is late for it. <c>null</c> - an existing row, a person, or another layout.
    /// </summary>
    public IReadOnlyList<int>? NewRowMonths { get; init; }

    /// <summary>
    /// Q-17 (<c>Collection:MonthColumnRouting</c>): ключі періодів календаря року, агрегат яких керував цим рішенням
    /// (введений не-місячний стовпець чи склад рядків таблиці «місяці в колонках», <see cref="AnnualPeriodRule"/>);
    /// <c>null</c> — рішення не річне. Запис бере блокування ВСІХ цих періодів за зростанням ключа й повторює
    /// агрегат стану аркуша під ними.
    /// </summary>
    public IReadOnlyList<int>? AnnualPeriods { get; init; }

    /// <summary>
    /// AN-142 (рішення людини, амендує D-457): комірка — звичайний ТЕКСТ якоря року (<c>String</c>, не бізнес-ключ, не
    /// обчислювана). Така комірка пишеться і в <c>Submitted</c>-аркуші (опис, примітка): вона не змінює поданих чисел, тож
    /// перерахунок не ставиться. <c>Approved</c> лишається замкненим. Запис повторює цю поблажку під блокуванням.
    /// </summary>
    public bool AnnualTextOnly { get; init; }

    /// <summary>AN-142: поблажка справді спрацювала (аркуш був Submitted) - лише тоді правка не ставить перерахунок.</summary>
    public bool AnnualTextRelaxed { get; init; }

    /// <summary>
    /// ✎ D-461: комірку рахує формула, і писати в неї дозволено лише як РУЧНЕ ЗНАЧЕННЯ ЗАМІСТЬ ФОРМУЛИ (формула дозволяє
    /// або комірка вже має ручне значення, і в користувача є право <c>Document.OverrideFormula</c>). Без цього
    /// рішення було б <see cref="EditDenyReason.CalculatedCell"/>. Запис вимагає причину, пише <c>IsCalculated = 0</c> і
    /// позначку <c>doc.CellFormulaOverride</c>; видалення значення повертає формулу.
    /// </summary>
    public bool ViaFormulaOverride { get; init; }

    /// <summary>
    /// ✎ D-603: те саме <see cref="ViaFormulaOverride"/>, але обчислене значення комірки — з PI (прив'язка
    /// <c>ext.CellSourceBinding</c>), а не з формули: позначка пишеться з <c>SourceKind = Pi</c>, повернення записує
    /// останнє значення PI (<c>ext.CellSourceValue</c>). Без <see cref="ViaFormulaOverride"/> не буває.
    /// </summary>
    public bool ViaSourceOverride { get; init; }

    /// <summary>
    /// ✎ B79: рішення про загальний стовпець вводу річної таблиці, від якого залежать розрахунки місяців
    /// (<see cref="DependentMonthsRule"/>). Таким стовпцем керує НЕ річний агрегат стану аркуша: подані місяці його не
    /// замикають, затверджені — відхиляють. Запис повторює саме це правило під блокуваннями аркушів року.
    /// </summary>
    public bool DependentInput { get; init; }

    /// <summary>
    /// fx-shared-value-edit-in-approved-month: the cell is a shared value of a year sheet (an input column that is not per
    /// month). One approved month of the sheet refuses its change, whether a calculation reads the column or not; the
    /// write repeats this under the locks of the sheets of the year.
    /// </summary>
    public bool SharedYearInput { get; init; }

    /// <summary>
    /// fx-shared-value-edit-in-approved-month: approvals (sheet, month) that do not protect the row of this cell, because the
    /// row was added after them. The check under the locks skips the same ones; <c>null</c> — every approval protects it.
    /// </summary>
    public IReadOnlySet<(int SheetDefId, int Period)>? ApprovedBeforeRow { get; init; }

    /// <summary>
    /// ✎ B79 (квіз 16.11): при <see cref="DependentInput"/> стовпець читають формули ЛИШЕ інших аркушів — власні
    /// затверджені місяці аркуша правки не блокують, і запис не повторює їх під замками аркушів року (стани аркушів-читачів
    /// врахувало рішення поза транзакцією; повторної перевірки їх під замком немає — відома межа). <c>false</c> — читає й
    /// формула самого аркуша (або аркуш читача невідомий): власні місяці блокують, як доти.
    /// </summary>
    public bool DependentOnlyOtherSheets { get; init; }

    /// <summary>
    /// ✎ B79 (квіз 16.11): при <see cref="DependentInput"/> — ІНШІ аркуші, чиї формули читають стовпець: запис бере їхні
    /// спільні замки за місяці року (<see cref="DependentReaderLocks"/>) і повторює під ними правило; <c>null</c>/порожньо
    /// — таких немає. A cell of a new row carries them too, without <see cref="DependentInput"/>: a refresh from a permit asks
    /// as for new rows about rows that exist.
    /// </summary>
    public IReadOnlyList<DependentReaderSheet>? DependentReaderSheets { get; init; }

    /// <summary>
    /// ✎ B79: ключі періодів затверджених місяців, що спричинили <see cref="EditDenyReason.DependentMonthsLocked"/>
    /// (за зростанням); <c>null</c> — причина інша або рішення дозволяє.
    /// </summary>
    public IReadOnlyList<int>? BlockingMonths { get; init; }

    /// <summary>
    /// ✎ B79 (квіз 16.11, «і користувач має побачити чому»): аркуші, чиї затверджені місяці залежать від стовпця, — з
    /// місяцями кожного; <c>null</c> — причина інша або рішення дозволяє.
    /// </summary>
    public IReadOnlyList<DependentMonthsBlock>? BlockingSheets { get; init; }

    public static EditDecision Allow() => new(true, EditDenyReason.None);

    /// <summary>Дозволено завдяки передачі зрізу (підйом <c>Read → Write</c>).</summary>
    public static EditDecision AllowViaAssignment() => new(true, EditDenyReason.None) { ViaAssignment = true };
    public static EditDecision Deny(EditDenyReason reason, string? detail = null) => new(false, reason, detail);

    /// <summary>
    /// Дозволено за умови підтвердження (<c>ФВ-2.16</c>, <c>#43</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Не <see cref="Deny"/>: комірка лишається редаговною і без цього
    /// підтвердження — заборона тут перетворила б <c>AllowWithConfirmation</c>
    /// на <c>ReadOnly</c>, і дві з трьох поведінок <c>ФВ-2.16</c> знову
    /// злилися б в одну.
    /// </remarks>
    public static EditDecision AllowWithConfirmation(string? detail)
        => new(true, EditDenyReason.None, detail, RequiresConfirmation: true);

    /// <summary>Дозволено з позначкою в журналі (<c>ФВ-2.16</c>, <c>Warn</c>, <c>D-239</c>).</summary>
    public static EditDecision AllowMarked(string? detail)
        => new(true, EditDenyReason.None, detail, OutOfWindowMark: true);
}

/// <summary>Months an integration write reads again under their locks (<see cref="EditDecision.IntegrationMonths"/>).</summary>
/// <param name="Periods">Keys of the months.</param>
/// <param name="Shared">
/// The value is shared by the months: an approved one refuses it, a submitted one doesn't. Otherwise it is the column of
/// one month, which a submitted sheet refuses as well.
/// </param>
public sealed record IntegrationMonths(IReadOnlyList<int> Periods, bool Shared);
