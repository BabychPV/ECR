using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// Звітний період. Стан — **збережене значення**, яке рахує
/// <c>PeriodStateJob</c>, а не функція від <c>now()</c> у запиті (ФВ-1.12).
/// </summary>
public sealed class Period : Entity<int>
{
    private Period() { }

    public Period(int projectId, PeriodKey periodKey, byte sequence, DateOnly start, DateOnly end)
    {
        ProjectId = projectId;
        PeriodKeyValue = periodKey.Value;
        Sequence = sequence;
        PeriodStart = start;
        PeriodEnd = end;
        State = PeriodState.Scheduled;
    }

    public int ProjectId { get; private set; }

    /// <summary><c>Year*100 + Sequence</c> — ключ партиціонування (R-A6).</summary>
    public int PeriodKeyValue { get; private set; }

    public byte Sequence { get; private set; }
    public DateOnly PeriodStart { get; private set; }
    public DateOnly PeriodEnd { get; private set; }
    public PeriodState State { get; private set; }

    /// <summary>Обчислені межі — денормалізація, щоб перевірка доступу не рахувала offsets щоразу.</summary>
    public DateTime ComputedOpenAt { get; private set; }
    public DateTime ComputedGraceAt { get; private set; }
    public DateTime ComputedCloseAt { get; private set; }

    /// <summary>Тимчасове відкриття адміністратором.</summary>
    public DateTime? ReopenedUntil { get; private set; }
    public string? ReopenReason { get; private set; }
    public DateTime StateChangedAt { get; private set; }

    /// <summary>Ключ періоду як значеннєвий тип.</summary>
    public PeriodKey Key => new(PeriodKeyValue);

    /// <summary>Чи дозволене редагування в поточному стані.</summary>
    public bool AllowsEditing => State is PeriodState.Open or PeriodState.Grace;

    /// <summary>Чи є зміна пізньою — потребує позначки <c>IsLateEdit</c> (D-70).</summary>
    public bool IsLateEditWindow => State == PeriodState.Grace;

    /// <summary>Перераховує межі за політикою в поясі майданчика.</summary>
    /// <param name="policy">Політика зі зсувами відкриття, grace і жорсткого закриття.</param>
    /// <param name="siteTimeZone">Пояс майданчика.</param>
    /// <remarks>
    /// ⚠ Межі рахуються в ПОЯСІ МАЙДАНЧИКА, а не в UTC (D-68). «Останній день
    /// періоду» для користувача закінчується опівночі його часу; у UTC це вже
    /// наступна доба, і період закрився б на кілька годин раніше, ніж усі
    /// очікують — рівно тоді, коли всі дозаповнюють форми.
    /// </remarks>
    public void RecomputeBoundaries(PeriodPolicy policy, TimeZoneInfo siteTimeZone)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(siteTimeZone);

        ComputedOpenAt = ToUtc(PeriodStart.AddDays(policy.OpenOffsetDays), siteTimeZone);

        // ⛔ UI-аудит, lane 2 (Q-337): `policy.GraceOffsetDays` рахувався,
        // валідувався (`CK_PP_Order`: grace <= hard-close) і показувався в
        // адмінці — і НІДЕ не читався тут. `ComputedGraceAt` завжди був
        // `PeriodEnd + 1` буквально, тож період переходив у `Grace`
        // (позначка пізньої правки, `IsLateEditWindow`) наступного ж дня
        // після номінального кінця НЕЗАЛЕЖНО від налаштованого пільгового
        // строку (типово 15 днів) — параметр був мертвим кодом, а сторінка
        // Periods показувала «Grace until», що завжди збігалося з межею
        // наступного календарного періоду і не мало жодного зв'язку з
        // «+15». Формула нижче — той самий приклад, що й `ComputedCloseAt`
        // рядком нижче (`PeriodEnd.AddDays(N)` напряму, без прихованого
        // +1): узгоджено з `CK_PP_Order`, де grace і hard-close — offsets
        // від ТІЄЇ Ж точки відліку (кінця періоду).
        ComputedGraceAt = ToUtc(PeriodEnd.AddDays(policy.GraceOffsetDays), siteTimeZone);
        ComputedCloseAt = ToUtc(PeriodEnd.AddDays(policy.HardCloseOffsetDays), siteTimeZone);
    }

    /// <summary>
    /// Чи може період отримати нові межі від зміненої політики чи поясу (<see cref="RecomputeBoundaries"/>).
    /// </summary>
    /// <param name="utcNow">
    /// Поточний момент; <c>null</c> — без перевірки «межу закриття вже минуто» (зміна поясу: домен дозволяє
    /// її лише поки всі періоди <c>Scheduled</c>, ФВ-1.1a).
    /// </param>
    /// <returns><c>false</c> — межі періоду вже нічиї зобов'язання змінювати не можуть.</returns>
    /// <remarks>
    /// ⛔ R9-F3 / F3-03, R10-V9 / V9-01. ОДНЕ правило для ОБОХ шляхів, що пишуть <c>Computed*At</c>: зміни
    /// політики (<c>PeriodBoundaryRefresh</c>) і добудови календаря (<c>PeriodCalendar.Build</c>, тобто
    /// кожного <c>GET …/periods</c> від користувача з грантом <c>Write</c>). Доти сторожі стояли лише на
    /// першому, і другий одразу після зміни політики переписував межі тих самих періодів.
    /// <list type="bullet">
    /// <item>Збережений <c>Closed</c>: його межі — подана звітність і <c>IsLateEdit</c>, ретроактивний зсув
    /// переписав би минуле.</item>
    /// <item>Перевідкритий (<see cref="ReopenedUntil"/> задано): відкритим його тримає лише дедлайн
    /// <see cref="Reopen"/> із причиною; після нього стан рахується за межами, і продовжена межа закриття
    /// тримала б період у <c>Grace</c> без події Reopen.</item>
    /// <item>Ефективно закритий (<paramref name="utcNow"/> ≥ <see cref="ComputedCloseAt"/>), а збережений
    /// стан ще <c>Grace</c>, бо годинна задача станів не відпрацювала: <c>Closed</c> назад веде лише
    /// Reopen (D-204).</item>
    /// </list>
    /// ⚠ Нульові межі (період створено в обхід календаря, A7-26) «минулими» не вважаються — їх саме треба
    /// порахувати, інакше калькулятор станів назавжди вважав би період закритим.
    /// </remarks>
    public bool AcceptsBoundaryRefresh(DateTime? utcNow)
    {
        if (State == PeriodState.Closed || ReopenedUntil is not null)
        {
            return false;
        }

        return utcNow is not { } now || ComputedCloseAt == default || now < ComputedCloseAt;
    }

    /// <summary>
    /// Межі періоду в UTC: <c>[опівніч periodStart, опівніч periodEnd + 1)</c> у
    /// поясі майданчика (D-68, D16-03).
    /// </summary>
    /// <param name="periodStart">Перший день періоду (<see cref="PeriodStart"/>).</param>
    /// <param name="periodEnd">Останній день періоду, включно (<see cref="PeriodEnd"/>).</param>
    /// <param name="siteTimeZone">Пояс майданчика (проєкту).</param>
    /// <remarks>
    /// ⛔ Те саме перетворення <see cref="ToUtc"/>, що й у
    /// <see cref="RecomputeBoundaries"/>, а не друга арифметика: згортка PI і
    /// переходи станів не мають права мати різну думку про те, де кінчається
    /// місяць. Статичний, бо споживачі (<c>CollectionJob</c>,
    /// <c>MaterializeCollectedDataJob</c>) читають лише дати й пояс проєкцією,
    /// без завантаження сутності.
    ///
    /// ⚠ Межі в UTC, а не в поясі сервера й не в UTC-датах: точка о 23:30
    /// 31 січня місцевого часу належить січню, хоча в UTC це вже може бути
    /// інша доба.
    /// </remarks>
    public static UtcRange UtcBounds(DateOnly periodStart, DateOnly periodEnd, TimeZoneInfo siteTimeZone)
    {
        ArgumentNullException.ThrowIfNull(siteTimeZone);

        return new UtcRange(ToUtc(periodStart, siteTimeZone), ToUtc(periodEnd.AddDays(1), siteTimeZone));
    }

    /// <summary>
    /// Вікно згортки точок PI для колонки в періоді (<c>D-462</c>, <c>D-463</c>): звичайна колонка — увесь період;
    /// колонка місяця <paramref name="monthNumber"/> — лише цей місяць усередині періоду; місяць поза періодом —
    /// <c>null</c> (не комірка цього періоду; з Q-17 її згортає період-власник).
    /// </summary>
    /// <param name="periodStart">Перший день періоду.</param>
    /// <param name="periodEnd">Останній день періоду, включно.</param>
    /// <param name="monthNumber">Місяць колонки (<c>ColumnDef.MonthNumber</c> за <c>IsMonthColumn</c>); <c>null</c> — звичайна колонка.</param>
    /// <param name="siteTimeZone">Пояс майданчика (проєкту).</param>
    /// <remarks>
    /// ⛔ ОДНЕ місце правила: його читають і матеріалізація (<c>MaterializeCollectedDataJob</c>), і «Звідки це
    /// значення» (<c>CellSourceHandler</c>). Дві копії розійшлися б першою ж правкою, і комірка показувала б точки
    /// не того вікна, з якого її згорнуто.
    /// ✎ 2026-12-18 (<c>D-603</c>): правило переїхало в <see cref="Ecr.Domain.Services.CellWindowRule.Resolve"/>
    /// разом із власним вікном прив'язки комірки; цей метод — календарний місяць (<c>spec = null</c>), результати
    /// незмінні (сторож <c>CellWindowRuleTests</c>).
    /// </remarks>
    public static UtcRange? FoldBounds(DateOnly periodStart, DateOnly periodEnd, int? monthNumber, TimeZoneInfo siteTimeZone)
        => Ecr.Domain.Services.CellWindowRule.Resolve(periodStart, periodEnd, monthNumber, spec: null, siteTimeZone);

    /// <summary>Напіввідкритий інтервал <c>[StartUtc, EndUtc)</c> у UTC.</summary>
    /// <param name="StartUtc">Початок, включно.</param>
    /// <param name="EndUtc">Кінець, виключно.</param>
    public readonly record struct UtcRange(DateTime StartUtc, DateTime EndUtc)
    {
        /// <summary>Чи перетинає інтервал напіввідкритий інтервал <c>[fromUtc, toUtc)</c>.</summary>
        public bool Overlaps(DateTime fromUtc, DateTime toUtc) => StartUtc < toUtc && fromUtc < EndUtc;
    }

    /// <summary>Опівніч указаної дати в поясі майданчика, переведена в UTC.</summary>
    private static DateTime ToUtc(DateOnly date, TimeZoneInfo siteTimeZone)
        => TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            siteTimeZone);

    /// <summary>Переводить у новий стан. Викликає лише <c>PeriodStateJob</c>.</summary>
    /// <param name="state">Новий стан.</param>
    /// <param name="utcNow">Момент переходу.</param>
    /// <exception cref="DomainException">Перехід недопустимий.</exception>
    public void TransitionTo(PeriodState state, DateTime utcNow)
    {
        if (state == State)
        {
            return;
        }

        // ⚠ Дозволені лише переходи вперед. Назад — виключно `Closed → Grace`
        // і виключно через Reopen: інакше збій задачі станів міг би тихо
        // «відкрити» закритий період, а це право адміністратора з причиною.
        var allowed = State switch
        {
            PeriodState.Scheduled => state is PeriodState.Open,
            PeriodState.Open => state is PeriodState.Grace or PeriodState.Closed,
            PeriodState.Grace => state is PeriodState.Closed,
            _ => false,
        };

        if (!allowed)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Перехід періоду {PeriodKeyValue} зі стану {State} у {state} не допускається.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.transitionNotAllowed",
                    ["projectId"] = ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["periodKey"] = PeriodKeyValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["from"] = State.ToString(),
                    ["to"] = state.ToString(),
                });
        }

        State = state;
        StateChangedAt = utcNow;
    }

    /// <summary>Переводить у цільовий стан, проходячи проміжні.</summary>
    /// <param name="target">Цільовий стан.</param>
    /// <param name="utcNow">Момент переходу.</param>
    /// <remarks>
    /// ⚠ Потрібно тому, що задача станів могла не працювати добу або тиждень —
    /// після збою, перенесення або простою. Тоді періоду треба пройти
    /// <c>Scheduled → Open → Grace</c> за один прогін. Прямий стрибок через
    /// <see cref="TransitionTo"/> заборонений навмисно: саме він приховав би
    /// помилку в розрахунку меж.
    /// </remarks>
    public void AdvanceTo(PeriodState target, DateTime utcNow)
    {
        AdvanceToCore(target, utcNow);
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 6, рішення людини 6): автоповернення після кінця року вимкнено — місяць, який
    /// відкрила СИСТЕМА вікном року (<see cref="Services.YearGraceWindow.ReopenReasonPrefix"/>), закривається зараз.
    /// Відкритий людиною (інша причина) не чіпається.
    /// </summary>
    /// <param name="utcNow">Момент закриття.</param>
    /// <returns><c>true</c> — закрито.</returns>
    public bool CloseSystemYearReopen(DateTime utcNow)
    {
        if (State != PeriodState.Grace
            || ReopenedUntil is not { } until
            || until <= utcNow
            || ReopenReason is null
            || !ReopenReason.StartsWith(Services.YearGraceWindow.ReopenReasonPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        // Дедлайн — «зараз»: розрахунок станів більше не тримає місяць відкритим, а слід відкриття лишається.
        ReopenedUntil = utcNow;
        TransitionTo(PeriodState.Closed, utcNow);
        return true;
    }

    private void AdvanceToCore(PeriodState target, DateTime utcNow)
    {
        if (State == target)
        {
            return;
        }

        if (State == PeriodState.Scheduled)
        {
            TransitionTo(PeriodState.Open, utcNow);
        }

        if (State != target)
        {
            TransitionTo(target, utcNow);
        }
    }

    /// <summary>
    /// Чи може стан періоду бути виведений із політики заново — і НАЗАД теж (<see cref="RederiveTo"/>).
    /// </summary>
    /// <remarks>
    /// Ні для збереженого <c>Closed</c> (назад веде лише Reopen із причиною), ні для перевідкритого
    /// (<see cref="ReopenedUntil"/> задано — його тримає дедлайн Reopen, а не межі), ні для періоду без
    /// порахованих меж (нульові межі дали б будь-що).
    /// </remarks>
    public bool AcceptsPolicyRederive
        => State != PeriodState.Closed && ReopenedUntil is null && ComputedCloseAt != default;

    /// <summary>
    /// Переводить період у стан, виведений із ПОТОЧНОЇ політики після її зміни людиною, — у тому числі назад
    /// (<c>Grace → Open</c>, <c>Open → Scheduled</c>): відпущена політика повертає місяцю той стан, який
    /// вона дає зараз (F13 e1, 09.11).
    /// </summary>
    /// <param name="target">Стан за поточними межами (<c>PeriodStateCalculator.Calculate</c>).</param>
    /// <param name="utcNow">Момент переходу.</param>
    /// <exception cref="DomainException">Зворотний перехід для закритого чи перевідкритого періоду, або в <c>Closed</c>.</exception>
    /// <remarks>
    /// ⛔ <c>Closed</c> — лише вперед: заблокований місяць лишається заблокованим, відкриває його тільки Reopen
    /// з причиною (ФВ-1.10). Уперед — той самий <see cref="AdvanceTo"/>, що й у задачі станів.
    /// </remarks>
    public void RederiveTo(PeriodState target, DateTime utcNow)
    {
        if (target >= State)
        {
            AdvanceTo(target, utcNow);
            return;
        }

        if (!AcceptsPolicyRederive || target == PeriodState.Closed)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Перехід періоду {PeriodKeyValue} зі стану {State} у {target} не допускається.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.transitionNotAllowed",
                    ["projectId"] = ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["periodKey"] = PeriodKeyValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["from"] = State.ToString(),
                    ["to"] = target.ToString(),
                });
        }

        State = target;
        StateChangedAt = utcNow;
    }

    /// <summary>Відкриває закритий період до вказаного моменту. Причина обов'язкова.</summary>
    /// <param name="until">До якого моменту діє тимчасове відкриття.</param>
    /// <param name="reason">Причина; зберігається і потрапляє в аудит.</param>
    /// <param name="utcNow">Момент операції.</param>
    /// <param name="windowEndsAtUtc">
    /// ✎ project-window (етап 2, §5.2 п. 7, рішення 6-A): кінець вікна проєкту — дедлайн не пізніший за нього;
    /// <c>null</c> — без цієї межі.
    /// </param>
    /// <exception cref="DomainException">
    /// Період не закритий, причина порожня, дедлайн не в майбутньому або пізніший за кінець вікна проєкту.
    /// </exception>
    public void Reopen(DateTime until, string reason, DateTime utcNow, DateTime? windowEndsAtUtc = null)
    {
        if (State != PeriodState.Closed)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Відкривати можна лише закритий період; поточний стан — {State}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.reopenOnlyClosed",
                    ["state"] = State.ToString(),
                });
        }

        // Причина обов'язкова і тут, і в базі: відкриття закритого періоду —
        // подія, за яку хтось відповідає, а без причини в журналі лишиться
        // сам факт без відповіді на «чому».
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException(
                "ECR-PRD-0422", "The period reopen reason is required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0422.reopenReasonRequired" });
        }

        // ⛔ Аудит 2026-09-28, B6. Дедлайн у минулому (або рівно «зараз») давав
        // стан `Grace` і запис аудиту «відкрито», а `Effective()` одразу рахував
        // `Closed` і запис відмовляв: журнал казав «відкрито», а фактично ні.
        // Порівняння — ПІСЛЯ приведення до UTC: інакше `Kind=Local` порівнювався
        // б із UTC за самими тиками.
        var deadline = AsUtc(until);
        if (deadline <= utcNow)
        {
            throw new DomainException(
                "ECR-PRD-0422",
                $"Дедлайн відкриття {deadline:O} не пізніший за поточний момент {utcNow:O}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.reopenUntilInPast",
                    ["until"] = deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        EnsureWithinWindow(deadline, windowEndsAtUtc);

        State = PeriodState.Grace;
        ReopenedUntil = deadline;
        ReopenReason = reason;
        StateChangedAt = utcNow;
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 7, рішення людини 6-A): ручне повторне відкриття — не далі кінця вікна проєкту.
    /// Спільна відмова для <see cref="Reopen"/> і <c>DocumentPeriodReopen.Open</c>.
    /// </summary>
    /// <param name="deadline">Дедлайн відкриття (UTC).</param>
    /// <param name="windowEndsAtUtc">Кінець вікна (виключно); <c>null</c> — без межі.</param>
    /// <exception cref="DomainException"><c>ECR-PRD-0422</c> — дедлайн пізніший за кінець вікна.</exception>
    public static void EnsureWithinWindow(DateTime deadline, DateTime? windowEndsAtUtc)
    {
        if (windowEndsAtUtc is { } end && deadline > end)
        {
            throw new DomainException(
                "ECR-PRD-0422",
                $"Дедлайн відкриття {deadline:O} пізніший за кінець вікна проєкту {end:O}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.reopenUntilAfterWindow",
                    ["until"] = deadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["windowEnd"] = end.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Приводить момент до UTC за його <see cref="DateTime.Kind"/>.</summary>
    /// <remarks>
    /// ⛔ Аудит 2026-09-28, B6. <c>"…T18:00:00+05:00"</c> з API десеріалізується
    /// як <c>Kind=Local</c> (перераховане в пояс СЕРВЕРА) і записувалось як є, а
    /// читається з <c>datetime2</c> як UTC — дедлайн зсувався на зміщення
    /// сервера. <c>Local</c> переводиться в UTC; <c>Unspecified</c> читається як
    /// UTC — так само, як його віддає журнал і як нормалізує
    /// <c>CollectionRunsController</c>. Тут, у домені, а не в обробнику: той самий
    /// метод кличе й системний Reopen (<c>PeriodStateJob</c>, D-204).
    /// </remarks>
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
