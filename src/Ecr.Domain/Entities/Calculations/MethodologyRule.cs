// src/Ecr.Domain/Entities/Calculations/MethodologyRule.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Правило прив'язки методології до рядків документа (ФВ-13.3, ФВ-13.8):
/// **умова**, а не жорсткий список <c>RowKey</c>.
/// </summary>
/// <remarks>
/// Правила впорядковані за <see cref="Priority"/>, **перший збіг виграє**
/// (ФВ-13.4). На тому самому механізмі будується матриця покриття: рядок, який
/// не зачепило жодне правило, видно до публікації, а не за розбіжністю в звіті.
///
/// ⚠ <b>Q-026.</b> У скелеті <c>05b</c> поле предиката звалося
/// <c>ConditionExpression</c> і описувалося як «умова діалекту методологій».
/// Це неможливо: діалект <c>Methodology</c> посилань на комірки документів
/// <b>не має</b> (<c>02b</c> §3.4) — він працює з підготовленими аргументами,
/// а зіставляти треба саме рядки документа. Третій діалект під це не
/// створюється (<c>D-92</c>: «система будується на двох діалектах і одному
/// парсері», <c>ФВ-9.5</c>). Тому предикат — <b>структурований</b>, як і в
/// решті пакета: <c>cfg.TableRelationDef.MatchJson</c>,
/// <c>cfg.CalculationBinding.MatchJson</c>, <c>cfg.FormulaDependency.FilterJson</c>.
/// Поле приведено до схеми <c>calc.MethodologyRule</c> (<c>02a</c> рядок 1069).
/// </remarks>
public sealed class MethodologyRule : Entity<int>
{
    private MethodologyRule() { }

    /// <summary>Створює правило.</summary>
    /// <param name="methodologyVersionId">Версія методології.</param>
    /// <param name="code">Код правила, унікальний у межах версії.</param>
    /// <param name="matchJson">Структурований предикат зіставлення рядків.</param>
    /// <param name="priority">Пріоритет; менше значення — вищий.</param>
    public MethodologyRule(int methodologyVersionId, EcrCode code, string matchJson, int priority)
    {
        MethodologyVersionId = methodologyVersionId;
        Code = code.Value;
        MatchJson = matchJson;
        Priority = priority;
        IsActive = true;
    }

    /// <summary>Префікс коду правила, виведеного з умови <c>rows from … where</c> скрипта.</summary>
    public const string DerivedCodePrefix = "SCRIPT_";

    /// <summary>Довжина тексту умови виведеного правила.</summary>
    public const int MaxConditionTextLength = 1000;

    /// <summary>
    /// ✎ integ-ms-script-rules: правило версії-скрипта, ВИВЕДЕНЕ з умови <c>where</c> (не написане людиною) — щоб підказки,
    /// код правила проблеми й застосовність обов'язкових входів працювали для скрипта так само, як для формульних правил.
    /// </summary>
    /// <param name="methodologyVersionId">Версія-скрипт.</param>
    /// <param name="ordinal">Порядковий номер (1…) — код <c>SCRIPT_n</c> і пріоритет.</param>
    /// <param name="matchJson">Предикат «ColumnDefId → значення» (один терм умови).</param>
    /// <param name="conditionText">Детермінований текст умови речення мовою скрипта (код правила для людини).</param>
    public static MethodologyRule Derived(int methodologyVersionId, int ordinal, string matchJson, string conditionText)
    {
        ArgumentNullException.ThrowIfNull(matchJson);
        ArgumentNullException.ThrowIfNull(conditionText);
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 1);

        return new MethodologyRule(
            methodologyVersionId,
            EcrCode.Create(DerivedCodePrefix + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            matchJson,
            ordinal)
        {
            IsDerived = true,
            ConditionText = conditionText.Length <= MaxConditionTextLength
                ? conditionText
                : conditionText[..(MaxConditionTextLength - 1)] + "\u2026",
        };
    }

    /// <summary>Правило виведене з умови скрипта (<see cref="Derived"/>), а не написане людиною.</summary>
    public bool IsDerived { get; private set; }

    /// <summary>Текст умови виведеного правила; <c>null</c> — правило написане людиною.</summary>
    public string? ConditionText { get; private set; }

    /// <summary>Як правило називати людині: текст умови виведеного правила, інакше код.</summary>
    public string DisplayCode => ConditionText is { Length: > 0 } text ? text : Code;

    /// <summary>Версія методології, якій належить правило.</summary>
    public int MethodologyVersionId { get; private set; }

    /// <summary>
    /// Код правила. Обов'язковий і унікальний у межах версії
    /// (<c>UQ_MethodologyRule (MethodologyVersionId, Code)</c>): перевірки
    /// перетину і покриття при публікації (ФВ-13.9) мають назвати, <b>яке саме</b>
    /// правило конфліктує, а не «одне з правил».
    /// </summary>
    public string Code { get; private set; } = null!;

    /// <summary>
    /// Структурований предикат зіставлення: посилається на <b>реєстри й
    /// атрибути</b>, а не на конкретні <c>RowKey</c> (ФВ-13.8).
    /// </summary>
    public string MatchJson { get; private set; } = null!;

    /// <summary>Менше значення — вищий пріоритет. Перший збіг виграє.</summary>
    public int Priority { get; private set; }

    /// <summary>Неактивне правило не бере участі ні в зіставленні, ні в матриці покриття.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Вмикає або вимикає правило.</summary>
    /// <param name="isActive">Чи бере правило участь у зіставленні.</param>
    /// <remarks>
    /// ⛔ Метод з'явився не заради екрана правил (його ще немає), а заради
    /// **клону версії**. Конструктор ставить <c>IsActive = true</c>, і клон,
    /// який не має чим повернути <c>false</c>, вмикав би вимкнене правило —
    /// тобто тихо змінював би те, ЩО ВЗАГАЛІ рахується (ФВ-13.4), у версії,
    /// зробленій «щоб нічого не змінювати».
    /// </remarks>
    public void SetActive(bool isActive) => IsActive = isActive;

    /// <summary>Переписує предикат і пріоритет наявного правила.</summary>
    /// <param name="matchJson">Новий структурований предикат.</param>
    /// <param name="priority">Новий пріоритет; менше значення — вищий.</param>
    /// <exception cref="DomainException">Порожній предикат — <c>ECR-CALC-0422</c>.</exception>
    /// <remarks>
    /// ⛔ Метод <c>internal</c>: єдиний вхід — <see cref="MethodologyVersion.EditRule"/>,
    /// бо правило не знає, опублікована його версія чи ні.
    ///
    /// ⛔ Порожній рядок відхиляється, а «вся таблиця» пишеться як <c>{}</c>.
    /// Різниця не косметична: <c>MethodologyResolver.Matches</c> ловить
    /// <c>JsonException</c> і вважає зламаний предикат таким, що не збігається
    /// НІ З ЧИМ, — тобто правило з порожнім рядком мовчки не рахувало б жодного
    /// рядка документа, і побачити це можна було б лише за нулями у звіті.
    /// </remarks>
    internal void Update(string matchJson, int priority)
    {
        if (string.IsNullOrWhiteSpace(matchJson))
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Правило «{Code}» без предиката: порожній рядок не збігається з жодним рядком "
                + "документа, а «вся таблиця» записується як `{}`.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.ruleNoPredicate",
                    ["code"] = Code,
                });
        }

        MatchJson = matchJson;
        Priority = priority;
    }
}
