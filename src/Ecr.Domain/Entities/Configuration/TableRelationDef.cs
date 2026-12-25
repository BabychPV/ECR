using System.Text.Json;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>Зв'язок між таблицями: дзеркало, rollup, посилання, каскад, перевірка, копія.</summary>
/// <remarks>
/// ⚠ Механізм **опційний** (<c>ФВ-2.12</c>): шаблон може не мати жодного
/// запису, і тоді його таблиці незалежні. Саме тому тут немає ані
/// обов'язкового зв'язку, ані «типового набору» — порожнеча є правильною
/// відповіддю, а не незаповненою конфігурацією.
///
/// ⛔ Налаштовується зв'язок **у вебі** (<c>ФВ-2.13</c>), тобто значення полів
/// приходять із мережі. Через це перевірки живуть тут, а не у формі: форма —
/// зручність, а домен — межа. Найдорожчі з них дві. Зв'язок таблиці саму із
/// собою СУБД відхиляє обмеженням <c>CK_Rel_NotSelf</c>, і без перевірки в
/// домені користувач діставав би не відмову форми, а помилку бази.
/// <see cref="OnSourceChange"/> — <c>tinyint</c> без обмеження в схемі, тобто
/// база прийняла б будь-яке значення до 255; невідомий код реакції потім
/// мовчки читався б як «нічого не робити», і зміна джерела перестала б
/// перераховувати приймач без жодного сліду.
/// </remarks>
public sealed class TableRelationDef : Entity<int>
{
    /// <summary>Перерахувати приймач при зміні джерела.</summary>
    public const byte OnSourceChangeRecalc = 0;

    /// <summary>Попередити людину, але правку прийняти.</summary>
    public const byte OnSourceChangeWarn = 1;

    /// <summary>Заблокувати зміну джерела.</summary>
    public const byte OnSourceChangeBlock = 2;

    private TableRelationDef() { }

    /// <summary>Створює зв'язок між двома таблицями версії.</summary>
    /// <param name="code">Код зв'язку; ним він адресується в API.</param>
    /// <param name="sourceTableDefId">Таблиця-джерело.</param>
    /// <param name="targetTableDefId">Таблиця-приймач.</param>
    /// <param name="kind">Вид зв'язку (<c>ФВ-2.12</c>).</param>
    /// <param name="matchJson">Як зіставляються рядки джерела і приймача.</param>
    /// <exception cref="DomainException">
    /// Таблиця пов'язується сама із собою або зіставлення порожнє.
    /// </exception>
    public TableRelationDef(EcrCode code, int sourceTableDefId, int targetTableDefId,
                            TableRelationKind kind, string matchJson)
    {
        Code = code.Value;
        Apply(sourceTableDefId, targetTableDefId, kind, matchJson, mapJson: null, OnSourceChangeRecalc);
        IsActive = true;
    }

    /// <summary>Код зв'язку — його ідентичність; після створення не змінюється.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Таблиця-джерело.</summary>
    public int SourceTableDefId { get; private set; }

    /// <summary>Таблиця-приймач.</summary>
    public int TargetTableDefId { get; private set; }

    /// <summary>Вид зв'язку.</summary>
    public TableRelationKind RelationKind { get; private set; }

    /// <summary>Як зіставляються рядки джерела і приймача.</summary>
    public string MatchJson { get; private set; } = null!;

    /// <summary>Які колонки на які.</summary>
    public string? MapJson { get; private set; }

    /// <summary>0 Recalc, 1 Warn, 2 Block — що робити при зміні джерела.</summary>
    public byte OnSourceChange { get; private set; }

    /// <summary>Чи діє зв'язок.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Перезаписує налаштування зв'язку.</summary>
    /// <param name="sourceTableDefId">Таблиця-джерело.</param>
    /// <param name="targetTableDefId">Таблиця-приймач.</param>
    /// <param name="kind">Вид зв'язку.</param>
    /// <param name="matchJson">Як зіставляються рядки.</param>
    /// <param name="mapJson">Які колонки на які; <c>null</c> — перенесення немає.</param>
    /// <param name="onSourceChange">Реакція на зміну джерела: 0 Recalc, 1 Warn, 2 Block.</param>
    /// <param name="isActive">Чи діє зв'язок.</param>
    /// <exception cref="DomainException">
    /// Таблиця пов'язується сама із собою, зіставлення порожнє або реакція
    /// на зміну джерела невідома.
    /// </exception>
    public void Update(int sourceTableDefId, int targetTableDefId, TableRelationKind kind,
                       string matchJson, string? mapJson, byte onSourceChange, bool isActive)
    {
        Apply(sourceTableDefId, targetTableDefId, kind, matchJson, mapJson, onSourceChange);
        IsActive = isActive;
    }

    /// <summary>The refusal of a relation of a table with itself.</summary>
    /// <param name="code">Code of the relation.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="tableName">Name of the table for the sentence; <c>null</c> - whoever refuses does not know it.</param>
    public static DomainException SelfLink(string code, int tableDefId, LocalizedText? tableName = null)
        => new(
            "ECR-TMPL-0422",
            $"Зв'язок {code} пов'язує таблицю {tableDefId} саму із собою. " +
            "Це заборонено обмеженням CK_Rel_NotSelf: зіставляти рядки таблиці з її ж рядками " +
            "означає або тотожність, або цикл, і жодне з двох не є зв'язком.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.relationSelfLink",
                ["relationCode"] = code,
                ["tableDefId"] = tableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["tableName"] = tableName ?? new LocalizedText(),
            });

    /// <summary>Спільна перевірка для створення і правки.</summary>
    /// <param name="sourceTableDefId">Таблиця-джерело.</param>
    /// <param name="targetTableDefId">Таблиця-приймач.</param>
    /// <param name="kind">Вид зв'язку.</param>
    /// <param name="matchJson">Як зіставляються рядки.</param>
    /// <param name="mapJson">Які колонки на які.</param>
    /// <param name="onSourceChange">Реакція на зміну джерела.</param>
    /// <exception cref="DomainException">Будь-яка з перевірок не пройшла.</exception>
    private void Apply(int sourceTableDefId, int targetTableDefId, TableRelationKind kind,
                       string matchJson, string? mapJson, byte onSourceChange)
    {
        if (sourceTableDefId == targetTableDefId)
        {
            throw SelfLink(Code, sourceTableDefId);
        }

        if (string.IsNullOrWhiteSpace(matchJson))
        {
            // ⛔ Зв'язок без зіставлення виглядає налаштованим і не з'єднує
            // жодного рядка. Це та сама мовчазна порожнеча, заради якої в
            // `PeriodAccessRuleDef` завели `CK_PAR_Kind`.
            throw new DomainException(
                "ECR-TMPL-0422",
                $"Зв'язок {Code} не має зіставлення рядків (MatchJson). " +
                "Без нього він не з'єднує жодного рядка, лишаючись на вигляд налаштованим.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.relationMatchRequired",
                    ["relationCode"] = Code,
                });
        }

        // ⛔ UI-аудит, lane 7 (`Q-337`): форма "New relation" приймала геть
        // будь-який текст у `Row matching` — `totally not valid syntax {{{ ???`
        // зберігався успішно (`200 OK`) і повертався буквально при наступному
        // `GET`. Перевірка тут — та сама, що вже `RegistryRuleDef.SetParameters`/
        // `RegistryEntryLink` (синтаксис JSON, і саме ОБ'ЄКТ — той самий
        // взірець структурованого предиката, що документований поруч
        // `cfg.TableRelationDef.MatchJson`/`cfg.CalculationBinding.MatchJson`/
        // `cfg.FormulaDependency.FilterJson`, усі — JSON-об'єкти, `{}` як
        // порожній/catch-all запис). Це відхиляє і `"true"` (валідний JSON,
        // але не об'єкт) — семантично марний предикат для Rollup-зв'язку, що
        // фактично дає крос-джойн, БЕЗ жодного натяку, що це, ймовірно, не те,
        // що малося на увазі.
        //
        // ⚠ Глибша перевірка — що коди колонок/рядків усередині справді
        // існують у джерельній/цільовій таблиці — НЕ зроблена: для цього
        // потрібна схема самого предиката (які ключі означають що), а
        // жодного обробника/матчера, що РЕАЛЬНО читає `MatchJson` цього
        // зв'язку під час роботи, у застосунку ще немає (на відміну від
        // `MethodologyRuleMatcher` для методологій) — вигадувати цю схему
        // значило б вигадати бізнес-факт, не судження про те, як писати код.
        try
        {
            using var parsed = JsonDocument.Parse(matchJson);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new DomainException(
                    "ECR-TMPL-0422",
                    $"Зіставлення рядків (MatchJson) зв'язку {Code} має бути JSON-об'єктом " +
                    "(`{}` — весь перелік), а не іншим значенням JSON.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.relationMatchNotObject",
                        ["relationCode"] = Code,
                    });
            }
        }
        catch (JsonException ex)
        {
            throw new DomainException(
                "ECR-TMPL-0422",
                $"Зіставлення рядків (MatchJson) зв'язку {Code} не є валідним JSON: {ex.Message}",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.relationMatchInvalidJson",
                    ["relationCode"] = Code,
                });
        }

        if (onSourceChange > OnSourceChangeBlock)
        {
            throw new DomainException(
                "ECR-TMPL-0422",
                $"Невідома реакція на зміну джерела: {onSourceChange}. " +
                $"Допустимі — {OnSourceChangeRecalc} Recalc, {OnSourceChangeWarn} Warn, " +
                $"{OnSourceChangeBlock} Block.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.relationUnknownOnSourceChange",
                    ["onSourceChange"] = onSourceChange.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        SourceTableDefId = sourceTableDefId;
        TargetTableDefId = targetTableDefId;
        RelationKind = kind;
        MatchJson = matchJson;
        MapJson = string.IsNullOrWhiteSpace(mapJson) ? null : mapJson;
        OnSourceChange = onSourceChange;
    }
}
