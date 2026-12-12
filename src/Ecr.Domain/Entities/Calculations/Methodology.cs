// src/Ecr.Domain/Entities/Calculations/Methodology.cs
using System.Globalization;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Методологія розрахунку — **контейнер версій**, а не сама формула
/// (ФВ-9.1). Обчислює завжди конкретна версія, обрана за датою періоду.
/// </summary>
public sealed class Methodology : Entity<int>
{
    private readonly List<MethodologyVersion> _versions = [];

    private Methodology() { }

    public Methodology(EcrCode code, LocalizedText name)
    {
        Code = code.Value;
        NameL10n = name;
        IsActive = true;
    }

    public string Code { get; private set; } = null!;
    public LocalizedText NameL10n { get; private set; } = null!;
    public bool IsActive { get; private set; }

    /// <summary>
    /// Природа методології: обирається правилом, зашита в модуль, або лише
    /// віддає формули іншим (директива ПК-1 №05, поправка 6).
    /// </summary>
    /// <remarks>
    /// ⛔ Поле несуче, а не описове. <b>69 % формул корпусу живуть у
    /// <see cref="MethodologyKind.Bespoke"/>-модулях</b>, для яких правила
    /// прив'язки не існує в принципі: планувальник, який шукає його всім
    /// однаково, тихо не порахує <c>HSE400</c>, <c>Flert</c> і
    /// <c>Thermaloxidizer</c> — 1388 формул із 2013.
    /// <para>
    /// ⚠ <see cref="MethodologyKind.Library"/> — <b>не</b> ворота спільного
    /// використання. Перехресне <c>!Name</c> дозволене будь-якій методології
    /// через <see cref="MethodologyImport"/>; <c>Common</c> просто складається
    /// зі спільних формул цілком, а <c>ECW_C09_02_01</c> — звичайна
    /// <see cref="MethodologyKind.DataDriven"/> методологія з однією формулою,
    /// на яку посилаються п'ять інших.
    /// </para>
    /// </remarks>
    public MethodologyKind Kind { get; private set; }

    /// <summary>Група методологій; вона ж одиниця перемикання master (ФВ-13.10).</summary>
    public string? Group { get; private set; }

    public IReadOnlyList<MethodologyVersion> Versions => _versions;

    /// <summary>Додає версію до контейнера.</summary>
    /// <param name="version">Версія цієї методології.</param>
    /// <exception cref="DomainException">Номер версії вже зайнятий.</exception>
    public void AddVersion(MethodologyVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);

        // Номер версії — те, чим на неї посилаються в аудиті й у зрізах
        // подання. Два однакові номери роблять посилання неоднозначним
        // заднім числом (`UQ_MethodologyVersion`).
        if (_versions.Any(v => string.Equals(v.Version, version.Version, StringComparison.Ordinal)))
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"Версія {version.Version} методології {Code} уже існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.versionNumberTaken",
                    ["version"] = version.Version,
                    ["code"] = Code,
                });
        }

        _versions.Add(version);
    }

    /// <summary>Найбільша довжина назви методології, яку ставить перейменування (ms-rename).</summary>
    public const int MaxNameLength = 200;

    /// <summary>Мови за замовчуванням, коли реєстр мов не дав жодної (ms-rename; основне джерело — <c>sys_ecr.Language</c>, D-95).</summary>
    public static readonly IReadOnlyList<string> NameLanguages = ["en", "ru", "kz"];

    /// <summary>
    /// Перейменовує методологію: одна назва однаково для кожної мови інтерфейсу (рішення людини 08.12, ms-rename).
    /// </summary>
    /// <param name="name">Нова назва; пробіли по краях обрізаються; порожня чи <c>null</c> — назвою стає код.</param>
    /// <returns><c>true</c> — назва змінилася (є що журналювати).</returns>
    /// <exception cref="DomainException">
    /// Назва довша за <see cref="MaxNameLength"/> або з невидимими символами (<see cref="RequireVisibleName"/>) — <c>ECR-CALC-0422</c>.
    /// </exception>
    /// <remarks>
    /// ⚠ Код не змінюється: на нього посилаються скрипти (<c>!Name</c>), прив'язки й аудит. Назва — лише підпис
    /// для людини, як <see cref="Group"/>: без нової версії й без перерахунку.
    /// </remarks>
    /// <param name="languages">
    /// Мови реєстру (<c>sys_ecr.Language</c>): назва пишеться кожною, тож нова мова реєстру отримує назву одразу;
    /// <c>null</c> чи порожньо — <see cref="NameLanguages"/>.
    /// </param>
    public bool Rename(string? name, IReadOnlyCollection<string>? languages = null)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length > MaxNameLength)
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Назва методології довша за {MaxNameLength} символів ({trimmed.Length}).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.methodologyNameTooLong",
                    ["maxLength"] = MaxNameLength.ToString(CultureInfo.InvariantCulture),
                });
        }

        RequireVisibleName(trimmed);

        var value = trimmed.Length == 0 ? Code : trimmed;
        var values = (languages is { Count: > 0 } ? languages : NameLanguages)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(language => language, _ => value, StringComparer.OrdinalIgnoreCase);

        var unchanged = NameL10n.Values.Count == values.Count
                        && values.All(pair => NameL10n.Values.TryGetValue(pair.Key, out var old)
                                              && string.Equals(old, pair.Value, StringComparison.Ordinal));
        if (unchanged)
        {
            return false;
        }

        NameL10n = new LocalizedText(values);
        return true;
    }

    /// <summary>
    /// ✎ AZ-8: назва методології без невидимих символів (<see cref="Services.DisplayTextRules"/>): її бачить погоджувач, і
    /// U+202E чи нульова ширина підмінили б вигляд назви, яку він погоджує.
    /// </summary>
    /// <param name="name">Назва (будь-якою мовою).</param>
    /// <exception cref="DomainException"><c>ECR-CALC-0422</c> <c>err.ECR-CALC-0422.methodologyNameInvalidCharacters</c>.</exception>
    public static void RequireVisibleName(string? name)
    {
        if (Services.DisplayTextRules.HasHiddenCharacters(name))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                "Назва методології містить невидимі символи (керування, напрямок тексту, нульова ширина).",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CALC-0422.methodologyNameInvalidCharacters" });
        }
    }

    /// <summary>Ставить групу методології.</summary>
    /// <param name="group">Назва групи; <c>null</c> — поза групами.</param>
    /// <exception cref="DomainException">
    /// ✎ AZ-8: група з невидимими символами — <c>ECR-CALC-0422</c> <c>err.ECR-CALC-0422.methodologyGroupInvalidCharacters</c>:
    /// групу бачать у переліку поруч із назвою, тож і правило те саме.
    /// </exception>
    public void SetGroup(string? group)
    {
        if (Services.DisplayTextRules.HasHiddenCharacters(group))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                "Група методології містить невидимі символи (керування, напрямок тексту, нульова ширина).",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CALC-0422.methodologyGroupInvalidCharacters" });
        }

        Group = group;
    }

    /// <summary>
    /// Фільтр активності рядків (D-425): <c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>; <c>null</c> — фільтра немає
    /// (усі не-Land методології і новостворені).
    /// </summary>
    /// <remarks>
    /// ⛔ Не входить у <c>ContentHash</c> версії і змінюється без нової версії — як <see cref="Group"/> і
    /// <see cref="Kind"/>: це властивість контейнера, а не формули. Ціна: результат версії змінюється без нової
    /// версії; пом'якшення — запис у аудиті й ендпоінт під <c>Calculation.Publish</c>.
    /// </remarks>
    public string? RowActivityFilter { get; private set; }

    /// <summary>Ставить або знімає фільтр активності рядків.</summary>
    /// <param name="filter">Значення <c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>; <c>null</c> — зняти.</param>
    /// <exception cref="DomainException">Формат значення не той — <c>ECR-CALC-0422</c>.</exception>
    public void SetRowActivityFilter(string? filter)
    {
        if (filter is null)
        {
            RowActivityFilter = null;
            return;
        }

        var spec = RowActivityFilterSpec.TryParse(filter)
            ?? throw new DomainException(
                "ECR-CALC-0422",
                $"Фільтр активності рядків має вигляд КОД_ДОВІДНИКА:КОД_ЗАПИСУ, отримано «{filter}».",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.rowActivityFilterFormat",
                });

        RowActivityFilter = spec.Value;
    }

    /// <summary>
    /// ✎ D-565 (PERF-03): «трасувати проміжні кроки» — чи пишуться кроки трейсу
    /// (<c>calc.CalculationStep</c>) прогонами цієї методології. За замовчуванням <c>false</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Властивість КОНТЕЙНЕРА, а не версії — як <see cref="RowActivityFilter"/>, <see cref="Group"/> і
    /// <see cref="Kind"/>: прапор не змінює жодного числа (результати й входи пишуться однаково), не входить у
    /// <c>ContentHash</c> і вмикається одразу для наступних прогонів — без чернетки, золотого набору й
    /// публікації другою людиною (D-40). Саме так його й використовують: увімкнути, коли треба подивитися
    /// проміжні розрахунки, і вимкнути після. <c>TraceLevel</c> версії лишається — він визначає, ЩО пишеться,
    /// коли прапор увімкнено.
    /// <para>
    /// Вимкнено — прогін не пише жодного рядка <c>calc.CalculationStep</c>: на стенді Land це 83 % журналу
    /// транзакцій перерахунку (≈ 49 МБ трейсу на прогін і стільки ж на його прибирання, аудит PERF-03).
    /// </para>
    /// </remarks>
    public bool TraceSteps { get; private set; }

    /// <summary>Вмикає чи вимикає запис кроків трейсу (D-565).</summary>
    /// <param name="enabled">Нове значення прапора.</param>
    /// <returns><c>true</c> — значення змінилося (є що журналювати).</returns>
    public bool SetTraceSteps(bool enabled)
    {
        if (TraceSteps == enabled)
        {
            return false;
        }

        TraceSteps = enabled;
        return true;
    }

    /// <summary>Оголошує природу методології.</summary>
    /// <param name="kind">Обирається правилом, зашита в модуль або бібліотека.</param>
    public void SetKind(MethodologyKind kind) => Kind = kind;

    /// <summary>
    /// Чи потрібен публікації версії золотий набір (D-556).
    /// </summary>
    /// <remarks>
    /// ⛔ Версія <see cref="MethodologyKind.Library"/> золотого набору НЕ має: бібліотека не рахує ні для кого й виходів
    /// не оголошує (<c>outputInLibrary</c>, ECR-REQ-0422), тож ні очікувань, ні числа, які можна порівняти, у неї
    /// немає, а порожній набір не «зелений» (<c>ФВ-9.12</c>). Її поведінку перевіряють золоті набори методологій, що
    /// її імпортують. Усе інше в публікації (компіляція, статичні перевірки формул, одиниці, цикли залежностей,
    /// причина зміни, чинність) для бібліотеки лишається як є.
    /// </remarks>
    public bool RequiresGoldenSet => Kind != MethodologyKind.Library;

    /// <summary>
    /// Публікує версію з перевіркою, що вікна дії не перетинаються (ФВ-13.3).
    /// </summary>
    /// <param name="version">Версія-чернетка цієї методології.</param>
    /// <param name="publishedByUserId">Хто публікує; не автор (D-40).</param>
    /// <param name="changeReason">Причина зміни (ФВ-14.7).</param>
    /// <param name="effectiveFrom">Від якої дати версія чинна.</param>
    /// <param name="testsPassed">Чи зелений останній прогін тестів (ФВ-9.12).</param>
    /// <param name="utcNow">Час публікації в UTC.</param>
    /// <exception cref="DomainException">
    /// Версія належить іншій методології, або дату початку вже зайнято.
    /// </exception>
    /// <remarks>
    /// ⚠ Перевіряється саме **збіг дат початку**, а не перекриття інтервалів:
    /// кінця вікна не існує, версія чинна до початку наступної. Тому перетин
    /// можливий рівно в один спосіб — дві опубліковані версії від однієї дати,
    /// — і тоді <see cref="VersionOn"/> не має відповіді.
    /// </remarks>
    public void PublishVersion(
        MethodologyVersion version,
        int publishedByUserId,
        string changeReason,
        DateOnly effectiveFrom,
        bool testsPassed,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(version);

        // ⚠ ReferenceEquals, а не Contains. Entity<TId>.Equals порівнює Id і
        // повертає false для НЕЗБЕРЕЖЕНОЇ сутності — навіть проти себе самої.
        // Contains тут мовчки не знаходив би щойно доданої версії, і публікація
        // падала б із «не належить методології» на цілком правильному коді.
        if (!_versions.Any(v => ReferenceEquals(v, version)))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Версія {version.Version} не належить методології {Code}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.versionNotInMethodology",
                    ["version"] = version.Version,
                    ["code"] = Code,
                });
        }

        var clash = _versions.FirstOrDefault(
            v => v.IsPublished && v.EffectiveFrom == effectiveFrom);

        if (clash is not null)
        {
            throw new DomainException(
                "ECR-CALC-0409",
                $"Версія {clash.Version} уже чинна від {effectiveFrom:yyyy-MM-dd}: "
                + "дві опубліковані версії від однієї дати роблять вибір методології неоднозначним "
                + "(ФВ-13.3).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0409.effectiveDateTaken",
                    ["version"] = clash.Version,
                    ["effectiveFrom"] = effectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
        }

        version.Publish(publishedByUserId, changeReason, effectiveFrom, testsPassed, utcNow);
    }

    /// <summary>Версія, чинна на дату звітного періоду (ФВ-9.3).</summary>
    /// <param name="periodDate">Дата періоду, а не «сьогодні».</param>
    /// <returns>Версія або <c>null</c>, якщо на цю дату жодна не чинна.</returns>
    /// <remarks>
    /// ⚠ Береться остання версія, що почалася **не пізніше** за дату: кінця
    /// вікна не існує, і версія діє до початку наступної.
    ///
    /// ⛔ Тут стояло: «вибір однозначний **за побудовою** — саме тому
    /// <see cref="PublishVersion"/> не дає двом версіям почати одного дня».
    /// Твердження хибне, і різниця не теоретична. Перевірка публікації дивиться
    /// лише на <c>IsPublished</c>, а цей вибір бере ще й <c>Deprecated</c> —
    /// бо виведена з обігу версія лишається чинною для періодів, які вона
    /// рахувала. Пара «виведена + нова від тієї самої дати» перевірку
    /// проходить, і за рівних дат відповідь визначав порядок у списку.
    ///
    /// ⚠ Правило тепер задано один раз —
    /// <see cref="MethodologyVersionKey.Currency"/>, — і це **наш вибір**, а не
    /// відтворення: у чинній системі правила не існує взагалі (<c>H-24d-4</c>).
    /// </remarks>
    public MethodologyVersion? VersionOn(DateOnly periodDate)
        => _versions
            .Where(v => v.Status == TemplateVersionStatus.Published
                        || v.Status == TemplateVersionStatus.Deprecated)
            .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= periodDate)
            .OrderByDescending(
                v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id),
                MethodologyVersionKey.Currency)
            .FirstOrDefault();
}
