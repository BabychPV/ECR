using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// Умови доступу до комірки, зібрані в одному місці.
/// </summary>
/// <remarks>
/// ⚠ <c>Project.CurrentPeriod</c> сюди НЕ входить — навмисно. Якби він брав
/// участь у рішенні, «пін» поточного періоду став би прихованим правом
/// редагувати закрите (D-77). Поточний період — навігаційна зручність, а не
/// повноваження.
/// </remarks>
/// <param name="ProjectId">Проєкт документа.</param>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="ProjectStatus">Стан проєкту.</param>
/// <param name="IsArchiving">Чи триває архівація проєкту.</param>
/// <param name="PeriodState">Стан періоду — збережене значення, не функція від <c>now()</c>.</param>
/// <param name="SheetStatus">Стан робочого процесу на аркуш × період.</param>
/// <param name="ColumnIsComputed">Колонка обчислювана.</param>
/// <param name="ColumnIsReadOnly">Колонка лише для читання.</param>
/// <param name="RowIsReadOnly">Рядок лише для читання.</param>
public readonly record struct CellAccessContext(
    int ProjectId,
    int SheetDefId,
    int TableDefId,
    int ColumnDefId,
    ProjectStatus ProjectStatus,
    bool IsArchiving,
    PeriodState PeriodState,
    DocumentStatus SheetStatus,
    bool ColumnIsComputed,
    bool ColumnIsReadOnly,
    bool RowIsReadOnly)
{
    /// <summary>
    /// Код аркуша (<see cref="SheetDefId"/>); <c>null</c> — невідомий. Потрібен
    /// ролям, звуженим аркушами (D-214): без нього вони тут не діють.
    /// </summary>
    public string? SheetCode { get; init; }

    /// <summary>
    /// Звітний період рішення; <c>null</c> — рішення не про період. Потрібен
    /// ролям, звуженим періодами (D-214): без нього вони тут не діють.
    /// </summary>
    public PeriodKey? Period { get; init; }

    /// <summary>
    /// Копія аркуша (RS, <c>doc.DocumentSheet.Id</c>); <c>null</c> — оригінал. <see cref="SheetStatus"/> — стан
    /// САМЕ цієї копії за період. Правила <see cref="EditRules"/> поля не читають: гранти, ролі, звужені аркушами, і
    /// правила доступу до періоду — рівня шаблону й діють на копії як є (Q6).
    /// </summary>
    public long? SheetCopyId { get; init; }

    /// <summary>
    /// У документа є хоч одна передача зрізу (EA-B). Лише ознака для служби: правила
    /// <see cref="EditRules"/> її не читають. Дає змогу документам без передач не платити
    /// ні читанням передач у рішенні, ні повторною перевіркою під блокуванням.
    /// </summary>
    public bool HasEditAssignments { get; init; }

    /// <summary>
    /// Передача зрізу (EA-B) дозволяє цьому користувачеві писати в цю комірку:
    /// <c>Read → Write</c>, лише для місячної колонки переданого місяця. Рахує
    /// <see cref="EditAssignmentGuard"/>; за замовчуванням — ні.
    /// </summary>
    /// <remarks>
    /// ⛔ Піднімає ЛИШЕ <see cref="GrantLevel.Read"/> (<see cref="EditRules.CanEdit"/>
    /// перевіряє це сам): <see cref="GrantLevel.None"/> — включно з явною
    /// забороною — не піднімається ніколи. <c>CanSubmit</c>/<c>CanApprove</c>/
    /// <c>CanReopen</c> цього поля не читають — подання аркуша не піднімається.
    /// </remarks>
    public bool DelegatedWrite { get; init; }

    /// <summary>
    /// Заборона запису від передачі зрізу: <see cref="EditDenyReason.None"/>,
    /// <see cref="EditDenyReason.LockedByOwner"/>,
    /// <see cref="EditDenyReason.AssignmentFilled"/>,
    /// <see cref="EditDenyReason.AssignmentValidated"/> або
    /// <see cref="EditDenyReason.AssignmentExpired"/>.
    /// </summary>
    public EditDenyReason AssignmentLock { get; init; }

    /// <summary>
    /// Користувач — виконавець хоча б однієї діючої передачі в документі (в межах звуженого списку фактів
    /// зрізу). Лише міняє ПРИЧИНУ відмови <see cref="GrantLevel.Read"/> — з
    /// <see cref="EditDenyReason.InsufficientGrantLevel"/> на <see cref="EditDenyReason.NotAssignedToYou"/>;
    /// дозволів не додає й не знімає (RC20 D-3).
    /// </summary>
    public bool IsAssignmentExecutor { get; init; }

    /// <summary>
    /// Саму КОМІРКУ рахує комірочна формула шаблону (<c>FormulaScope.Cell</c>, WW-02). Ознака рівня комірки,
    /// а не колонки: колонка лишається колонкою вводу (<see cref="ColumnIsComputed"/> хибне), тож сусідні
    /// комірки рядка й колонки редагуються, а ця — ні (<see cref="EditDenyReason.CalculatedCell"/>):
    /// перерахунок затер би введене без жодного слова.
    /// </summary>
    public bool CellIsComputed { get; init; }

    /// <summary>
    /// D-443: рівень, який надання учасника документа (<see cref="DocumentParticipation.LevelAt"/>) дає цьому
    /// користувачеві в області рішення; <see cref="GrantLevel.None"/> — надань немає (за замовчуванням).
    /// Рахує служба з фактів передач документа.
    /// </summary>
    /// <remarks>
    /// ⛔ <see cref="EditRules.Effective"/> бере його ПІСЛЯ заборон: <c>IsDeny</c> ролі на проєкт, аркуш, таблицю
    /// чи колонку перемагає будь-яке надання. До рівня ролей додається як максимум (надання лише розширює).
    /// </remarks>
    public GrantLevel ParticipationLevel { get; init; }

    /// <summary>
    /// D-443: у користувача є діюче надання учасника в ЦЬОМУ документі (будь-якої області) — документ йому видимий
    /// навіть без ролі на проєкт. Лише ознака для перевірки видимості служби; правила <see cref="EditRules"/> її не читають.
    /// </summary>
    public bool ParticipatesInDocument { get; init; }

    /// <summary>
    /// ✎ P-1201-DEPUTY: рішення про ВЛАСНІ права (що людина може передати іншому, <c>EditAssignmentAccess</c>): рівень заступника
    /// власника (<see cref="AccessProfile.ActsAsDeputyIn"/>) не враховується — заступник передач не видає і власних прав
    /// видавця не підвищує.
    /// </summary>
    public bool OwnRightsOnly { get; init; }

    /// <summary>
    /// ✎ D-461: комірку рахує формула (<see cref="ColumnIsComputed"/> чи <see cref="CellIsComputed"/>), а формула
    /// ДОЗВОЛЯЄ ручне значення (<c>FormulaDef.AllowManualOverride</c>) або комірка вже тримає ручне значення
    /// (<c>doc.CellFormulaOverride</c> — його можна повернути до формули й після вимкнення прапорця). Рахує служба.
    /// </summary>
    /// <remarks>
    /// ⛔ Знімає ЛИШЕ <see cref="EditDenyReason.CalculatedCell"/> (і «лише читання» САМОЇ обчислюваної колонки - див.
    /// нижче) і лише разом із правом <see cref="EditRules.OverrideFormulaPermission"/> у проєкті: запис у аркуш сам по
    /// собі формулу не замінює. Симуляція, архів, період, вікно доступу, стан аркуша, «лише читання» рядка й грант на
    /// комірку перевіряються як для всіх.
    /// <para>
    /// ✎ P1 06.11 (HSE401 v13): шаблон позначав формульні колонки ще й <c>IsReadOnly</c> - для обчислюваної колонки це
    /// той самий факт «уводу немає», що й <c>IsComputed</c>. Без зняття ознаки увімкнене «Дозволити ручне значення»
    /// давало заштриховану, але незмінну комірку (<see cref="EditDenyReason.ColumnReadOnly"/> одразу після формули),
    /// тоді як клієнт (<c>permissions.ts</c>) уже вважав її доступною.
    /// </para>
    /// </remarks>
    public bool FormulaOverridable { get; init; }

    /// <summary>
    /// ✎ D-603: комірку живить діюча прив'язка до PI (<c>ext.CellSourceBinding</c>, <c>IsActive</c>). Для людини — та
    /// сама гілка, що й комірка формули: писати можна лише як РУЧНЕ ЗНАЧЕННЯ ЗАМІСТЬ PI — коли прив'язка дозволяє
    /// («Дозволити ручне значення») або комірка вже ручна (<see cref="FormulaOverridable"/>, рахує служба), і з правом
    /// <see cref="EditRules.OverrideFormulaPermission"/>. Рахує служба.
    /// </summary>
    /// <remarks>
    /// ⛔ Технічного автора інтеграції (<see cref="AccessProfile.IsIntegrationWriter"/>) ознака НЕ зачіпає: значення PI в
    /// таку комірку пише саме він (синк, D-603 крок 4), а ручне значення він сам обходить за позначкою.
    /// </remarks>
    public bool CellIsSourced { get; init; }

    /// <summary>
    /// ✎ B75: рядок комірки заблоковано діючим блокуванням (<c>doc.RowLock</c>) ІНШОЇ людини. Рахує служба; власник
    /// блокування (Q1), інтеграція й системні записи (Q2) сюди ознаки не отримують.
    /// </summary>
    /// <remarks>
    /// ⛔ Відмова <see cref="EditDenyReason.RowLocked"/> — після заборон архіву, симуляції, періоду, стану аркуша й ознак
    /// колонки/рядка/комірки, але ДО гранта (поруч із забороною передачі): заблокований рядок не править ніхто.
    /// </remarks>
    public bool RowLockedByOther { get; init; }

    /// <summary>
    /// ✎ B75: у документа за період є незняті блокування рядків. Лише ознака для служби (як
    /// <see cref="HasEditAssignments"/>): документ без блокувань не читає їх у рішенні. Правила її не читають.
    /// </summary>
    public bool HasRowLocks { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS: власник документа (<c>Document.CreatedByUserId</c>); <c>null</c> — невідомий. У проєкті режиму
    /// власника (<see cref="AccessProfile.IsOwnerScoped"/>) рольові гранти діють лише для власника або носія
    /// <c>Document.ViewAll</c> (<see cref="AccessProfile.RoleGrantsApplyIn"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Без значення за замовчуванням = «невідомий» ⇒ у режимі власника гранти НЕ діють (закрито): контекст, зібраний
    /// без власника, лишає лише рівень надання учасника. Сторож <c>OwnerAwareAccessContextTests</c> (IL) вимагає, щоб
    /// кожне місце, що будує контекст, задавало власника або стояло в переліку з причиною.
    /// </remarks>
    public int? DocumentOwnerUserId { get; init; }

    /// <summary>
    /// The document the decision is about; <c>null</c> - not known, or there is none (a level shown for a template). Set together
    /// with <see cref="DocumentOwnerUserId"/>: a right given for single documents of an owner is asked by it.
    /// </summary>
    public long? DocumentId { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-17, людина: «виконавець ніколи не погоджує свою роботу»): користувач — ВИКОНАВЕЦЬ цього
    /// аркуша в періоді (рядок виконавця передачі ≥ <c>Write</c> на документ, аркуш або його таблицю —
    /// <see cref="DocumentParticipation.WorksOnSheet"/>; і прострочена чи недійсна передача рахується). Рахує служба; у режимі
    /// власника такий суперкористувач аркуш не затверджує й не повертає. Legacy не читає.
    /// </summary>
    public bool WorksOnSheetAsParticipant { get; init; }

    /// <summary>
    /// ✎ P-1201-LIMITS: місяць МІСЯЧНОЇ колонки рішення (1..12); <c>null</c> — колонка не місячна або рішення не про колонку.
    /// Читає лише область звужених ролей заступника й супервізора (<see cref="NarrowedAccess.AppliesToColumn"/>).
    /// </summary>
    public byte? ColumnMonth { get; init; }
}

/// <summary>
/// Правила доступу як **чиста функція**: жодних запитів, жодного часу.
/// </summary>
/// <remarks>
/// Винесені окремо від <c>IAccessDecisionService</c> не заради шарів. Рішення
/// про доступ — те, що найважче перевірити й найдорожче помилитися; чиста
/// функція дозволяє прогнати всі п'ятнадцять сценаріїв <c>02c §6</c> і
/// <c>tz/07</c> §7.6 за мілісекунди й без бази. Служба лишає собі те, що вміє
/// лише вона: дістати дані.
///
/// ⚠ Перевірка <c>ProjectStatus.Archived</c>/<c>IsArchiving</c> — спільна для
/// ВСІХ чотирьох рішень (<see cref="CanEdit"/>, <see cref="CanSubmit"/>,
/// <see cref="CanApprove"/>, <see cref="CanReopen"/>), одразу після
/// симуляції: архівація — термінальний стан проєкту, і робочий процес має
/// зупинятись так само, як і редагування (<c>tz/07</c> §7.4).
/// </remarks>
public static class EditRules
{
    /// <summary>Чи можна редагувати комірку.</summary>
    /// <param name="profile">Профіль прав користувача.</param>
    /// <param name="context">Умови конкретної комірки.</param>
    /// <returns>Рішення з <b>причиною</b> відмови.</returns>
    public static EditDecision CanEdit(AccessProfile profile, CellAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⚠ Симуляція відхиляє запис ПЕРШОЮ і незалежно від прав того, кого
        // симулюють (D-96). Інакше «подивитися очима» стало б способом
        // зробити зміну від чужого імені.
        if (profile.IsSimulation)
        {
            return EditDecision.Deny(
                EditDenyReason.SimulationReadOnly,
                $"Сеанс симуляції користувача {profile.SimulatedForUserId}.");
        }

        // Далі — від найдешевшої перевірки до найдорожчої, і повертається
        // ПЕРША причина: користувачеві потрібна одна зрозуміла відповідь, а не
        // перелік усього, що не так.
        if (context.ProjectStatus == ProjectStatus.Archived)
        {
            return EditDecision.Deny(EditDenyReason.ProjectArchived);
        }

        if (context.IsArchiving)
        {
            return EditDecision.Deny(EditDenyReason.ArchivingInProgress);
        }

        switch (context.PeriodState)
        {
            case PeriodState.Scheduled:
                return EditDecision.Deny(EditDenyReason.PeriodNotOpenYet);

            // ⚠ Закритий період блокує ВСІХ, включно з Manage (02c A7). Це
            // головна перевірка моделі доступу: якщо вона пропускає, зламана
            // вся модель, і жоден інший тест цього не покаже.
            // ✎ AC-45 (P-1130-ADMIN-LITERAL): крім адміністратора всього — без перевідкриття, зі слідом у журналі безпеки.
            case PeriodState.Closed when !BypassesClosed(profile, context):
                return EditDecision.Deny(EditDenyReason.PeriodClosed);

            default:
                break;
        }

        // ✎ B106: вікно доступу (ФВ-2.16) тут не перевіряється — правку поза вікном відхиляє
        // `PeriodAccessRules.Evaluate` у `AccessDecisionService.Decide` (EditDenyReason.OutOfAccessWindow).

        // ⚠ Grace дає час на правки НЕПОДАНИХ документів, а не право змінити
        // подану форму (D-67). Тому стан аркуша перевіряється незалежно від
        // стану періоду.
        //
        // ✎ P-1201-SUBMIT-LOCK (людина 01.12; скасовує D-442): подане не править ніхто — ні погоджувач, ні власник, ні
        // супервізор. Редагувати — після Reject/Recall/Reopen.
        // fx-submitted-sheet-source-data: values of a source are not an edit of a person (SourceMonthRule).
        switch (context.SheetStatus)
        {
            case DocumentStatus.Submitted when !SourceMonthRule.LetsThrough(profile, context.SheetStatus):
                return EditDecision.Deny(EditDenyReason.DocumentSubmitted);

            case DocumentStatus.Approved:
                return EditDecision.Deny(EditDenyReason.DocumentApproved);

            default:
                break;
        }

        // ✎ D-461: обчислювану комірку можна замінити ручним значенням, лише коли формула це дозволяє (чи комірка вже
        // ручна) І в користувача є окреме проєктне право. Решта перевірок нижче — як для будь-якої комірки.
        // ✎ D-603: комірка, прив'язана до PI, — для людини те саме «обчислене значення» (інтеграція пише її як доти).
        var viaOverride = false;
        var sourced = context.CellIsSourced && !profile.IsIntegrationWriter;
        if (context.ColumnIsComputed || context.CellIsComputed || sourced)
        {
            if (!context.FormulaOverridable
                || !PermissionCheck.IsGrantedIn(profile, OverrideFormulaPermission, context.ProjectId))
            {
                return EditDecision.Deny(EditDenyReason.CalculatedCell);
            }

            viaOverride = true;
        }

        // ✎ P1 06.11: «лише читання» обчислюваної КОЛОНКИ - той самий факт, що й формула; дозвіл ручного значення його
        // перекриває (інакше прапорець формули на HSE401 не діяв). Комірочна формула на колонці вводу (CellIsComputed без
        // ColumnIsComputed) і «лише читання» рядка - як раніше.
        if (context.ColumnIsReadOnly && !(viaOverride && context.ColumnIsComputed))
        {
            return EditDecision.Deny(EditDenyReason.ColumnReadOnly);
        }

        if (context.RowIsReadOnly)
        {
            return EditDecision.Deny(EditDenyReason.RowReadOnly);
        }

        // ⛔ Та сама різниця причин, що в CanSubmit/CanApprove: грант
        // ВІДСУТНІЙ (None, включно із забороною на будь-якому рівні) і грант
        // Є, але нижчий за Write (Read), — різні відповіді для користувача:
        // «просити грант» проти «просити підвищення рівня».
        // ⛔ EA-B (R4): «Заповнено»/«Валідовано» відхиляють ДО гранта — виконавець
        // має побачити причину свого стану, а не «немає права». Стани вище
        // (період, подано, архів, симуляція, readonly) уже відпрацювали (R2).
        if (context.AssignmentLock is EditDenyReason.AssignmentFilled
            or EditDenyReason.AssignmentValidated or EditDenyReason.AssignmentExpired)
        {
            return EditDecision.Deny(context.AssignmentLock);
        }

        // ✎ B75: рядок заблокував інший (власник блокування править і далі, Q1) — ДО гранта, як заборона передачі.
        if (context.RowLockedByOther)
        {
            return EditDecision.Deny(EditDenyReason.RowLocked);
        }

        var effective = Effective(profile, context);

        // ⛔ EA-B (R1): піднімається ЛИШЕ Read → Write, тобто рівно випадок, що
        // без передачі дав би InsufficientGrantLevel (грант є, нижчий за Write,
        // не заборонений, проєкт видимий — усе це вже всередині Effective).
        // None (немає гранта, IsDeny, невидимий проєкт) не піднімається.
        // Піднесення — ДО правил періоду шаблону (їх застосовує служба поверх
        // дозволу), тож вони його перекривають, як і звичайний дозвіл.
        var lifted = false;
        if (context.DelegatedWrite && effective == GrantLevel.Read)
        {
            effective = GrantLevel.Write;
            lifted = true;
        }

        if (effective < GrantLevel.Write)
        {
            if (effective == GrantLevel.None)
            {
                return EditDecision.Deny(EditDenyReason.NoGrant);
            }

            // RC20 D-3: виконавцеві (Read за роллю) в частині, яку йому не передано, потрібна порада «попросіть
            // власника передати», а не «підвищте рівень гранта». Підйом уже відпрацював вище: сюди доходить лише
            // комірка поза його передачами.
            return context.IsAssignmentExecutor
                ? EditDecision.Deny(
                    EditDenyReason.NotAssignedToYou,
                    $"Наявний рівень гранта — {effective}; ця частина документа виконавцеві не передана.")
                : EditDecision.Deny(
                    EditDenyReason.InsufficientGrantLevel,
                    $"Наявний рівень гранта — {effective}; для редагування потрібен {GrantLevel.Write}.");
        }

        // Після гранта: людина без права взагалі бачить NoGrant (вище), а не
        // «передано власником».
        if (context.AssignmentLock == EditDenyReason.LockedByOwner)
        {
            return EditDecision.Deny(EditDenyReason.LockedByOwner);
        }

        var allowed = lifted ? EditDecision.AllowViaAssignment() : EditDecision.Allow();

        return viaOverride ? allowed with { ViaFormulaOverride = true, ViaSourceOverride = sourced } : allowed;
    }

    /// <summary>
    /// ✎ D-461: проєктне право «ручне значення замість формули». Разом із дозволом формули
    /// (<see cref="CellAccessContext.FormulaOverridable"/>) і звичайним правом писати комірку знімає
    /// <see cref="EditDenyReason.CalculatedCell"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Право проєктне й звужуване (<c>PermissionScopes.Narrowable</c>): перевіряється через
    /// <see cref="PermissionCheck.IsGrantedIn"/> у проєкті документа (храповик ФВ-6.8).
    /// </remarks>
    public const string OverrideFormulaPermission = "Document.OverrideFormula";

    /// <summary>
    /// Проєктне право, що разом із рівнем <see cref="GrantLevel.Write"/> дає
    /// подання аркуша (D-285, варіант B′).
    /// </summary>
    public const string SubmitRightPermission = "Document.Submit";

    /// <summary>
    /// Чи вистачає повноважень на подання за ефективним рівнем гранта й правом
    /// у проєкті документа: <c>effective &gt;= Submit</c> АБО
    /// (<c>effective &gt;= Write</c> І <see cref="SubmitRightPermission"/> у проєкті).
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="effective">Ефективний рівень гранта на аркуш (<see cref="Effective"/>).</param>
    /// <remarks>
    /// ⛔ Єдине місце цього правила: його читають і <see cref="CanSubmit"/>, і
    /// відкликання подання (<c>RecallSheetHandler</c>) — відкликання не має
    /// вимагати від автора більше, ніж подання. Право ПРОЄКТНЕ й не звужуване
    /// (<c>PermissionScopes.Narrowable</c> його не містить), тож перевіряється
    /// через <see cref="PermissionCheck.IsGrantedIn"/> (= <c>Has(code, projectId)</c>;
    /// храповик ФВ-6.8 забороняє голе <c>profile.Has(</c>) у проєкті документа,
    /// а не глобально. Заборона на ресурс уже в <paramref name="effective"/>
    /// (<see cref="GrantLevel.None"/>): право її не обходить.
    /// </remarks>
    internal static bool MeetsSubmit(AccessProfile profile, int projectId, GrantLevel effective)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return effective >= GrantLevel.Submit
               || (effective >= GrantLevel.Write
                   && PermissionCheck.IsGrantedIn(profile, SubmitRightPermission, projectId));
    }

    /// <summary>Whether the person may submit in this place, and so recall what they have submitted.</summary>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="context">Conditions of the sheet, without a table and a column.</param>
    /// <remarks>
    /// ⛔ F384: the level Write and the permission to submit come from the same side. An entry in place of the owner gives Submit where the owner may
    /// submit; where it gives only Write, a permission of the person's own does not complete it, unless they have Write here without the entry:
    /// by a role of their own, or as the executor of the sheet.
    /// </remarks>
    public static bool MeetsSubmit(AccessProfile profile, CellAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var level = Effective(profile, context);
        return MeetsSubmit(profile, context.ProjectId, level)
               && (level >= GrantLevel.Submit
                   || profile.StandInFor(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId) is null
                   || Effective(profile.WithoutStandIns(), context) >= GrantLevel.Write);
    }

    /// <summary>Чи можна подати аркуш на погодження.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша.</param>
    /// <param name="hasBlockingErrors">Чи є незакриті помилки валідації.</param>
    public static EditDecision CanSubmit(AccessProfile profile, CellAccessContext context, bool hasBlockingErrors)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.IsSimulation)
        {
            return EditDecision.Deny(EditDenyReason.SimulationReadOnly);
        }

        if (profile.IsIntegrationWriter)
        {
            return IntegrationIsNotAWorkflowActor("подання");
        }

        if (context.ProjectStatus == ProjectStatus.Archived)
        {
            return EditDecision.Deny(EditDenyReason.ProjectArchived);
        }

        if (context.IsArchiving)
        {
            return EditDecision.Deny(EditDenyReason.ArchivingInProgress);
        }

        // ⛔ D-441 (AN-128): подати можна лише період у стані Open або Grace. Доти відмова стояла лише
        // на Closed, і ще не відкритий (Scheduled) період — зокрема відсутній, який `BuildContextAsync`
        // трактує як Scheduled, — подавався: аркуш ішов на погодження раніше, ніж у нього можна було
        // ввести хоч одне число (`CanEdit` той самий Scheduled відхиляє тією самою причиною).
        switch (context.PeriodState)
        {
            case PeriodState.Scheduled:
                return EditDecision.Deny(EditDenyReason.PeriodNotOpenYet);

            case PeriodState.Closed when !BypassesClosed(profile, context):
                return EditDecision.Deny(EditDenyReason.PeriodClosed);

            default:
                break;
        }

        if (context.SheetStatus is DocumentStatus.Submitted or DocumentStatus.Approved)
        {
            return EditDecision.Deny(
                context.SheetStatus == DocumentStatus.Submitted
                    ? EditDenyReason.DocumentSubmitted
                    : EditDenyReason.DocumentApproved);
        }

        // ⚠ Подання потребує рівня Submit, а не Write: право заповнювати і
        // право відповідати за подане — різні повноваження (02c A11).
        // ✎ D-285 (варіант B′): рівень Write СКЛАДАЄ цю вимогу лише разом із
        // проєктним правом `Document.Submit` (`SubmitRightPermission`) у
        // проєкті документа — див. `MeetsSubmit`. Сам по собі Write подання
        // не дає, а право без рівня Write нічого не підіймає.
        //
        // ⛔ Грант ВІДСУТНІЙ (None) і грант Є, але закороткий, — дві різні
        // причини відмовити, і до цього обидві поверталися як NoGrant.
        // Користувачеві з рівнем View/Write це читалося як «у вас немає
        // жодного доступу», хоча насправді доступ є — бракує саме рівня
        // Submit, і дія користувача інша: просити підвищення гранта, а не
        // грант із нуля.
        if (!MeetsSubmit(profile, context))
        {
            var effective = Effective(profile, context);
            return effective == GrantLevel.None
                ? EditDecision.Deny(EditDenyReason.NoGrant)
                : EditDecision.Deny(
                    EditDenyReason.InsufficientGrantLevel,
                    $"Наявний рівень гранта — {effective}; для подання потрібен {GrantLevel.Submit} "
                    + $"(або {GrantLevel.Write} з правом {SubmitRightPermission}).");
        }

        return hasBlockingErrors
            ? EditDecision.Deny(EditDenyReason.BusinessRule, "Є незакриті помилки валідації.")
            : EditDecision.Allow();
    }

    /// <summary>Чи можна затвердити аркуш.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша.</param>
    /// <param name="requiredRoleId">
    /// Роль ПОТОЧНОГО кроку маршруту погодження (<c>ФВ-5.17</c>);
    /// <c>null</c> — маршруту немає, і затвердження одноетапне.
    /// </param>
    /// <param name="alternativeRoleId">
    /// ✎ B155: роль, що ТЕЖ задовольняє крок (вбудований загальний <c>Approver</c> для кроку маршруту шаблону);
    /// <c>null</c> — лише роль кроку.
    /// </param>
    public static EditDecision CanApprove(
        AccessProfile profile, CellAccessContext context, int? requiredRoleId = null, int? alternativeRoleId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.IsSimulation)
        {
            return EditDecision.Deny(EditDenyReason.SimulationReadOnly);
        }

        if (profile.IsIntegrationWriter)
        {
            return IntegrationIsNotAWorkflowActor("затвердження");
        }

        if (context.ProjectStatus == ProjectStatus.Archived)
        {
            return EditDecision.Deny(EditDenyReason.ProjectArchived);
        }

        if (context.IsArchiving)
        {
            return EditDecision.Deny(EditDenyReason.ArchivingInProgress);
        }

        // Затверджувати можна лише подане: затвердження чернетки означало б,
        // що ніхто не заявив її готовою.
        if (context.SheetStatus != DocumentStatus.Submitted)
        {
            return EditDecision.Deny(
                EditDenyReason.BusinessRule, $"Аркуш у стані {context.SheetStatus}, а не Submitted.");
        }

        // ✎ P-1129-ACCESS-QZ/-SUPER: у режимі власника погоджує ВЛАСНИК документа (і власні дані теж) або
        // суперкористувач погодження; маршрут і роль Approver не питаються, поріг Approve не застосовується.
        if (profile.IsOwnerScoped(context.ProjectId))
        {
            return OwnerModeDecision(profile, context, "затвердити");
        }

        // ⛔ Роль кроку перевіряється НА ДОДАЧУ до гранта, а не замість нього.
        // Маршрут каже «чия черга», грант — «чи має ця людина право на цей
        // проєкт узагалі»; замінити друге першим означало б, що додавання
        // ролі в маршрут роздає доступ до чужих проєктів.
        //
        // ⚠ Параметр необов'язковий, і за замовчуванням поведінка **не
        // змінюється**: маршрутів у seed немає, система без них працює як
        // раніше, і жоден наявний тест затвердження не правився.
        // ⚠ Роль — чинна в ЦЬОМУ проєкті (ФВ-6.14): роль з областю «проєкт A»
        // не робить людину учасником маршруту проєкту B.
        // ⚠ D-214: роль, звужена аркушами чи періодами, — учасник маршруту лише
        // на своєму аркуші у своєму періоді.
        if (requiredRoleId is { } roleId && !HoldsStepRole(profile, context, roleId, alternativeRoleId))
        {
            return EditDecision.Deny(
                EditDenyReason.NoGrant,
                $"Крок маршруту погодження вимагає ролі {StepRoles(roleId, alternativeRoleId)}; зараз черга не ваша.");
        }

        // ⛔ Та сама різниця причин, що в CanSubmit вище: грант ВІДСУТНІЙ і
        // грант Є, але нижчий за Approve, — не одне й те саме для
        // користувача, який читає відмову.
        var effective = Effective(profile, context);
        if (effective < GrantLevel.Approve)
        {
            return effective == GrantLevel.None
                ? EditDecision.Deny(EditDenyReason.NoGrant)
                : EditDecision.Deny(
                    EditDenyReason.InsufficientGrantLevel,
                    $"Наявний рівень гранта — {effective}; для затвердження потрібен {GrantLevel.Approve}.");
        }

        return EditDecision.Allow();
    }

    /// <summary>Чи можна повернути поданий/затверджений аркуш у <c>Draft</c>.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша.</param>
    /// <remarks>
    /// ⛔ Q-173 (аудит фази 2, авторизація). Поріг — <see cref="GrantLevel.Approve"/>,
    /// не <see cref="GrantLevel.Write"/>: <c>ApprovalState.Reopen</c> скасовує і
    /// <c>Submitted</c>, і <c>Approved</c> — скасувати затвердження має право
    /// той, хто має право його дати, не менше.
    /// </remarks>
    /// <param name="requiredRoleId">
    /// ⛔ P2-4: роль кроку маршруту (<c>Submitted</c> — поточний крок, <c>Approved</c> — останній); <c>null</c> —
    /// маршруту немає. Перевірка така сама, як у <see cref="CanApprove"/>: хто не в черзі погодження, не повертає
    /// аркуш поза нею лише завдяки наданню рівня <c>Approve</c>.
    /// </param>
    /// <param name="alternativeRoleId">✎ B155: як у <see cref="CanApprove"/> — те саме правило кроку.</param>
    public static EditDecision CanReopen(
        AccessProfile profile, CellAccessContext context, int? requiredRoleId = null, int? alternativeRoleId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.IsSimulation)
        {
            return EditDecision.Deny(EditDenyReason.SimulationReadOnly);
        }

        if (profile.IsIntegrationWriter)
        {
            return IntegrationIsNotAWorkflowActor("повернення в роботу");
        }

        if (context.ProjectStatus == ProjectStatus.Archived)
        {
            return EditDecision.Deny(EditDenyReason.ProjectArchived);
        }

        if (context.IsArchiving)
        {
            return EditDecision.Deny(EditDenyReason.ArchivingInProgress);
        }

        if (context.SheetStatus is not (DocumentStatus.Submitted or DocumentStatus.Approved))
        {
            return EditDecision.Deny(
                EditDenyReason.BusinessRule, $"Аркуш у стані {context.SheetStatus}, а не Submitted/Approved.");
        }

        // ✎ P-1129-ACCESS: у режимі власника повертає в роботу той, хто погоджує, — власник або суперкористувач.
        if (profile.IsOwnerScoped(context.ProjectId))
        {
            return InPlaceOfOwnerReopens(profile, context) ?? OwnerModeDecision(profile, context, "повернути в роботу");
        }

        // ⛔ P2-4: роль кроку — НА ДОДАЧУ до гранта, як у CanApprove (ролі з областю/звуженням — теж ті самі).
        if (requiredRoleId is { } roleId && !HoldsStepRole(profile, context, roleId, alternativeRoleId))
        {
            return EditDecision.Deny(
                EditDenyReason.NoGrant,
                $"Крок маршруту погодження вимагає ролі {StepRoles(roleId, alternativeRoleId)}; повернути аркуш у роботу може лише учасник маршруту.");
        }

        // ⛔ Та сама різниця причин, що в CanApprove: грант ВІДСУТНІЙ і грант
        // Є, але нижчий за Approve, — не одне й те саме для користувача.
        var effective = Effective(profile, context);
        if (effective < GrantLevel.Approve)
        {
            return effective == GrantLevel.None
                ? EditDecision.Deny(EditDenyReason.NoGrant)
                : EditDecision.Deny(
                    EditDenyReason.InsufficientGrantLevel,
                    $"Наявний рівень гранта — {effective}; для повернення в роботу потрібен {GrantLevel.Approve}.");
        }

        return EditDecision.Allow();
    }

    /// <summary>
    /// ⛔ The one rule of returning a sheet for editing in place of the owner: a submitted one - who could submit it; an approved one -
    /// only who may approve as well (decided on 31.12.2026). The refusal has a reason of its own, for the page to say who can.
    /// </summary>
    /// <param name="profile">The person.</param>
    /// <param name="context">Conditions of a submitted or an approved sheet.</param>
    /// <returns><c>null</c> - this rule has nothing to say: the person does not work here in place of the owner, or may return it anyway.</returns>
    private static EditDecision? InPlaceOfOwnerReopens(AccessProfile profile, CellAccessContext context)
    {
        var sheet = context with { TableDefId = 0, ColumnDefId = 0 };
        if (profile.StandInFor(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId) is not { } standIn
            || standIn.LevelAt(sheet) < GrantLevel.Submit
            || Effective(profile, sheet) < GrantLevel.Submit)
        {
            return null;
        }

        // Who approves by a role of their own returns an approved sheet by that role alone: it needs the permission to return as well. Otherwise the
        // entry would open an approved sheet to somebody whom neither the role nor the entry lets do it.
        if (IsOwnerModeApprover(profile, context)
            && (context.SheetStatus == DocumentStatus.Submitted
                || PermissionCheck.IsGrantedIn(profile, Workflow.ReopenDocumentHandler.Permission, context.ProjectId)))
        {
            return null;
        }

        return context.SheetStatus == DocumentStatus.Submitted
            ? EditDecision.Allow()
            : standIn.MayApprove
                ? null
                : EditDecision.Deny(EditDenyReason.StandInMayNotReopenApproved);
    }

    /// <summary>
    /// ✎ B155: ЄДИНЕ правило «профіль — учасник кроку маршруту» для затвердження й повернення в роботу: роль кроку АБО
    /// альтернативна (загальний <c>Approver</c> на кроці маршруту шаблону), чинна в цьому проєкті, аркуші й періоді.
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша.</param>
    /// <param name="roleId">Роль кроку.</param>
    /// <param name="alternativeRoleId">Альтернативна роль; <c>null</c> — немає.</param>
    public static bool HoldsStepRole(AccessProfile profile, CellAccessContext context, int roleId, int? alternativeRoleId)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var held = profile.RoleIdsAt(context.ProjectId, context.SheetCode, context.Period);
        // ✎ AC-45: адміністратор усього погоджує на будь-якому кроці — обхід ролі кроку, зі слідом.
        return held.Contains(roleId)
               || (alternativeRoleId is { } alternative && held.Contains(alternative))
               || profile.Bypasses(AdminBypassKind.StepRole, context.ProjectId, context.SheetDefId, context.Period);
    }

    /// <summary>✎ AC-45: закритий період цього рішення обходить адміністратор усього (зі слідом).</summary>
    private static bool BypassesClosed(AccessProfile profile, CellAccessContext context)
        => profile.Bypasses(AdminBypassKind.ClosedPeriod, context.ProjectId, context.SheetDefId, context.Period);

    /// <summary>
    /// ✎ P-1129-ACCESS (10-v2.3): погоджувач документа в режимі власника — проєкт <see cref="AccessProfile.IsOwnerScoped"/>,
    /// аркуш не заборонений і документ видимий (<see cref="Effective"/> ≠ <c>None</c>; поріг рівня НЕ застосовується —
    /// власник із грантом Submit затверджує), і (власник документа АБО <see cref="AccessProfile.ApprovesAnyIn"/>).
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша (з <see cref="CellAccessContext.DocumentOwnerUserId"/>).</param>
    /// <remarks>
    /// ⛔ Учасник документа (надання будь-якого рівня, зокрема Approve) НЕ погоджує (R4 = ні): умова — власність або
    /// право суперкористувача, а не рівень. Невідомий власник — не власник (закрито). Legacy — завжди <c>false</c>.
    /// </remarks>
    public static bool IsOwnerModeApprover(AccessProfile profile, CellAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.IsOwnerScoped(context.ProjectId) || profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return false;
        }

        var isOwner = context.DocumentOwnerUserId is { } owner && owner == profile.UserId;
        var mayApprove = isOwner || profile.ApprovesAt(context.ProjectId, context.SheetCode, context.Period);

        // In place of the owner, where the entry says so and the owner sees the sheet. ⛔ Never the month the person is the executor of.
        if (!mayApprove
            && !context.WorksOnSheetAsParticipant
            && profile.StandInFor(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId) is { MayApprove: true } standIn)
        {
            mayApprove = standIn.LevelAt(context with { TableDefId = 0, ColumnDefId = 0 }) != GrantLevel.None;
        }

        if (!mayApprove)
        {
            return false;
        }

        // ⛔ AC-17: суперкористувач, який є виконавцем аркуша, свою роботу не погоджує (власник — погоджує й власні дані, QZ).
        // ✎ AC-44/AC-45: адміністратора всього це не обмежує («права на все») — обхід зі слідом.
        // ✎ P-1201-DEPUTY (AC-3): заступник погоджує й дані, які вніс чи подав сам, — як власник, замість якого діє.
        if (!isOwner
            && context.WorksOnSheetAsParticipant
            && !profile.ActsAsDeputyAt(context.ProjectId, context.SheetCode, context.Period)
            && !profile.Bypasses(AdminBypassKind.OwnWork, context.ProjectId, context.SheetDefId, context.Period))
        {
            return false;
        }

        return Effective(profile, context with { TableDefId = 0, ColumnDefId = 0 }) != GrantLevel.None;
    }

    /// <summary>
    /// Рівень, якого рішення погодження вимагає у службових передумовах (D-442, повернення в роботу): Legacy —
    /// <see cref="Effective"/> ≥ <c>Approve</c>; режим власника — <see cref="IsOwnerModeApprover"/>.
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="context">Умови аркуша.</param>
    public static bool ReachesApproval(AccessProfile profile, CellAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.IsOwnerScoped(context.ProjectId)
            ? IsOwnerModeApprover(profile, context)
            : Effective(profile, context with { TableDefId = 0, ColumnDefId = 0 }) >= GrantLevel.Approve;
    }

    private static EditDecision OwnerModeDecision(AccessProfile profile, CellAccessContext context, string action)
        => IsOwnerModeApprover(profile, context)
            ? EditDecision.Allow()
            : EditDecision.Deny(
                EditDenyReason.NoGrant,
                $"У проєкті з режимом власника {action} може лише власник документа або суперкористувач погодження.");

    private static string StepRoles(int roleId, int? alternativeRoleId)
        => alternativeRoleId is { } alternative && alternative != roleId
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{roleId} або {alternative}")
            : roleId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Відмова інтеграції в дії робочого процесу.</summary>
    /// <param name="action">Назва дії для подробиці.</param>
    /// <remarks>
    /// ⛔ Окремо й ДО гранта, а не «через» <see cref="Effective"/> (там у
    /// інтеграції <c>Write</c>, нижче порога цих дій): поріг — властивість
    /// рівнів, яку можна переставити, а відповідальність за звіт перед
    /// перевіряльником — ні. Подати, затвердити чи повернути може лише людина.
    /// </remarks>
    private static EditDecision IntegrationIsNotAWorkflowActor(string action)
        => EditDecision.Deny(
            EditDenyReason.NoGrant,
            $"Технічний запис інтеграції лише пише значення збору; {action} — дія людини.");

    /// <summary>Чи бачить профіль ресурс документа (аркуш, таблицю, колонку) — S6.</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="columnDefId">Колонка; <c>0</c> — рішення про таблицю цілком.</param>
    /// <remarks>
    /// ⛔ S6 (enterprise-аудит безпеки, 2026-09-28). Читання дивилося лише на
    /// рівень ПРОЄКТУ (<c>CanReadDocumentAsync</c>), і <c>IsDeny</c> на аркуш,
    /// таблицю чи колонку лише сірив редагування: значення віддавав і зріз, і
    /// порівняння версій. ФВ-6.6 — «<c>IsDeny</c> виграє завжди, на будь-якому
    /// рівні» — стосується рівня доступу загалом, а не лише запису.
    ///
    /// ⚠ Те саме формулювання, що й для запису (<see cref="Effective"/>), лише з
    /// порогом <see cref="GrantLevel.Read"/>: друга копія правила «заборона →
    /// найдрібніший грант → проєкт» розійшлася б із першою на першій же правці.
    /// Стан періоду, аркуша й колонки тут НЕ беруть участі — закрите й подане
    /// лишаються видимими.
    /// </remarks>
    public static bool CanRead(AccessProfile profile, int projectId, int sheetDefId, int tableDefId, int columnDefId)
        => CanReadIn(profile, projectId, sheetDefId, sheetCode: null, tableDefId, columnDefId, period: null);

    /// <summary>Те саме, з кодом аркуша й періодом — для ролей, звужених ними (D-214).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — невідомий.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="columnDefId">Колонка; <c>0</c> — рішення про таблицю цілком.</param>
    /// <param name="period">Період; <c>null</c> — рішення не про період.</param>
    /// <param name="participation">
    /// D-443: рівень, який у цій області дають надання учасника документа (<see cref="CellAccessContext.ParticipationLevel"/>);
    /// за замовчуванням — жодного.
    /// </param>
    /// <remarks>
    /// ⛔ Без власника документа: у проєкті режиму власника рольові гранти тут НЕ діють (лише надання). Шлях, що знає
    /// документ, кличе перевантаження з <c>documentOwnerUserId</c>; цей лишено для рішень рівня проєкту (сторож
    /// <c>OwnerAwareAccessContextTests</c> тримає перелік викликачів).
    /// </remarks>
    public static bool CanReadIn(
        AccessProfile profile, int projectId, int sheetDefId, string? sheetCode, int tableDefId, int columnDefId,
        PeriodKey? period, GrantLevel participation = GrantLevel.None)
        => CanReadIn(
            profile, projectId, sheetDefId, sheetCode, tableDefId, columnDefId, period, participation, documentOwnerUserId: null, documentId: null);

    /// <summary>Те саме з власником документа (режим власника, P-1129-ACCESS).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — невідомий.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="columnDefId">Колонка; <c>0</c> — рішення про таблицю цілком.</param>
    /// <param name="period">Період; <c>null</c> — рішення не про період.</param>
    /// <param name="participation">Рівень надань учасника в області рішення.</param>
    /// <param name="documentOwnerUserId">Власник документа; <c>null</c> — невідомий (у режимі власника — закрито).</param>
    /// <param name="documentId">The document itself (<see cref="CellAccessContext.DocumentId"/>); <c>null</c> - not known.</param>
    /// <param name="columnMonth">Місяць місячної колонки (<see cref="CellAccessContext.ColumnMonth"/>); <c>null</c> — не місячна.</param>
    public static bool CanReadIn(
        AccessProfile profile, int projectId, int sheetDefId, string? sheetCode, int tableDefId, int columnDefId,
        PeriodKey? period, GrantLevel participation, int? documentOwnerUserId, long? documentId, byte? columnMonth = null)
        => Effective(profile, default(CellAccessContext) with
        {
            ProjectId = projectId,
            SheetDefId = sheetDefId,
            TableDefId = tableDefId,
            ColumnDefId = columnDefId,
            SheetCode = sheetCode,
            Period = period,
            ParticipationLevel = participation,
            DocumentOwnerUserId = documentOwnerUserId,
            DocumentId = documentId,
            ColumnMonth = columnMonth,
        }) >= GrantLevel.Read;

    /// <summary>
    /// Ефективний рівень: найдрібніший оголошений рівень перемагає, заборона —
    /// завжди.
    /// </summary>
    /// <remarks>
    /// ⚠ Дві різні речі в одному місці:
    /// <list type="number">
    /// <item><b>Заборона виграє на будь-якому рівні</b> (ФВ-6.6). Deny на
    /// проєкті перекриває Manage на аркуші — це свідома жорсткість:
    /// альтернатива «конкретніший виграє» дає доступ, який ніхто не може
    /// пояснити.</item>
    /// <item><b>Дозвіл береться з найдрібнішого оголошеного рівня</b>: грант на
    /// колонку перекриває грант на таблицю. Саме так звужують права точково —
    /// інакше довелося б переоформлювати весь проєкт заради однієї колонки.</item>
    /// </list>
    /// </remarks>
    public static GrantLevel Effective(AccessProfile profile, CellAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var scopes = new (ResourceKind Kind, int Id)[]
        {
            (ResourceKind.Project, context.ProjectId),
            (ResourceKind.Sheet, context.SheetDefId),
            (ResourceKind.Table, context.TableDefId),
            (ResourceKind.Column, context.ColumnDefId),
        };

        // ⛔ ФВ-6.14: гранти й заборони ролей з областю дії — лише з ЦЬОГО
        // проєкту (див. `AccessProfile.Scoped`). Заборона ролі з областю діє
        // лише в її області, але там — так само «виграє завжди».
        profile.Scoped.TryGetValue(context.ProjectId, out var scoped);

        // ⛔ D-214: ролі, звужені аркушами чи періодами, — лише ті шари, чия
        // область містить аркуш і період рішення. Поза ними роль для цього
        // рішення не існує: ні її грантів, ні її заборон.
        var layers = scoped is null || scoped.Narrowed.Count == 0
            ? []
            : scoped.Narrowed.Where(l => l.AppliesTo(context.SheetCode, context.Period)).ToList();

        foreach (var (kind, id) in scopes)
        {
            var key = $"{kind}:{id}";
            if (profile.Denies.Contains(key)
                || (scoped is not null && scoped.Denies.Contains(key))
                || layers.Exists(l => l.Denies.Contains(key)))
            {
                return GrantLevel.None;
            }
        }

        // ⛔ Інтеграція: `Write` — і рівно `Write`, ПІСЛЯ заборон. Сюди рішення
        // доходить лише тоді, коли всі заборони комірки (закритий період,
        // поданий/затверджений аркуш, обчислювана чи readonly колонка, вікно
        // доступу) уже пропустили — у `CanEdit` рівень рахується ОСТАННІМ, а
        // правила періоду (`PeriodAccessRules`) застосовує служба поверх
        // дозволу. Явна заборона на ресурс (`IsDeny` вище) діє й на інтеграцію:
        // це спосіб адміністратора вимкнути запис збору в конкретний проєкт.
        //
        // ⚠ Не вище за `Write`, навіть якщо в запису є ширший грант: подання,
        // затвердження й повернення в роботу — дії людини.
        if (profile.IsIntegrationWriter)
        {
            return GrantLevel.Write;
        }

        // ✎ P-1130-ADMIN-ALL/-LITERAL (AC-44, AC-45): адміністратор усього — Manage скрізь (Legacy і режим власника). Дрібніші
        // гранти його не знижують; оголошені заборони вже порожні в `Denies`/`Scoped`, знята — лишає слід.
        if (profile.AdministersAll)
        {
            profile.NoteBypassedDeny(
                context.ProjectId, scopes.Select(s => $"{s.Kind}:{s.Id}"), context.SheetDefId, context.SheetCode, context.Period);
            return GrantLevel.Manage;
        }

        // ⛔ S2 (enterprise-аудит безпеки, 2026-09-28). Грант на аркуш, таблицю
        // чи колонку діє ЛИШЕ в проєкті, який користувач бачить (грант на
        // проєкт ≥ Read). Причина — модель даних, а не смак: `SheetDefId`,
        // `TableDefId`, `ColumnDefId` — ідентифікатори ВЕРСІЇ ШАБЛОНУ, а версію
        // ділять усі проєкти шаблону (клон копіює `TemplateVersionId`), і в
        // `sec.ResourceGrant` немає `ProjectId`. Без цієї умови `Sheet:S =
        // Approve`, виданий «для проєкту A», затверджував той самий аркуш у
        // проєкті B, на який у людини не було жодного гранта.
        //
        // ⚠ Звужує, а не розширює: дрібніший грант і далі може ЗНИЗИТИ рівень
        // проєкту (колонка Read під проєктом Manage) чи ПІДНЯТИ його (аркуш
        // Approve під проєктом Read) — але лише всередині видимого проєкту.
        // Той самий поріг, що й `CanReadDocumentAsync`: невидимий документ не
        // може бути редагованим.
        //
        // ⚠ Прив'язати грант до КОНКРЕТНОГО проєкту (а не до «будь-якого
        // видимого») без колонки `ProjectId` у гранті неможливо — це окрема
        // зміна схеми.
        //
        // ⚠ D-214: грант на проєкт від звуженої ролі відкриває проєкт лише в
        // межах її аркушів і періодів — тобто лише тоді, коли її шар діє тут.
        // ✎ P-1129-ACCESS (10-v2.1): режим власника — рольові гранти діють лише у ВЛАСНОМУ документі або з правом
        // `Document.ViewAll`; інакше (зокрема власник невідомий) — рівно рівень надання учасника, як у документа без
        // ролі на проєкт. Заборони вище вже відпрацювали й перемагають і власника, і надання.
        var ownerScoped = profile.IsOwnerScoped(context.ProjectId);

        // ✎ P-1201-LIMITS: звужена роль заступника чи супервізора лише ДОДАЄ свій рівень у своїй області (максимум) — як надання
        // учасника: власного доступу людини не знімає й власних її грантів у чужих документах не вмикає (AC-2).
        if (ownerScoped)
        {
            var added = profile.DocumentRoleLevelAt(
                context.ProjectId, context.SheetCode, context.Period, context.ColumnMonth, context.OwnRightsOnly,
                [
                    $"{ResourceKind.Column}:{context.ColumnDefId}", $"{ResourceKind.Table}:{context.TableDefId}",
                    $"{ResourceKind.Sheet}:{context.SheetDefId}",
                ]);
            if (added > context.ParticipationLevel)
            {
                context = context with { ParticipationLevel = added };
            }
        }

        // In place of the owner: at most what the owner has here now. It only adds, like the two above; the bans of the person's own roles
        // have been asked already. What one may hand on to others is asked with OwnRightsOnly, and this is not one's own.
        if (ownerScoped && !context.OwnRightsOnly
            && profile.StandInFor(context.ProjectId, context.DocumentOwnerUserId, context.DocumentId)?.LevelAt(context) is { } inPlace
            && inPlace > context.ParticipationLevel)
        {
            context = context with { ParticipationLevel = inPlace };
        }

        if (ownerScoped && !profile.RoleGrantsApplyIn(context.ProjectId, context.DocumentOwnerUserId))
        {
            return context.ParticipationLevel;
        }

        var projectKey = $"{ResourceKind.Project}:{context.ProjectId}";
        var projectVisible =
            (profile.Grants.TryGetValue(projectKey, out var projectLevel) && projectLevel >= GrantLevel.Read)
            || layers.Exists(l => l.Grants.TryGetValue(projectKey, out var layerLevel) && layerLevel >= GrantLevel.Read);

        // ✎ D-443: учасник документа без ролі на проєкт — рівно рівень надання в області рішення (документ йому
        // видимий наданням, а не проєктом). Заборони вище вже відпрацювали: сюди доходить лише незаборонене.
        // ✎ P-1201-DEPUTY: заступник власника заповнює й подає документ без рольового гранта — рівень Submit. Заборони вище вже
        // відпрацювали. Без гранта на проєкт — рівно Submit (гранти на аркуш, видані для іншого проєкту, тут не діють, S2).
        var deputy = ownerScoped && !context.OwnRightsOnly && profile.ActsAsDeputyIn(context.ProjectId);

        if (!projectVisible)
        {
            if (deputy)
            {
                return context.ParticipationLevel > GrantLevel.Submit ? context.ParticipationLevel : GrantLevel.Submit;
            }

            // ✎ P-1129-ACCESS (B1): носій `Document.ViewAll` у режимі власника читає документи проєкту й без гранта
            // (суперкористувач діє в нових проєктах без налаштувань) — базовий рівень Read; надання лише розширює.
            if (ownerScoped && PermissionCheck.IsGrantedIn(profile, AccessProfile.ViewAllPermission, context.ProjectId))
            {
                return context.ParticipationLevel > GrantLevel.Read ? context.ParticipationLevel : GrantLevel.Read;
            }

            return context.ParticipationLevel;
        }

        // Від найдрібнішого до найширшого: перший оголошений і виграє. На
        // одному рівні гранти ролей без області, з областю цього проєкту й
        // звужених шарів, що діють тут, складаються так само, як дві ролі без
        // області, — ширший рівень.
        for (var i = scopes.Length - 1; i >= 0; i--)
        {
            var (kind, id) = scopes[i];
            var key = $"{kind}:{id}";
            var found = profile.Grants.TryGetValue(key, out var level);

            if (scoped is not null && scoped.Grants.TryGetValue(key, out var scopedLevel))
            {
                level = found && level > scopedLevel ? level : scopedLevel;
                found = true;
            }

            foreach (var layer in layers)
            {
                if (layer.Grants.TryGetValue(key, out var layerLevel))
                {
                    level = found && level > layerLevel ? level : layerLevel;
                    found = true;
                }
            }

            // ✎ P-1201-DEPUTY: на рівні ПРОЄКТУ, тож дрібніший грант і далі точково звужує.
            if (deputy && kind == ResourceKind.Project && (!found || level < GrantLevel.Submit))
            {
                level = GrantLevel.Submit;
                found = true;
            }

            if (found)
            {
                // ✎ D-443: надання учасника лише РОЗШИРЮЄ рівень ролей (максимум), ніколи не звужує.
                return level > context.ParticipationLevel ? level : context.ParticipationLevel;
            }
        }

        return context.ParticipationLevel;
    }
}
