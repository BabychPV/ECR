using Ecr.Application.Ports;

namespace Ecr.Application.Localization;

/// <summary>
/// Правила каталогу як **чисті функції**: fallback, підстановка ключа і форма
/// <c>ETag</c>.
/// </summary>
/// <remarks>
/// Винесені окремо від сховища навмисно. Це єдине місце, де записано, що
/// **порожнеча не повертається ніколи**, — а перевірити його без бази і без
/// HTTP означає, що правило можна прогнати на кожній збірці, а не «коли
/// дійдуть руки до інтеграційних».
/// </remarks>
public static partial class UiStringResolver
{
    /// <summary>Мова, якою підмінюється відсутній переклад.</summary>
    /// <remarks>
    /// Збігається з <c>sys_ecr.Language.IsDefault</c> у seed. Константа тут —
    /// не дубль, а межа: якщо в базі мову за замовчуванням зняли, каталог має
    /// однаково чимось підмінювати, а не віддавати порожнечу.
    /// </remarks>
    public const string DefaultLanguage = "en";

    /// <summary>Префікс ключів текстів помилок (<c>ФВ-14.9a</c>, <c>D-111</c>).</summary>
    public const string ErrorKeyPrefix = "err.";

    /// <summary>Накладає рядки мови поверх рядків мови за замовчуванням.</summary>
    /// <param name="defaults">Каталог мови за замовчуванням.</param>
    /// <param name="requested">Каталог запитаної мови; може бути неповним.</param>
    /// <returns>Повний набір ключів обох мов.</returns>
    public static IReadOnlyDictionary<string, string> Compose(
        IReadOnlyDictionary<string, string> defaults,
        IReadOnlyDictionary<string, string> requested)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(requested);

        // ⚠ Ключі беруться з ОБОХ мов, а не з запитаної: інакше нова мова з
        // трьома перекладами дала б екран із трьома підписами замість повного
        // з англійськими вкрапленнями. Одна забута локалізація не має ламати
        // екран.
        var result = new Dictionary<string, string>(defaults, StringComparer.Ordinal);
        foreach (var (key, value) in requested)
        {
            if (!string.IsNullOrEmpty(value))
            {
                result[key] = value;
            }
        }

        return result;
    }

    /// <summary>
    /// Те саме зіставлення, але **без підміни**: переклад як він є (<c>BE-13</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Дзеркало <see cref="Compose"/>, і визначення «перекладу немає» в них
    /// мусить бути одне: ключа немає АБО значення порожнє. Якби порожній рядок
    /// тут рахувався перекладом, покриття показувало б 100 % для мови, половина
    /// якої на екрані англійська.
    ///
    /// ⚠ Ключі — лише з мови за замовчуванням: рядок, якого в еталоні немає,
    /// перекладати нема з чого, і в покритті він дав би «перекладено більше, ніж
    /// усього».
    /// </remarks>
    /// <param name="defaults">Каталог мови за замовчуванням.</param>
    /// <param name="requested">Каталог запитаної мови; може бути неповним.</param>
    /// <param name="customized">✎ C-01: ключі, чий переклад записала людина (<c>null</c> — жодного).</param>
    public static IReadOnlyList<UiStringRawRow> ComposeRaw(
        IReadOnlyDictionary<string, string> defaults,
        IReadOnlyDictionary<string, string> requested,
        IReadOnlySet<string>? customized = null)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(requested);

        return [.. defaults
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                var value = requested.TryGetValue(pair.Key, out var found) && !string.IsNullOrEmpty(found) ? found : null;

                return new UiStringRawRow(pair.Key, pair.Value, value, value is not null && customized?.Contains(pair.Key) == true);
            })];
    }

    /// <summary>Текст за ключем або **сам ключ**, якщо його немає ніде.</summary>
    /// <param name="catalog">Каталог мови.</param>
    /// <param name="key">Ключ.</param>
    public static string Resolve(UiStringCatalog catalog, string key)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrEmpty(key);

        // ⛔ Порожній рядок не повертається ніколи. Порожній підпис у UI — це
        // кнопка без назви: користувач не знає ні що вона робить, ні кому про
        // це сказати. Ключ принаймні називає місце.
        return catalog.Strings.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)
            ? value
            : key;
    }

    /// <summary>Текст помилки з ТОГО САМОГО каталогу (<c>ФВ-14.9a</c>).</summary>
    /// <param name="catalog">Каталог мови.</param>
    /// <param name="errorCode">Код із каталогу помилок, напр. <c>ECR-PWD-0428</c>.</param>
    public static string ResolveError(UiStringCatalog catalog, string errorCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(errorCode);
        return Resolve(catalog, ErrorKeyPrefix + errorCode);
    }

    /// <summary>
    /// Підстановки для шаблону <c>messageKey</c> із подробиць відмови: усе, крім самого
    /// <c>messageKey</c>, текстом за інваріантною культурою.
    /// </summary>
    /// <remarks>
    /// ⛔ Клас дефекту <c>D1</c>: брати лише <c>string</c> означало мовчки губити числа —
    /// <c>["maxLength"] = 64</c> лишав користувачу <c>{maxLength}</c> фігурними дужками, хоча
    /// поле в подробицях було. Числа, дати й перелічення — <see cref="IFormattable"/>
    /// (інваріантно: культура запиту тут не вирішує, текст однаковий у звіті й у журналі),
    /// <c>bool</c> — <c>true</c>/<c>false</c>. Решта (колекції, вкладені об'єкти) у речення не
    /// підставляється: їхній <c>ToString()</c> — назва типу, гірша за дужки.
    /// </remarks>
    /// <param name="details">Подробиці винятку; <c>null</c> — порожньо.</param>
    public static IReadOnlyDictionary<string, string> Parameters(IReadOnlyDictionary<string, object?>? details)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (details is null)
        {
            return result;
        }

        foreach (var (key, value) in details)
        {
            if (string.Equals(key, MessageKeyDetail, StringComparison.Ordinal))
            {
                continue;
            }

            var text = value switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => RowKeyText.ListOf(key, value),
            };

            if (text is not null)
            {
                result[key] = text;
            }
        }

        return result;
    }

    /// <summary>Ім'я подробиці з ключем каталогу для причини відмови (<c>{reason}</c>).</summary>
    public const string ReasonKeyDetail = "reasonKey";

    /// <summary>
    /// Підміняє <c>{reason}</c> текстом каталогу за ключем <see cref="ReasonKeyDetail"/>
    /// (T1-05): без цього користувач бачив технічне ім'я причини
    /// («InsufficientGrantLevel»). Ключа немає або тексту в каталозі немає —
    /// підстановки лишаються як є.
    /// </summary>
    /// <remarks>
    /// Кінцева крапка тексту знімається: шаблони пишуть «{reason}.» самі.
    /// The text of the reason may have parameters of its own: they are filled here, the sentence is filled in one pass.
    /// </remarks>
    /// <param name="catalog">Каталог мови запиту.</param>
    /// <param name="parameters">Підстановки з <see cref="Parameters"/>.</param>
    public static IReadOnlyDictionary<string, string> WithLocalizedReason(
        UiStringCatalog catalog, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(parameters);

        if (!parameters.TryGetValue(ReasonKeyDetail, out var key)
            || !catalog.Strings.TryGetValue(key, out var text)
            || string.IsNullOrWhiteSpace(text))
        {
            return parameters;
        }

        return new Dictionary<string, string>(parameters, StringComparer.Ordinal)
        {
            ["reason"] = Format(text.TrimEnd('.'), parameters),
        };
    }

    /// <summary>Ім'я подробиці з ключем каталогу предмета відмови (<c>{what}</c>), ✎ 25.11.</summary>
    public const string WhatKeyDetail = "whatKey";

    /// <summary>
    /// Підміняє <c>{what}</c> текстом каталогу за ключем <see cref="WhatKeyDetail"/>: предмет відмови («склад формул»,
    /// «Константа») доходив до читача українським літералом. Ключа чи тексту немає — лишається запасний <c>what</c>.
    /// </summary>
    /// <param name="catalog">Каталог мови запиту.</param>
    /// <param name="parameters">Підстановки з <see cref="Parameters"/>.</param>
    public static IReadOnlyDictionary<string, string> WithLocalizedWhat(
        UiStringCatalog catalog, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(parameters);

        if (!parameters.TryGetValue(WhatKeyDetail, out var key)
            || !catalog.Strings.TryGetValue(key, out var text)
            || string.IsNullOrWhiteSpace(text))
        {
            return parameters;
        }

        return new Dictionary<string, string>(parameters, StringComparer.Ordinal)
        {
            ["what"] = text,
        };
    }

    /// <summary>Parameters whose value is the key of one period.</summary>
    private static readonly string[] PeriodKeyParameters = ["sourcePeriodKey"];

    /// <summary>
    /// Puts the name of a period in the language of the reader in the place of its key: <c>202601</c> becomes «January 2026», or «Q1 2026» when
    /// <see cref="PeriodKindDetail"/> says that the project has quarters (<see cref="PeriodName"/>). A value that has no name stays as it is.
    /// </summary>
    /// <param name="catalog">Каталог мови запиту.</param>
    /// <param name="parameters">Підстановки.</param>
    public static IReadOnlyDictionary<string, string> WithLocalizedPeriods(
        UiStringCatalog catalog, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(parameters);

        Dictionary<string, string>? result = null;
        foreach (var name in PeriodKeyParameters)
        {
            if (parameters.TryGetValue(name, out var raw)
                && PeriodName(catalog, parameters.GetValueOrDefault(PeriodKindDetail), raw) is { } period)
            {
                result ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                result[name] = period;
            }
        }

        // The number of a period is a month, a quarter or a period of the project's own: it is named only when the kind is known.
        if (parameters.TryGetValue(PeriodKindDetail, out var kind))
        {
            foreach (var name in KindedPeriodParameters)
            {
                if (parameters.TryGetValue(name, out var raw)
                    && PeriodKeyPattern().Replace(raw, match => PeriodName(catalog, kind, match.Value) ?? match.Value) is var named
                    && !string.Equals(named, raw, StringComparison.Ordinal))
                {
                    result ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                    result[name] = named;
                }
            }
        }

        return result ?? parameters;
    }

    /// <summary>A list of periods (<c>202603, 202608</c>) as a text for the sentence.</summary>
    public const string PeriodsParameter = "periods";

    /// <summary>One period of a project (<c>202603</c>).</summary>
    public const string PeriodKeyParameter = "periodKey";

    /// <summary>Every name under which a refusal may put the keys of periods into its text.</summary>
    private static readonly string[] KindedPeriodParameters = [PeriodsParameter, PeriodKeyParameter, "period", "month", "months"];

    /// <summary>
    /// The first bare key of a period (<c>202602</c>) in the parameters: a month, a quarter or a year only with the kind beside it; <c>null</c> - none.
    /// </summary>
    /// <param name="parameters">Parameters of the message.</param>
    public static string? PeriodKeyIn(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return KindedPeriodParameters
            .Select(name => parameters.TryGetValue(name, out var raw) && PeriodKeyPattern().Match(raw) is { Success: true } key ? key.Value : null)
            .FirstOrDefault(key => key is not null);
    }

    /// <summary>Beside a key of a period or <see cref="PeriodsParameter"/>: the name of the <c>PeriodKind</c> of the project.</summary>
    public const string PeriodKindDetail = "periodKind";

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\d+])\d{6}(?!\d)")]
    private static partial System.Text.RegularExpressions.Regex PeriodKeyPattern();

    /// <summary>
    /// The period (<c>202602</c> or <c>2026-02</c>) as the screens call it (<c>formatPeriodKey</c> of the client): February 2026, Q2 2026, 2026;
    /// <c>null</c> - it is no period of that kind, or there is no text for it.
    /// </summary>
    /// <param name="catalog">Catalog of the reader's language.</param>
    /// <param name="kind">Name of the <c>PeriodKind</c> of the project; <c>null</c> - not known, the period is a month.</param>
    /// <param name="raw">Raw value.</param>
    public static string? PeriodName(UiStringCatalog catalog, string? kind, string raw)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(raw);

        var digits = raw.Length == 7 && raw[4] == '-' ? raw.Remove(4, 1) : raw;
        if (digits.Length != 6
            || !int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var periodKey)
            || periodKey % 100 == 0)
        {
            return null;
        }

        var year = digits[..4];
        var sequence = (periodKey % 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
        (string? Key, int Last) name = kind switch
        {
            null or nameof(Domain.Enums.PeriodKind.Monthly) => ("periods.monthOf", 12),
            nameof(Domain.Enums.PeriodKind.Quarterly) => ("periods.quarterOf", 4),
            nameof(Domain.Enums.PeriodKind.Custom) => ("periods.customOf", 99),
            _ => (null, 0),
        };
        if (name.Key is null)
        {
            return kind == nameof(Domain.Enums.PeriodKind.Yearly) ? year : null;
        }

        var month = catalog.Strings.GetValueOrDefault($"periods.month.{sequence}");
        return periodKey % 100 > name.Last
               || !catalog.Strings.TryGetValue(name.Key, out var pattern) || string.IsNullOrWhiteSpace(pattern)
               || (name.Key == "periods.monthOf" && string.IsNullOrWhiteSpace(month))
            ? null
            : Format(pattern, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["year"] = year,
                ["month"] = month ?? string.Empty,
                ["quarter"] = sequence,
                ["sequence"] = sequence,
            });
    }

    /// <summary>The states of a permit; their labels are <c>permits.state.*</c>, the ones of its page.</summary>
    private const string PermitFamily = "permit";

    /// <summary>The levels of a participant of a document.</summary>
    private const string LevelFamily = "level";

    /// <summary>
    /// Puts the name of a right beside its code: <c>Document.View</c> becomes <c>View documents (Document.View)</c>. The code stays, the
    /// administrator looks for it in the list of rights; a code without a name in the catalogue stays alone.
    /// </summary>
    /// <param name="catalog">Catalogue in the language of the reader.</param>
    /// <param name="parameters">Parameters.</param>
    public static IReadOnlyDictionary<string, string> WithLocalizedPermission(
        UiStringCatalog catalog, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(parameters);

        return parameters.TryGetValue("permission", out var code) && PermissionName(catalog, code) is { } name
            ? new Dictionary<string, string>(parameters, StringComparer.Ordinal) { ["permission"] = name }
            : parameters;
    }

    /// <summary>Name of a right with its code in brackets; <c>null</c> - the catalogue has no name for it.</summary>
    /// <param name="catalog">Catalogue in the language of the reader.</param>
    /// <param name="code">Code of the right.</param>
    public static string? PermissionName(UiStringCatalog catalog, string code)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        return catalog.Strings.TryGetValue($"permission.{code}", out var name) && !string.IsNullOrWhiteSpace(name) ? $"{name} ({code})" : null;
    }

    /// <summary>
    /// Які підстановки повідомлення — НАЗВИ СТАНІВ (<c>Grace</c>, <c>Published</c>) і з якого словника
    /// <c>status.&lt;родина&gt;.*</c> їх перекладати (T2-09).
    /// </summary>
    private static readonly Dictionary<string, (string Parameter, string Family)[]> StateParameters =
        new(StringComparer.Ordinal)
        {
            ["err.ECR-JOB-0409.notActive"] = [("state", "job")],
            ["err.ECR-JOB-0409.notFailed"] = [("state", "job")],
            ["err.ECR-JOB-0409.consistencyCheckRunning"] = [("state", "job")],
            ["err.ECR-TMPL-0409.alreadyPublishedOrDeprecated"] = [("status", "version")],
            ["err.ECR-TMPL-0409.deprecateRequiresPublished"] = [("status", "version")],
            ["err.ECR-TMPL-0409.structurallyFrozen"] = [("status", "version")],
            ["err.ECR-CALC-0409.draftRequired"] = [("status", "version")],
            ["err.ECR-DOC-0409.reopenWrongState"] = [("status", "sheet")],
            ["err.ECR-DOC-0409.submitWrongState"] = [("status", "sheet")],
            ["err.ECR-DOC-0409.approveWrongState"] = [("status", "sheet")],
            ["err.ECR-DOC-0409.rejectWrongState"] = [("status", "sheet")],
            ["err.ECR-DOC-0409.recallWrongState"] = [("status", "sheet")],
            ["err.ECR-PRD-0409.reopenOnlyClosed"] = [("state", "period")],
            ["err.ECR-PRJ-0422.notDraft"] = [("status", "project")],
            ["err.ECR-PRD-0409.archiveNotActive"] = [("status", "project")],
            ["err.ECR-PRM-4096.notDraft"] = [("status", PermitFamily)],
            ["err.ECR-PRM-4096.notActive"] = [("status", PermitFamily)],
            ["err.ECR-DOC-0409.rekeyLocked"] = [("reason", "sheet")],
            ["err.ECR-DOC-0409.deleteNotDraft"] = [("reason", "sheet")],
            ["err.ECR-ACCS-0403.editAssignmentLevelAboveOwn"] = [("level", LevelFamily), ("ownLevel", LevelFamily)],
        };

    /// <summary>
    /// Підміняє в підстановках сиру назву стану («Grace», «Published») підписом каталогу
    /// <c>status.&lt;родина&gt;.&lt;стан&gt;</c> мовою читача (T2-09): ru/kz повідомлення читалося як
    /// «состояние периода — Grace». Стану немає в каталозі чи повідомлення не в переліку — без змін.
    /// </summary>
    /// <param name="catalog">Каталог мови запиту.</param>
    /// <param name="messageKey">Ключ повідомлення.</param>
    /// <param name="parameters">Підстановки.</param>
    public static IReadOnlyDictionary<string, string> WithLocalizedStates(
        UiStringCatalog catalog, string messageKey, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(messageKey);
        ArgumentNullException.ThrowIfNull(parameters);

        if (!StateParameters.TryGetValue(messageKey, out var targets))
        {
            return parameters;
        }

        Dictionary<string, string>? result = null;
        foreach (var (name, family) in targets)
        {
            if (parameters.TryGetValue(name, out var raw) && StateLabel(catalog, family, raw) is { } label)
            {
                result ??= new Dictionary<string, string>(parameters, StringComparer.Ordinal);
                result[name] = label;
            }
        }

        return result ?? parameters;
    }

    /// <summary>The label of a state; <c>null</c> - the catalogue has none.</summary>
    private static string? StateLabel(UiStringCatalog catalog, string family, string raw)
    {
        // A level of a participant as its dialog calls it; the level of a manager is not given there and has the name of the role page.
        string[] keys = family switch
        {
            PermitFamily => [$"permits.state.{raw}"],
            LevelFamily => [$"editAssign.level.{raw}", $"enum.grantLevel.{raw}"],
            _ => [$"status.{family}.{raw}"],
        };

        return Array.Find([.. keys.Select(k => catalog.Strings.GetValueOrDefault(k))], text => !string.IsNullOrWhiteSpace(text));
    }

    /// <summary>
    /// Чи однакові два набори підстановок за вмістом; <c>null</c> і порожній — однакові.
    /// </summary>
    public static bool SameParameters(
        IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        var a = left ?? EmptyParameters;
        var b = right ?? EmptyParameters;
        return a.Count == b.Count
               && a.All(pair => b.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal));
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyParameters = new Dictionary<string, string>();

    /// <summary>Ім'я подробиці з ключем каталогу тексту відмови.</summary>
    public const string MessageKeyDetail = "messageKey";

    /// <summary>
    /// Підставляє <c>{name}</c> у шаблон значеннями з <paramref name="parameters"/>
    /// (`Q-304`).
    /// </summary>
    /// <remarks>
    /// ⚠ Той самий синтаксис підстановки, що й клієнтський <c>t()</c>
    /// (`shared/i18n/index.ts`): один формат плейсхолдера в обох місцях, де
    /// текст каталогу підставляється зі змінними частинами — сервер (тут,
    /// `health.*`) і клієнт (`err.*`, підписи інтерфейсу). Ключ без
    /// підстановки в <paramref name="parameters"/> лишається як є — так само,
    /// як клієнтський `t()` лишає невідомий `{ім'я}` непідставленим, а не
    /// кидає виняток на кожному застарілому шаблоні каталогу.
    /// </remarks>
    /// <param name="template">Текст із каталогу, вже розв'язаний за ключем.</param>
    /// <param name="parameters">Підстановки; <c>null</c> — текст лишається без змін.</param>
    public static string Format(string template, IReadOnlyDictionary<string, string>? parameters)
    {
        ArgumentNullException.ThrowIfNull(template);

        if (parameters is null || parameters.Count == 0)
        {
            return template;
        }

        return PlaceholderPattern().Replace(
            template,
            match => parameters.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
    }

    /// <summary>Набір плейсхолдерів шаблону (<c>{0}</c>, <c>{name}</c>), без повторів, упорядкований.</summary>
    /// <param name="template">Текст каталогу.</param>
    public static IReadOnlyList<string> Placeholders(string template)
    {
        ArgumentNullException.ThrowIfNull(template);

        return [.. PlaceholderPattern().Matches(template)
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Чи збігається НАБІР плейсхолдерів перекладу з оригіналом (<c>BE-13</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Набір, а не послідовність: переклад має право переставити
    /// <c>{from}</c> і <c>{to}</c> місцями й повторити один двічі — порядок слів
    /// у мовах різний. Загублений чи перейменований плейсхолдер — дефект:
    /// <see cref="Format"/> лишить <c>{nmae}</c> у тексті як є, і побачить це
    /// вже користувач. Регістр значущий — так само, як у підстановці.
    /// </remarks>
    /// <param name="reference">Текст мовою за замовчуванням.</param>
    /// <param name="translation">Переклад.</param>
    public static bool SamePlaceholders(string reference, string translation)
        => Placeholders(reference).SequenceEqual(Placeholders(translation), StringComparer.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex(@"\{(\w+)\}")]
    private static partial System.Text.RegularExpressions.Regex PlaceholderPattern();

    /// <summary>
    /// <c>ETag</c> області.
    /// </summary>
    /// <remarks>
    /// ⚠ Версія каталогу одна на систему (<c>sys_ecr.UiStringRevision</c> має
    /// <c>CHECK (Id = 1)</c>), тому область мусить входити в сам <c>ETag</c>.
    /// Інакше клієнт, що закешував публічний зріз, отримав би <c>304</c> на
    /// запит приватного — і показав би сторінку входу замість застосунку.
    /// </remarks>
    /// <param name="scope">Область.</param>
    /// <param name="languageCode">Мова: різні мови — різний вміст.</param>
    /// <param name="revision">Версія каталогу.</param>
    public static string ETag(UiStringScope scope, string languageCode, int revision)
        => $"\"{scope.ToString().ToLowerInvariant()}-{languageCode}-{revision}\"";

    /// <summary>Чи збігається <c>If-None-Match</c> із поточним <c>ETag</c>.</summary>
    /// <param name="ifNoneMatch">Заголовок запиту; може містити кілька значень.</param>
    /// <param name="currentETag">Поточний <c>ETag</c> області.</param>
    /// <returns><c>true</c> — віддавати <c>304</c>.</returns>
    public static bool IsNotModified(string? ifNoneMatch, string currentETag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            return false;
        }

        foreach (var candidate in ifNoneMatch.Split(','))
        {
            var trimmed = candidate.Trim();

            // Слабкий валідатор (`W/"…"`) для каталогу рівносильний сильному:
            // байтова тотожність нас не цікавить, збіг версії — цілком.
            if (trimmed.StartsWith("W/", StringComparison.Ordinal))
            {
                trimmed = trimmed[2..];
            }

            if (string.Equals(trimmed, currentETag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
