// src/Ecr.Domain/Entities/Calculations/MethodologyVersion.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Версія методології — те, що реально рахує. Опублікована **незмінна**;
/// зміна — клон плюс нове вікно дії.
/// </summary>
/// <remarks>
/// Три режими тут визначають числа, і жоден не є технічною дрібницею:
/// <see cref="NumericMode"/> — момент округлення (ФВ-9.9),
/// <see cref="CalendarMode"/> — тривалість періоду (ФВ-16.11),
/// <see cref="TraceLevel"/> — обсяг журналу (ФВ-9.13).
/// Перші два **обов'язкові в diff при публікації**: їх зміна тихо змінює
/// всі результати.
/// <para>
/// ⚠ <c>EffectiveTo</c> немає навмисно — і це не пропуск, а те, що робить
/// перетин вікон **неможливим за побудовою**: версія чинна від свого
/// <see cref="EffectiveFrom"/> до <see cref="EffectiveFrom"/> наступної.
/// Друге поле дозволяло б задати дірку між версіями або накладку, і жодна
/// перевірка при публікації не встигла б за руками, що правлять їх окремо.
/// Схема (`calc.MethodologyVersion`) саме така; це `calc`-частина `Q-027`.
/// </para>
/// </remarks>
public sealed class MethodologyVersion : Entity<int>
{
    private MethodologyVersion() { }

    /// <summary>Створює чернетку версії.</summary>
    /// <param name="methodologyId">Методологія-контейнер.</param>
    /// <param name="version">Номер версії; унікальний у межах методології.</param>
    /// <param name="level">Рівень драбини виразності (ФВ-13.5).</param>
    /// <param name="createdByUserId">Автор. Саме він **не зможе** опублікувати (D-40).</param>
    /// <param name="utcNow">Час створення в UTC.</param>
    /// <param name="engine">Рушій версії; типово — формули.</param>
    public MethodologyVersion(
        int methodologyId,
        string version,
        CalculationLevel level,
        int createdByUserId,
        DateTime utcNow,
        MethodologyEngine engine = MethodologyEngine.Formulas)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        MethodologyId = methodologyId;
        Version = version;
        Level = level;
        CreatedByUserId = createdByUserId;
        CreatedAt = utcNow;
        Engine = engine;

        // ⚠ Legacy за замовчуванням, а не Strict. Нова версія має рахувати
        // так само, як чинна система, доки хтось свідомо не вирішить інакше:
        // мовчазний перехід на Strict змінив би числа всіх звітів у момент
        // створення версії, яку ще навіть не опублікували (ФВ-9.9).
        NumericMode = NumericMode.Legacy;
        CalendarMode = CalendarMode.Actual;
        TraceLevel = TraceLevel.ErrorsOnly;
        Status = TemplateVersionStatus.Draft;
    }

    public int MethodologyId { get; private set; }

    /// <summary>Номер версії; у схемі — <c>Version</c>.</summary>
    public string Version { get; private set; } = null!;

    /// <summary>Рівень драбини виразності: конфігурація, скрипт, модуль (ФВ-13.5).</summary>
    public CalculationLevel Level { get; private set; }

    /// <summary>Початок дії; <c>null</c> — версія ще не опублікована.</summary>
    public DateOnly? EffectiveFrom { get; private set; }

    public TemplateVersionStatus Status { get; private set; }

    /// <summary>Арифметика: <c>Legacy</c> відтворює числа чинної системи (ФВ-9.9).</summary>
    public NumericMode NumericMode { get; private set; }

    /// <summary>Джерело тривалості періоду (ФВ-16.11). Не зберігається на періоді (D-112).</summary>
    public CalendarMode CalendarMode { get; private set; }

    public TraceLevel TraceLevel { get; private set; }

    /// <summary>Контрольна сума вмісту версії; фіксується при публікації.</summary>
    public byte[]? ContentHash { get; private set; }

    public DateTime CreatedAt { get; private set; }

    /// <summary>Автор версії. Публікувати її він **не може** (D-40).</summary>
    public int CreatedByUserId { get; private set; }

    public int? PublishedByUserId { get; private set; }
    public DateTime? PublishedAt { get; private set; }
    public string? ChangeReason { get; private set; }

    /// <summary>Рушій версії: формули чи скрипт.</summary>
    public MethodologyEngine Engine { get; private set; }

    /// <summary>
    /// Текст скрипта. Може бути заповнений і при <see cref="MethodologyEngine.Formulas"/> —
    /// «тіньовий» скрипт на час перенесення.
    /// </summary>
    public string? ScriptText { get; private set; }

    /// <summary>SHA-256 від UTF-8 тексту скрипта (без BOM, переводи рядків нормалізовано до LF).</summary>
    public byte[]? ScriptHash { get; private set; }

    /// <summary>
    /// ✎ integ-ms-script-rules: текст умови <c>where</c> скрипта, з якої правила рядків НЕ виведено (не рівності — <c>!=</c>,
    /// <c>!</c>, <c>null</c>, <c>row.key</c>; таблиці/колонки немає); <c>null</c> — виведено або умов немає. Підказка проблем
    /// чесно каже «умову не розпізнано» замість переліку значень. Похідне від тексту (як поля читання), пишеться публікацією
    /// й дозаписом старту.
    /// </summary>
    public string? UnrecognizedCondition { get; private set; }

    /// <summary>✎ integ-ms-script-rules: задає <see cref="UnrecognizedCondition"/> (обрізає до стелі колонки).</summary>
    /// <param name="text">Текст умови; <c>null</c> чи порожньо — розпізнано.</param>
    public void SetUnrecognizedCondition(string? text)
        => UnrecognizedCondition = string.IsNullOrEmpty(text)
            ? null
            : text.Length <= MethodologyRule.MaxConditionTextLength ? text : text[..(MethodologyRule.MaxConditionTextLength - 1)] + "\u2026";

    /// <summary>Чи опублікована версія.</summary>
    public bool IsPublished => Status == TemplateVersionStatus.Published;

    /// <summary>Задає режими обчислення. Лише для чернетки.</summary>
    /// <param name="numericMode">Арифметичний режим.</param>
    /// <param name="calendarMode">Календарна конвенція.</param>
    /// <param name="traceLevel">Обсяг журналу.</param>
    /// <exception cref="DomainException">Версія вже опублікована.</exception>
    /// <remarks>
    /// ⛔ Обидва перші режими тихо змінюють **усі** числа версії. Дозволити їх
    /// правку після публікації означало б, що поданий звіт можна перерахувати
    /// інакше, не змінивши жодної формули.
    /// </remarks>
    public void SetModes(NumericMode numericMode, CalendarMode calendarMode, TraceLevel traceLevel)
    {
        RequireDraft(DraftPart.CalcModes);

        NumericMode = numericMode;
        CalendarMode = calendarMode;
        TraceLevel = traceLevel;
    }

    /// <summary>Зберігає текст скрипта й його хеш.</summary>
    /// <param name="text">Текст; не порожній.</param>
    /// <param name="hash">SHA-256 тексту (рахує <c>ScriptCompiler.Hash</c>).</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія опублікована, а рушій уже <c>Script</c>.
    /// </exception>
    /// <remarks>
    /// ⚠ Дозволено для чернетки АБО для версії з рушієм <c>Formulas</c> (тіньовий запис
    /// скрипта під час перенесення: старі числа не змінюються, бо їх рахують формули).
    /// Опублікована версія з рушієм <c>Script</c> незмінна, як і будь-яка опублікована.
    /// </remarks>
    public void SetScript(string text, byte[] hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(hash);

        if (Status != TemplateVersionStatus.Draft && Engine != MethodologyEngine.Formulas)
        {
            RequireDraft(DraftPart.ScriptText);
        }

        ScriptText = text;
        ScriptHash = hash;
    }

    /// <summary>Перемикає рушій версії. Лише для чернетки.</summary>
    /// <param name="engine">Новий рушій.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка; <c>ECR-CALC-0422</c> — перемикання на
    /// <c>Script</c> без тексту скрипта.
    /// </exception>
    public void SwitchEngine(MethodologyEngine engine)
    {
        RequireDraft(DraftPart.Engine);

        if (engine == MethodologyEngine.Script && string.IsNullOrWhiteSpace(ScriptText))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Версія {Version}: перемкнути на скрипт неможливо — тексту скрипта немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.scriptEmpty",
                    ["version"] = Version,
                });
        }

        Engine = engine;
    }

    /// <summary>
    /// Перемикає рушій ОПУБЛІКОВАНОЇ чи виведеної з обігу версії — лише для перенесення методологій на скрипт
    /// (MS, план 8.5). Чернетку перемикає <see cref="SwitchEngine"/>.
    /// </summary>
    /// <param name="engine">Новий рушій.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія чернетка (для неї є <see cref="SwitchEngine"/>);
    /// <c>ECR-CALC-0422</c> — перемикання на <c>Script</c> без тексту скрипта.
    /// </exception>
    /// <remarks>
    /// ⛔ Дозволено лише дорогою перенесення, яка перед викликом перевіряє: текст компілюється без діагностик, а
    /// матеріалізація з нього збігається з наявними виходами, речовинами й імпортами. Сама сутність цього не знає.
    /// Старі формули, константи й правила не змінюються: повернення на <c>Formulas</c> лишається можливим.
    /// </remarks>
    public void SwitchEngineForMigration(MethodologyEngine engine)
    {
        if (Status is not (TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated))
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"Версія {Version} не опублікована: рушій чернетки перемикає SwitchEngine.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.scriptSwitchNotPublished",
                    ["version"] = Version,
                });
        }

        if (engine == MethodologyEngine.Script && string.IsNullOrWhiteSpace(ScriptText))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Версія {Version}: перемкнути на скрипт неможливо — тексту скрипта немає.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.scriptEmpty",
                    ["version"] = Version,
                });
        }

        Engine = engine;
    }

    /// <summary>Фіксує контрольну суму вмісту. Лише для чернетки.</summary>
    /// <param name="hash">SHA-256 нормалізованого вмісту версії.</param>
    public void SetContentHash(byte[] hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        RequireDraft(DraftPart.ContentHash);

        ContentHash = hash;
    }

    /// <summary>
    /// Публікація. Хто може публікувати, вирішують лише ролі (право
    /// <c>Calculation.Publish</c>): правило чотирьох очей скасоване (<c>D-440</c>),
    /// і автор версії публікує її сам.
    /// </summary>
    /// <param name="publishedByUserId">Хто публікує.</param>
    /// <param name="changeReason">Причина зміни; обов'язкова (ФВ-14.7).</param>
    /// <param name="effectiveFrom">Від якої дати версія чинна.</param>
    /// <param name="testsPassed">Чи зелений останній прогін тестів (ФВ-9.12).</param>
    /// <param name="utcNow">Час публікації в UTC.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0422</c> — немає зеленого тесту або порожня причина.
    /// </exception>
    /// <remarks>
    /// Перевірку перетину вікон робить <see cref="Methodology.PublishVersion"/>:
    /// версія не бачить сусідів і бачити не повинна. Diff **результатів** —
    /// use-case: сутність не має доступу до даних.
    /// </remarks>
    public void Publish(
        int publishedByUserId,
        string changeReason,
        DateOnly effectiveFrom,
        bool testsPassed,
        DateTime utcNow)
    {
        RequireDraft(DraftPart.Publish);

        // Причина обов'язкова (ФВ-14.7). Порожній рядок і пробіли — те саме,
        // що її відсутність: за півроку «оновлення» пояснює рівно нічого.
        if (string.IsNullOrWhiteSpace(changeReason))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Публікація версії {Version} без причини зміни неможлива (ФВ-14.7).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.publishNoReason",
                    ["version"] = Version,
                });
        }

        // ⛔ Зелений тест обов'язковий (ФВ-9.12). Тести — це дані з очікуваним
        // результатом і допуском; публікація без них означала б, що числа
        // перевіряє той, хто відкриє звіт.
        if (!testsPassed)
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Публікація версії {Version} без зеленого тесту заборонена (ФВ-9.12).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.publishNoGreenTest",
                    ["version"] = Version,
                });
        }

        EffectiveFrom = effectiveFrom;
        ChangeReason = changeReason;
        PublishedByUserId = publishedByUserId;
        PublishedAt = utcNow;
        Status = TemplateVersionStatus.Published;
    }

    /// <summary>Виводить версію з обігу; вона лишається читабельною.</summary>
    /// <remarks>
    /// Опублікована версія не видаляється ніколи: на неї посилаються вже
    /// пораховані результати, і без неї їх неможливо ні пояснити, ні
    /// відтворити.
    /// </remarks>
    public void Deprecate()
    {
        if (!IsPublished)
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Версія {Version} не опублікована: виводити з обігу нема чого.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.deprecateNotPublished",
                    ["version"] = Version,
                });
        }

        Status = TemplateVersionStatus.Deprecated;
    }

    /// <summary>
    /// Дозволяє видалити версію: лише чернетку, якою ще не рахували (<c>BE-25</c>).
    /// </summary>
    /// <param name="usedInCalculations">Чи посилається на версію бодай один результат розрахунку (живий чи архівний).</param>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> із причиною в <c>reason</c>.</exception>
    /// <remarks>
    /// «Ніколи не публікувалась» = <see cref="TemplateVersionStatus.Draft"/>: стану,
    /// що повертав би опубліковану версію в чернетку, немає. Результати перевіряються
    /// окремо — без них видалена версія лишила б числа, які нічим пояснити.
    /// </remarks>
    public void EnsureDeletable(bool usedInCalculations)
    {
        if (Status != TemplateVersionStatus.Draft)
        {
            throw new DomainException(
                ErrorCodes.MethodologyConflict,
                $"Версія {Version} у стані {Status}: видалити можна лише чернетку.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.versionNotDraft",
                    ["reason"] = Status.ToString(),
                    ["version"] = Version,
                });
        }

        if (usedInCalculations)
        {
            throw new DomainException(
                ErrorCodes.MethodologyConflict,
                $"Версією {Version} уже рахували: видалити її не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.versionUsedInCalculations",
                    ["reason"] = "UsedInCalculations",
                    ["version"] = Version,
                });
        }
    }

    /// <summary>
    /// Клон цієї версії як **чернетка**: єдиний спосіб змінити опубліковану
    /// (ФВ-9.1, ФВ-13.2).
    /// </summary>
    /// <param name="newVersion">Номер нової версії; унікальний у межах методології.</param>
    /// <param name="createdByUserId">Автор клону. Саме він **не зможе** його опублікувати (D-40).</param>
    /// <param name="utcNow">Час створення в UTC.</param>
    /// <returns>Чернетку без вікна дії і без контрольної суми.</returns>
    /// <remarks>
    /// ⛔ Режими переносяться, а не беруться за замовчуванням. Конструктор
    /// ставить <see cref="Domain.Enums.NumericMode.Legacy"/> і
    /// <see cref="Domain.Enums.CalendarMode.Actual"/> — правильно для НОВОЇ
    /// методології і руйнівно для клону: версія, зроблена «щоб виправити одну
    /// формулу», мовчки перерахувала б усі числа іншою арифметикою і на іншій
    /// тривалості періоду (ФВ-9.9, ФВ-16.11). Ані diff публікації, ані golden
    /// set цього б не назвали причиною — вони показують результат, а не режим.
    /// <para>
    /// ⚠ Дочірні записи (формули, константи, правила) сюди не переносяться:
    /// сутність їх не бачить і бачити не повинна. Копіює їх сховище —
    /// <c>IMethodologyDraftStore</c>, — і воно ж відповідає за те, щоб не
    /// забути жодного набору.
    /// </para>
    /// </remarks>
    public MethodologyVersion CloneAsDraft(string newVersion, int createdByUserId, DateTime utcNow)
    {
        var draft = new MethodologyVersion(MethodologyId, newVersion, Level, createdByUserId, utcNow, Engine);
        draft.SetModes(NumericMode, CalendarMode, TraceLevel);

        // Рушій і скрипт переносяться, як і режими: клон скрипта без тексту — порожня
        // методологія, клон формульної версії з тіньовим скриптом не втрачає його.
        draft.ScriptText = ScriptText;
        draft.ScriptHash = ScriptHash;

        return draft;
    }

    /// <summary>Заводить формулу в цій версії. Лише для чернетки (ФВ-9.15).</summary>
    /// <param name="code">Код формули — те, на що посилається <c>!Name</c>.</param>
    /// <param name="expression">Вираз діалекту методологій.</param>
    /// <param name="resultType">Що формула повертає: число чи текст.</param>
    /// <param name="outputUnitId">Одиниця результату; <c>null</c> — безрозмірна або текстова.</param>
    /// <returns>Нову формулу, прив'язану до цієї версії.</returns>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка; <c>ECR-CALC-0422</c> —
    /// порожній вираз або одиниця на текстовому результаті.
    /// </exception>
    public MethodologyFormula AddFormula(
        EcrCode code, string expression, FormulaResultType resultType, int? outputUnitId)
    {
        RequireDraft(DraftPart.FormulaSet);

        var formula = new MethodologyFormula(Id, code, expression);
        Apply(formula, expression, resultType, outputUnitId);

        return formula;
    }

    /// <summary>Змінює формулу цієї версії. Лише для чернетки (ФВ-9.15).</summary>
    /// <param name="formula">Формула, яка вже належить цій версії.</param>
    /// <param name="expression">Новий вираз.</param>
    /// <param name="resultType">Що формула повертає.</param>
    /// <param name="outputUnitId">Одиниця результату; <c>null</c> — зняти.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або формула чужа;
    /// <c>ECR-CALC-0422</c> — порожній вираз або одиниця на текстовому результаті.
    /// </exception>
    /// <remarks>
    /// ⛔ Правка йде **через версію**, а не через саму формулу, і саме тому
    /// <see cref="MethodologyFormula.SetExpression"/> недоступний за межами
    /// домену. Формула не знає, опублікована її версія чи ні; знає це версія —
    /// і поки шлях один, «редагувати можна лише чернетку» тримає домен, а не
    /// пам'ять того, хто пише обробник.
    /// </remarks>
    public void EditFormula(
        MethodologyFormula formula, string expression, FormulaResultType resultType, int? outputUnitId)
    {
        ArgumentNullException.ThrowIfNull(formula);

        RequireDraft(DraftPart.Formulas);
        RequireOwn(formula);

        Apply(formula, expression, resultType, outputUnitId);
    }

    /// <summary>Дозволяє прибрати формулу з цієї версії. Лише для чернетки.</summary>
    /// <param name="formula">Формула, яка вже належить цій версії.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або формула чужа.
    /// </exception>
    /// <remarks>
    /// ⚠ Сама сутність нічого не видаляє: колекції формул у версії немає, і
    /// заводити її заради видалення означало б тягнути десятки рядків на кожне
    /// читання версії. Метод **дозволяє** видалення, а виконує його сховище —
    /// але без цього дозволу воно не має права виконати нічого.
    /// </remarks>
    public void RemoveFormula(MethodologyFormula formula)
    {
        ArgumentNullException.ThrowIfNull(formula);

        RequireDraft(DraftPart.FormulaSet);
        RequireOwn(formula);
    }

    /// <summary>Заводить числову константу в цій версії. Лише для чернетки (ФВ-16.1).</summary>
    /// <param name="code">Код константи — те, що стоїть після <c>CST.</c>.</param>
    /// <param name="value">Значення.</param>
    /// <param name="unitId">Одиниця; для числа обов'язкова.</param>
    /// <returns>Нову константу, прив'язану до цієї версії.</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    /// <remarks>
    /// ⛔ Вхід у константи — через ВЕРСІЮ, як і у формули, і з тієї самої
    /// причини: константа не знає, опублікована її версія чи ні. Обробник, який
    /// створив би її конструктором напряму, дописав би коефіцієнт емісії в
    /// опубліковану версію — тобто змінив би вже подані числа без diff-у й сліду.
    /// </remarks>
    public MethodologyConstant AddNumericConstant(EcrCode code, decimal value, int unitId)
    {
        RequireDraft(DraftPart.ConstantSet);

        return new MethodologyConstant(Id, code, value, unitId);
    }

    /// <summary>Заводить текстову константу або мітку категорії. Лише для чернетки.</summary>
    /// <param name="code">Код константи.</param>
    /// <param name="text">Текст; порожній рядок не приймається.</param>
    /// <param name="kind">Текст або мітка категорії.</param>
    /// <returns>Нову константу.</returns>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка; <c>ECR-CALC-0422</c> — вид
    /// числовий або текст порожній.
    /// </exception>
    public MethodologyConstant AddTextConstant(EcrCode code, string text, ConstantKind kind)
    {
        RequireDraft(DraftPart.ConstantSet);

        return MethodologyConstant.OfText(Id, code, text, kind);
    }

    /// <summary>Змінює константу цієї версії. Лише для чернетки.</summary>
    /// <param name="constant">Константа, яка вже належить цій версії.</param>
    /// <param name="value">Число; <c>null</c> — константа стає текстовою.</param>
    /// <param name="unitId">Одиниця числа.</param>
    /// <param name="text">Текст; ужитий, коли <paramref name="value"/> — <c>null</c>.</param>
    /// <param name="kind">Вид константи після зміни.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або константа чужа.
    /// </exception>
    public void EditConstant(
        MethodologyConstant constant, decimal? value, int? unitId, string? text, ConstantKind kind)
    {
        ArgumentNullException.ThrowIfNull(constant);

        RequireDraft(DraftPart.Constants);
        RequireOwn(constant.MethodologyVersionId, OwnPart.Constant, constant.Code);

        constant.Rewrite(value, unitId, text, kind);
    }

    /// <summary>Заводить правило відбору рядків у цій версії. Лише для чернетки (ФВ-13.3).</summary>
    /// <param name="code">Код правила, унікальний у межах версії.</param>
    /// <param name="matchJson">Структурований предикат зіставлення рядків.</param>
    /// <param name="priority">Пріоритет; менше значення — вищий.</param>
    /// <returns>Нове правило.</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    public MethodologyRule AddRule(EcrCode code, string matchJson, int priority)
    {
        RequireDraft(DraftPart.RuleSet);

        return new MethodologyRule(Id, code, matchJson, priority);
    }

    /// <summary>Змінює правило цієї версії. Лише для чернетки.</summary>
    /// <param name="rule">Правило, яке вже належить цій версії.</param>
    /// <param name="matchJson">Новий предикат.</param>
    /// <param name="priority">Новий пріоритет.</param>
    /// <param name="isActive">Чи бере правило участь у зіставленні.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або правило чуже.
    /// </exception>
    public void EditRule(MethodologyRule rule, string matchJson, int priority, bool isActive)
    {
        ArgumentNullException.ThrowIfNull(rule);

        RequireDraft(DraftPart.Rules);
        RequireOwn(rule.MethodologyVersionId, OwnPart.Rule, rule.Code);

        rule.Update(matchJson, priority);
        rule.SetActive(isActive);
    }

    /// <summary>
    /// Ставить правило категорії константи цієї версії (L-2): створює його або переписує наявне.
    /// Лише для чернетки.
    /// </summary>
    /// <param name="existing">Наявне правило версії; <c>null</c> — правила ще немає.</param>
    /// <param name="expression">Вираз діалекту Methodology, що дає ключ категорії.</param>
    /// <param name="utcNow">Момент правки з <c>IClock.UtcNow</c>.</param>
    /// <returns>Правило — нове (треба додати до сховища) або наявне, переписане.</returns>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або правило чуже; <c>ECR-CALC-0422</c> — порожній вираз.
    /// </exception>
    /// <remarks>
    /// ⛔ Вхід лише через версію, як і для решти складу: правило не знає, опублікована його версія чи
    /// ні, а зміна ключа категорії в опублікованій версії тихо змінила б, яку константу бере кожен
    /// рядок, — без diff-у й сліду.
    /// </remarks>
    public MethodologyCategoryRule SetCategoryRule(
        MethodologyCategoryRule? existing, string expression, DateTime utcNow)
    {
        RequireDraft(DraftPart.CategoryRule);

        if (existing is null)
        {
            return new MethodologyCategoryRule(Id, expression, utcNow);
        }

        RequireOwn(existing.MethodologyVersionId, OwnPart.CategoryRule, "category-rule");
        existing.Update(expression, utcNow);

        return existing;
    }

    /// <summary>Дозволяє прибрати правило категорії цієї версії. Лише для чернетки.</summary>
    /// <param name="rule">Правило, яке вже належить цій версії.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або правило чуже.
    /// </exception>
    /// <remarks>Як <see cref="RemoveFormula"/>: сутність лише дозволяє, видаляє сховище.</remarks>
    public void RemoveCategoryRule(MethodologyCategoryRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        RequireDraft(DraftPart.CategoryRule);
        RequireOwn(rule.MethodologyVersionId, OwnPart.CategoryRule, "category-rule");
    }

    /// <summary>Заводить категорію констант у переліку версії. Лише для чернетки.</summary>
    /// <param name="code">Код категорії (ключ зіставлення, регістр значущий).</param>
    /// <param name="ordinal">Порядок у переліку.</param>
    /// <returns>Нову категорію (треба додати до сховища).</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    /// <remarks>
    /// ⛔ Вхід лише через версію, як і для решти складу: перелік категорій обмежує, які константи можна
    /// завести, і правка опублікованої версії змінила б її без diff-у й сліду.
    /// </remarks>
    public MethodologyCategory AddCategory(string code, int ordinal)
    {
        RequireDraft(DraftPart.CategoryList);

        return new MethodologyCategory(Id, code, ordinal);
    }

    /// <summary>Змінює опис, порядок і стан категорії. Лише для чернетки.</summary>
    /// <param name="category">Категорія цієї версії.</param>
    /// <param name="description">Опис; <c>null</c> — зняти.</param>
    /// <param name="ordinal">Порядок.</param>
    /// <param name="isRetired">Виведена з ужитку.</param>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка або категорія чужа.</exception>
    public void EditCategory(MethodologyCategory category, string? description, int ordinal, bool isRetired)
    {
        ArgumentNullException.ThrowIfNull(category);

        RequireDraft(DraftPart.CategoryList);
        RequireOwn(category.MethodologyVersionId, OwnPart.Category, category.Code);

        category.Describe(description, ordinal, isRetired);
    }

    /// <summary>Дозволяє прибрати категорію з переліку. Лише для чернетки.</summary>
    /// <param name="category">Категорія цієї версії.</param>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка або категорія чужа.</exception>
    /// <remarks>Як <see cref="RemoveFormula"/>: сутність лише дозволяє, видаляє сховище. Зайнятість перевіряє обробник.</remarks>
    public void RemoveCategory(MethodologyCategory category)
    {
        ArgumentNullException.ThrowIfNull(category);

        RequireDraft(DraftPart.CategoryList);
        RequireOwn(category.MethodologyVersionId, OwnPart.Category, category.Code);
    }

    /// <summary>Додає речовину до складу версії. Лише для чернетки (ФВ-8.8).</summary>
    /// <param name="substanceEntryId">Запис довідника речовин.</param>
    /// <param name="ordinal">Порядок у переліку.</param>
    /// <returns>Новий запис складу (треба додати до сховища).</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    /// <remarks>
    /// ⛔ Вхід лише через версію, як і для решти складу: речовина не знає, опублікована її версія
    /// чи ні, а склад речовин визначає, по чому ітерує рушій (форма B, ключ <c>{ключ}_{код}</c>).
    /// </remarks>
    public MethodologySubstance AddSubstance(long substanceEntryId, int ordinal)
    {
        RequireDraft(DraftPart.SubstanceSet);

        return new MethodologySubstance(Id, substanceEntryId, ordinal);
    }

    /// <summary>Переставляє речовину складу. Лише для чернетки.</summary>
    /// <param name="substance">Запис, який уже належить цій версії.</param>
    /// <param name="ordinal">Новий порядок.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або запис чужий.
    /// </exception>
    public void SetSubstanceOrdinal(MethodologySubstance substance, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(substance);

        RequireDraft(DraftPart.SubstanceSet);
        RequireOwn(
            substance.MethodologyVersionId,
            OwnPart.Substance,
            substance.SubstanceEntryId.ToString(CultureInfo.InvariantCulture));

        substance.SetOrdinal(ordinal);
    }

    /// <summary>Дозволяє прибрати речовину зі складу версії. Лише для чернетки.</summary>
    /// <param name="substance">Запис, який уже належить цій версії.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або запис чужий.
    /// </exception>
    /// <remarks>Як <see cref="RemoveFormula"/>: сутність лише дозволяє, видаляє сховище.</remarks>
    public void RemoveSubstance(MethodologySubstance substance)
    {
        ArgumentNullException.ThrowIfNull(substance);

        RequireDraft(DraftPart.SubstanceSet);
        RequireOwn(
            substance.MethodologyVersionId,
            OwnPart.Substance,
            substance.SubstanceEntryId.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Оголошує обов'язкову вхідну колонку методології. Лише для чернетки
    /// (директива «обов'язкові вхідні колонки методології»).
    /// </summary>
    /// <param name="columnDefId">Колонка документа, обов'язкова як вхід.</param>
    /// <param name="severity">Блокує чи лише попереджає збереження.</param>
    /// <param name="hint">Текст поверх типового шаблону; <c>null</c> — типового достатньо.</param>
    /// <returns>Новий запис вимоги.</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    public MethodologyRequiredInput AddRequiredInput(
        int columnDefId, RequiredInputSeverity severity, LocalizedText? hint)
    {
        RequireDraft(DraftPart.RequiredInputs);

        return new MethodologyRequiredInput(Id, columnDefId, severity, hint);
    }

    /// <summary>Змінює вимогу цієї версії. Лише для чернетки.</summary>
    /// <param name="requiredInput">Запис, який уже належить цій версії.</param>
    /// <param name="severity">Нова критичність.</param>
    /// <param name="hint">Новий текст поверх типового шаблону.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або запис чужий.
    /// </exception>
    public void EditRequiredInput(
        MethodologyRequiredInput requiredInput, RequiredInputSeverity severity, LocalizedText? hint)
    {
        ArgumentNullException.ThrowIfNull(requiredInput);

        RequireDraft(DraftPart.RequiredInputs);
        RequireOwn(
            requiredInput.MethodologyVersionId,
            OwnPart.RequiredInput,
            requiredInput.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        requiredInput.Update(severity, hint);
    }

    /// <summary>Дозволяє прибрати вимогу цієї версії. Лише для чернетки (P-1124-1: «list/edit/remove»).</summary>
    /// <param name="requiredInput">Запис, який уже належить цій версії.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або запис чужий.
    /// </exception>
    /// <remarks>
    /// ⚠ Як <see cref="RemoveFormula"/>: сутність лише ДОЗВОЛЯЄ, видаляє сховище. Вимогу опублікованої версії не
    /// прибрати — gate запису читає саме її (зміна — новою версією).
    /// </remarks>
    public void RemoveRequiredInput(MethodologyRequiredInput requiredInput)
    {
        ArgumentNullException.ThrowIfNull(requiredInput);

        RequireDraft(DraftPart.RequiredInputs);
        RequireOwn(
            requiredInput.MethodologyVersionId,
            OwnPart.RequiredInput,
            requiredInput.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Оголошує вихід версії. Лише для чернетки (ФВ-16.6).</summary>
    /// <param name="code">Код виходу — те, на що посилається прив'язка.</param>
    /// <param name="unitId">Одиниця результату; обов'язкова.</param>
    /// <param name="ordinal">Порядок у переліку виходів.</param>
    /// <returns>Новий вихід.</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    public MethodologyOutput AddOutput(EcrCode code, int unitId, int ordinal)
    {
        RequireDraft(DraftPart.OutputSet);

        return new MethodologyOutput(Id, code, unitId, ordinal);
    }

    /// <summary>Змінює оголошений вихід цієї версії. Лише для чернетки.</summary>
    /// <param name="output">Вихід, який уже належить цій версії.</param>
    /// <param name="unitId">Нова одиниця результату.</param>
    /// <param name="ordinal">Новий порядок.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або вихід чужий.
    /// </exception>
    public void EditOutput(MethodologyOutput output, int unitId, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(output);

        RequireDraft(DraftPart.Outputs);
        RequireOwn(output.MethodologyVersionId, OwnPart.Output, output.Code);

        output.Update(unitId, ordinal);
    }

    /// <summary>Заводить тест золотого набору. Лише для чернетки (ФВ-13.7).</summary>
    /// <param name="code">Код тесту, унікальний у межах версії.</param>
    /// <param name="inputJson">Вхід прогону у формі <c>CalculationInput</c>.</param>
    /// <param name="expectedJson">Очікувані виходи: код виходу → число.</param>
    /// <param name="tolerance">Допуск; нуль — точна рівність.</param>
    /// <returns>Новий тест.</returns>
    /// <exception cref="DomainException"><c>ECR-CALC-0409</c> — версія не чернетка.</exception>
    /// <remarks>
    /// ⛔ Тести правляться лише в чернетці, як і формули. Дописаний в
    /// опубліковану версію тест перетворив би «зелений набір на момент
    /// публікації» на «зелений набір сьогодні» — тобто зняв би саме ту
    /// властивість, заради якої ФВ-9.12 його вимагає.
    /// </remarks>
    public MethodologyTestCaseEntity AddTestCase(
        string code, string inputJson, string expectedJson, decimal tolerance)
    {
        RequireDraft(DraftPart.TestSet);
        RequireTolerance(code, tolerance);

        return new MethodologyTestCaseEntity(Id, code, inputJson, expectedJson, tolerance);
    }

    /// <summary>Від'ємний допуск — відмова з ключем, а не <c>ArgumentOutOfRangeException</c> сутності.</summary>
    /// <remarks>
    /// ⛔ Допуск приходить із тіла <c>PUT …/tests/{code}</c>: інваріант сутності тест не пропускав,
    /// але кидав необроблений виняток — і клієнт отримував 500 замість «виправте поле».
    /// </remarks>
    private static void RequireTolerance(string code, decimal tolerance)
    {
        if (tolerance < 0)
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Допуск тесту «{code}» від'ємний: такий тест не пройде ніколи.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.testToleranceNegative",
                    ["code"] = code,
                });
        }
    }

    /// <summary>Змінює тест цієї версії. Лише для чернетки.</summary>
    /// <param name="testCase">Тест, який уже належить цій версії.</param>
    /// <param name="inputJson">Вхід прогону.</param>
    /// <param name="expectedJson">Очікувані виходи.</param>
    /// <param name="tolerance">Допуск.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CALC-0409</c> — версія не чернетка або тест чужий.
    /// </exception>
    public void EditTestCase(
        MethodologyTestCaseEntity testCase, string inputJson, string expectedJson, decimal tolerance)
    {
        ArgumentNullException.ThrowIfNull(testCase);

        RequireDraft(DraftPart.Tests);
        RequireOwn(testCase.MethodologyVersionId, OwnPart.Test, testCase.Code);
        RequireTolerance(testCase.Code, tolerance);

        testCase.Update(inputJson, expectedJson, tolerance);
    }

    /// <summary>Ставить формулі вираз, тип результату і одиницю.</summary>
    /// <param name="formula">Формула цієї версії.</param>
    /// <param name="expression">Вираз.</param>
    /// <param name="resultType">Тип результату.</param>
    /// <param name="outputUnitId">Одиниця; <c>null</c> — зняти.</param>
    /// <remarks>
    /// ⛔ Порядок кроків несучий. <c>SetOutputUnit</c> відхиляє одиницю на
    /// текстовому результаті, а <c>SetResultType</c> — текст на формулі, де
    /// одиниця вже стоїть. Тому одиниця знімається ПЕРШОЮ: інакше числову
    /// формулу з тоннами неможливо було б перевести в текст узагалі — і не
    /// через заборону, а через порядок викликів.
    /// </remarks>
    private static void Apply(
        MethodologyFormula formula, string expression, FormulaResultType resultType, int? outputUnitId)
    {
        formula.SetExpression(expression);
        formula.ClearOutputUnit();
        formula.SetResultType(resultType);

        if (outputUnitId is { } unit)
        {
            formula.SetOutputUnit(unit);
        }
    }

    /// <summary>Відхиляє формулу, яка належить іншій версії.</summary>
    /// <param name="formula">Формула, яку править виклик.</param>
    /// <remarks>
    /// ⛔ Не формальність. Формула адресується власним ключем, а версія —
    /// своїм; обробник, який прочитав їх окремо, без цієї перевірки правив би
    /// формулу ОПУБЛІКОВАНОЇ версії, тримаючи в руках чернетку — і перевірка
    /// стану версії була б зелена, бо дивилася б не на ту версію.
    /// </remarks>
    private void RequireOwn(MethodologyFormula formula)
    {
        if (formula.MethodologyVersionId != Id)
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"Формула «{formula.Code}» належить версії {formula.MethodologyVersionId}, "
                + $"а не {Id}: правити її через цю версію не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.formulaWrongVersion",
                    ["formulaCode"] = formula.Code,
                    ["ownerVersionId"] = formula.MethodologyVersionId.ToString(CultureInfo.InvariantCulture),
                    ["versionId"] = Id.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Відхиляє дочірній запис, який належить іншій версії.</summary>
    /// <param name="ownerVersionId">Версія, якій запис належить насправді.</param>
    /// <param name="part">Як називається запис у повідомленні (ключ каталогу + запасний український текст).</param>
    /// <param name="code">Код запису.</param>
    /// <remarks>
    /// ⛔ Та сама причина, що й у <see cref="RequireOwn(MethodologyFormula)"/>,
    /// і саме тому перевірка спільна: обробник читає версію і дочірній запис
    /// ОКРЕМИМИ запитами, і без звірки правив би вміст опублікованої версії,
    /// тримаючи в руках чернетку.
    /// </remarks>
    private void RequireOwn(int ownerVersionId, MethodologyPart part, string code)
    {
        if (ownerVersionId != Id)
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"{part.Fallback} «{code}» належить версії {ownerVersionId}, а не {Id}: "
                + "правити його через цю версію не можна.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.childWrongVersion",
                    ["what"] = part.Fallback,
                    [MethodologyPart.KeyDetail] = part.CatalogKey,
                    ["code"] = code,
                    ["ownerVersionId"] = ownerVersionId.ToString(CultureInfo.InvariantCulture),
                    ["versionId"] = Id.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Відхиляє зміну опублікованої версії.</summary>
    private void RequireDraft(MethodologyPart part)
    {
        if (Status != TemplateVersionStatus.Draft)
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"Версія {Version} у стані {Status}: змінювати {part.Fallback} не можна. "
                + "Опублікована версія незмінна — зміна це клон і нове вікно дії (ФВ-13.2).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.draftRequired",
                    ["what"] = part.Fallback,
                    [MethodologyPart.KeyDetail] = part.CatalogKey,
                    ["version"] = Version,
                    ["status"] = Status.ToString(),
                });
        }
    }

    /// <summary>
    /// Предмет відмови «змінювати/правити не можна»: ключ каталогу (<c>methodology.part.*</c>) для мови читача й
    /// запасний український текст для журналу. Текст для людини сервер збирає за <see cref="CatalogKey"/> (✎ 25.11).
    /// </summary>
    /// <param name="Code">Код частини; з нього складається ключ каталогу.</param>
    /// <param name="Fallback">Український текст — лише запасний (журнал, каталог недоступний).</param>
    /// <param name="Prefix">Родина ключів: <c>methodology.part</c> (що змінюємо) або <c>methodology.child</c> (чий запис).</param>
    private readonly record struct MethodologyPart(string Code, string Fallback, string Prefix)
    {
        /// <summary>Ім'я подробиці з ключем каталогу предмета (<c>{what}</c> у тексті).</summary>
        public const string KeyDetail = "whatKey";

        /// <summary>Ключ каталогу назви предмета.</summary>
        public string CatalogKey => $"{Prefix}.{Code}";
    }

    /// <summary>Що саме змінюють у версії (для <c>RequireDraft</c>).</summary>
    private static class DraftPart
    {
        private const string Family = "methodology.part";

        public static readonly MethodologyPart CalcModes = new("calcModes", "режими обчислення", Family);
        public static readonly MethodologyPart ScriptText = new("scriptText", "текст скрипта", Family);
        public static readonly MethodologyPart Engine = new("engine", "рушій", Family);
        public static readonly MethodologyPart ContentHash = new("contentHash", "контрольну суму", Family);
        public static readonly MethodologyPart Publish = new("publish", "публікацію", Family);
        public static readonly MethodologyPart FormulaSet = new("formulaSet", "склад формул", Family);
        public static readonly MethodologyPart Formulas = new("formulas", "формули", Family);
        public static readonly MethodologyPart ConstantSet = new("constantSet", "склад констант", Family);
        public static readonly MethodologyPart Constants = new("constants", "константи", Family);
        public static readonly MethodologyPart RuleSet = new("ruleSet", "склад правил", Family);
        public static readonly MethodologyPart Rules = new("rules", "правила", Family);
        public static readonly MethodologyPart CategoryRule = new("categoryRule", "правило категорії", Family);
        public static readonly MethodologyPart CategoryList = new("categoryList", "перелік категорій", Family);
        public static readonly MethodologyPart SubstanceSet = new("substanceSet", "склад речовин", Family);
        public static readonly MethodologyPart RequiredInputs = new("requiredInputs", "обов'язкові вхідні колонки", Family);
        public static readonly MethodologyPart OutputSet = new("outputSet", "склад виходів", Family);
        public static readonly MethodologyPart Outputs = new("outputs", "виходи", Family);
        public static readonly MethodologyPart TestSet = new("testSet", "склад тестів", Family);
        public static readonly MethodologyPart Tests = new("tests", "тести", Family);
    }

    /// <summary>Чий запис опинився не у своїй версії (для <c>RequireOwn</c>).</summary>
    private static class OwnPart
    {
        private const string Family = "methodology.child";

        public static readonly MethodologyPart Constant = new("constant", "Константа", Family);
        public static readonly MethodologyPart Rule = new("rule", "Правило", Family);
        public static readonly MethodologyPart CategoryRule = new("categoryRule", "Правило категорії", Family);
        public static readonly MethodologyPart Category = new("category", "Категорію", Family);
        public static readonly MethodologyPart Output = new("output", "Вихід", Family);
        public static readonly MethodologyPart Test = new("test", "Тест", Family);
        public static readonly MethodologyPart Substance = new("substance", "Речовину", Family);
        public static readonly MethodologyPart RequiredInput = new("requiredInput", "Обов'язкову вхідну колонку", Family);
    }
}
