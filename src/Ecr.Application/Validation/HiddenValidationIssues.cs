using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Validation;

/// <summary>
/// Зауваження валідації, яких читач не бачить через заборону (S6, ФВ-6.6), —
/// одним знеособленим повідомленням замість мовчання.
/// </summary>
/// <remarks>
/// ⛔ Що було після S6: повідомлення про приховані таблиці й колонки просто
/// відкидалися. Користувач, чиї ЄДИНІ зауваження лежать під забороною, бачив
/// «зауважень немає» — а «Подати» відмовляло, бо подання рахує аркуш цілком.
/// Зелений напис під документом, який подати не можна, — неправда про
/// готовність (той самий клас, що й `A7-04`).
///
/// ⚠ Знеособлене — ЦІЛКОМ: без числа прихованих, без таблиці, рядка, колонки й
/// тексту правила. Кожна з цих подробиць — зміст прихованого, і саме його
/// заборона й закриває. Лише код <see cref="ErrorCodes.SubmitBlocked"/> і
/// ключ каталогу <see cref="MessageKey"/>.
///
/// ⚠ Лише для <c>Error</c>: подання блокує саме він. Приховані попередження
/// нічого не блокують — їх відкидає фільтр, як і раніше.
/// </remarks>
public static class HiddenValidationIssues
{
    /// <summary>Ключ каталогу (<c>sys_ecr.UiString</c>) знеособленого зауваження.</summary>
    public const string MessageKey = "err.ECR-SUB-4221.hiddenIssues";

    /// <summary>
    /// Запасний текст — той самий, що рядок <c>en</c> у <c>09-seed.sql</c>
    /// (каталог рядків наразі лише англійський).
    /// </summary>
    public const string FallbackText =
        "There are issues outside your visibility — submission is blocked. Contact the project owner.";

    /// <summary>Знеособлене зауваження: ні таблиці, ні рядка, ні колонки.</summary>
    public static ValidationMessage Placeholder { get; } = new(
        ValidationSeverity.Error,
        ErrorCodes.SubmitBlocked,
        FallbackText,
        TableDefId: 0,
        RowKey: null,
        ColumnCode: null,
        BlocksSave: false);

    /// <summary>Rule code of <see cref="HiddenWarning"/>.</summary>
    public const string HiddenWarningCode = "HIDDEN-WARNING";

    /// <summary>Catalogue key of the text of <see cref="HiddenWarning"/>.</summary>
    public const string HiddenWarningKey = "err.ECR-SUB-4221.hiddenWarnings";

    /// <summary>The same text in English, for a catalogue without the key.</summary>
    public const string HiddenWarningFallback =
        "There are also warnings in cells you cannot see. Before you confirm, ask the project owner about them.";

    /// <summary>
    /// One note for the warnings of a refused submit that the submitter may not read: they still need his confirmation. No number, place
    /// or text of them.
    /// </summary>
    /// <param name="catalog">Catalogue of the reader's language; <c>null</c> - English.</param>
    /// <remarks>Its own code: <see cref="IsPlaceholder"/> is about the note that says the submit is blocked, and this one does not.</remarks>
    public static ValidationMessage HiddenWarning(Ports.UiStringCatalog? catalog) => new(
        ValidationSeverity.Warning,
        HiddenWarningCode,
        catalog?.Strings.GetValueOrDefault(HiddenWarningKey) is { Length: > 0 } text ? text : HiddenWarningFallback,
        TableDefId: 0,
        RowKey: null,
        ColumnCode: null,
        BlocksSave: false,
        MessageKey: HiddenWarningKey);

    /// <summary>
    /// ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): ключ каталогу, яким знахідка називає свій ВИД клієнту (<c>messageKey</c> у
    /// відповіді): власний ключ повідомлення двигуна/воріт; знеособлене «приховане» (<see cref="IsPlaceholder"/>) не має
    /// власного ключа — віддається <see cref="MessageKey"/>; знахідка правила таблиці — <c>null</c>.
    /// </summary>
    /// <param name="message">Повідомлення перевірки.</param>
    public static string? PublicKeyOf(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // ⛔ T2-07: ключ двигуна перевірки (`validation.*`, правило таблиці) назовні не йде — лише текст; клієнту
        // потрібен лише ВИД воріт подання, а їхні ключі — каталогу помилок (`err.…`).
        if (message.MessageKey is { } key)
        {
            return key.StartsWith(GateKeyPrefix, StringComparison.Ordinal) ? key : null;
        }

        return IsPlaceholder(message) ? MessageKey : null;
    }

    /// <summary>Префікс ключів каталогу помилок — ключі воріт подання, які віддаються клієнту як вид знахідки.</summary>
    private const string GateKeyPrefix = "err.";

    /// <summary>
    /// ✎ validate-submit-parity: відмова подання (<c>SubmitBlockChecks</c>, <c>SourceMonthApprovalCheck.FindAsync</c>,
    /// <c>SourceCascadePendingCheck.FindAsync</c>) як знахідка «Перевірити»: код і текст відмови, <c>messageKey</c> і скалярні
    /// подробиці — параметри ключа (списки, як <c>rowIds</c>, не переносяться). Рівень — <c>Error</c>: саме ця відмова
    /// зупинила б «Подати».
    /// </summary>
    /// <param name="refusal">Відмова, яку дала б перевірка подання.</param>
    /// <param name="tableDefId">Таблиця, до якої належить знахідка; <c>0</c> — рівень документа.</param>
    public static ValidationMessage FromSubmitRefusal(Errors.BusinessRuleException refusal, int tableDefId = 0)
    {
        ArgumentNullException.ThrowIfNull(refusal);

        string? key = null;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in refusal.Details ?? new Dictionary<string, object?>())
        {
            switch (value)
            {
                case null:
                    break;
                case string text when name == "messageKey":
                    key = text;
                    break;
                case string text:
                    parameters[name] = text;
                    break;
                case DateTime moment:
                    parameters[name] = moment.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case Domain.ValueObjects.LocalizedText title:
                    Localization.MessageNames.Store(parameters, name, title);
                    break;
                case System.Collections.IEnumerable:
                    break;
                case IFormattable number:
                    parameters[name] = number.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
                    break;
            }
        }

        return new ValidationMessage(
            ValidationSeverity.Error,
            refusal.ErrorCode,
            refusal.Message,
            tableDefId,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: key,
            Params: parameters);
    }

    /// <summary>
    /// Чи це знахідка рівня документа, яку дала перевірка подання (<see cref="FromSubmitRefusal"/> з <c>tableDefId = 0</c>):
    /// не належить таблиці, тож не ховається межами читання; знеособлене зауваження (<c>hiddenIssues</c>) — окреме.
    /// </summary>
    /// <param name="message">Повідомлення.</param>
    public static bool IsDocumentGate(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return message.TableDefId == 0
               && message.RuleCode == ErrorCodes.SubmitBlocked
               && message.MessageKey is { } key
               && key != MessageKey
               && key.StartsWith(string.Concat("err.", ErrorCodes.SubmitBlocked, "."), StringComparison.Ordinal);
    }
    /// <summary>
    /// Чи бачить читач повідомлення: місце повідомлення І, для зв'язку Check, місце джерела —
    /// текст містить значення обох сторін (T1-01).
    /// </summary>
    /// <param name="scope">Межі читання в періоді.</param>
    /// <param name="message">Повідомлення.</param>
    public static bool CanSee(Security.DocumentReadScope scope, ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(message);

        // D-PS: порожнє обов'язкове поле шапки — шапка не має видимості за таблицею/колонкою, текст несе лише коди.
        if (RequiredHeaderCheck.IsHeaderMessage(message))
        {
            return true;
        }

        // ✎ validate-submit-parity: гейти подання рівня документа (джерело не затверджено, каскад іде, осиротілі рядки) не мають
        // таблиці — як шапка, вони видимі читачеві, що запустив «Перевірити».
        if (IsDocumentGate(message))
        {
            return true;
        }

        // ✎ P-1204-ISSUES-ONE-SOURCE: «перевірка застаріла» — лише моменти, нічого схованого не несе.
        if (Documents.Issues.SheetMonthState.IsOutdatedNote(message))
        {
            return true;
        }

        // "N more" counts the numbers of all tables: for a reader with a closed column the number would speak of it too.
        if (message.MessageKey == ValidationMessageTemplates.UnitMore && scope.HidesTableOrColumn())
        {
            return false;
        }

        return scope.CanReadAt(message.TableDefId, message.ColumnCode)
               && (message.SourceTableDefId is not { } source || scope.CanReadAt(source, message.SourceColumnCode));
    }

    /// <summary>
    /// ✎ integ-issues-stale-consistency AC-3: параметр знахідки рівня аркуша — усі живі таблиці аркуша через кому (першою — та,
    /// на яку знахідку «прикріплено»). Лише в збереженому підсумку: <see cref="ForViewer"/> знімає його й лишає читачеві
    /// знахідку на ПЕРШІЙ ВИДИМІЙ йому таблиці аркуша — ідентифікаторів прихованих таблиць клієнт не отримує.
    /// </summary>
    public const string SheetTablesParam = "sheetTableIds";

    /// <summary>Знахідка рівня аркуша (<see cref="FromSubmitRefusal"/> з переліком таблиць аркуша).</summary>
    /// <param name="refusal">Відмова подання.</param>
    /// <param name="sheetTableIds">Живі таблиці аркуша; перша — «основна».</param>
    public static ValidationMessage FromSheetRefusal(Errors.BusinessRuleException refusal, IReadOnlyList<int> sheetTableIds)
    {
        ArgumentNullException.ThrowIfNull(sheetTableIds);

        var message = FromSubmitRefusal(refusal, sheetTableIds[0]);
        var parameters = new Dictionary<string, string>(message.Params ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [SheetTablesParam] = string.Join(',', sheetTableIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))),
        };

        return message with { Params = parameters };
    }

    private static List<int>? SheetTables(ValidationMessage message)
    {
        if (message.Params is null || !message.Params.TryGetValue(SheetTablesParam, out var raw))
        {
            return null;
        }

        var ids = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : (int?)null)
            .OfType<int>()
            .ToList();
        return ids.Count == 0 ? null : ids;
    }

    private static Dictionary<string, string> WithoutSheetTables(ValidationMessage message)
        => message.Params!.Where(p => p.Key != SheetTablesParam).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    /// <summary>Чи це знеособлене зауваження, а не повідомлення правила.</summary>
    /// <param name="message">Повідомлення.</param>
    public static bool IsPlaceholder(ValidationMessage message)
        => ReferenceEquals(message, Placeholder)
           || (message.TableDefId == 0 && message.RuleCode == ErrorCodes.SubmitBlocked
               && !IsDocumentGate(message));

    /// <summary>
    /// Видимі читачеві повідомлення; якщо бодай одна блокувальна помилка
    /// прихована — плюс рівно одне знеособлене зауваження в кінці.
    /// </summary>
    /// <param name="messages">Усі повідомлення.</param>
    /// <param name="canSee">Чи бачить читач місце повідомлення.</param>
    public static List<ValidationMessage> ForViewer(
        IEnumerable<ValidationMessage> messages, Func<ValidationMessage, bool> canSee)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(canSee);

        var visible = new List<ValidationMessage>();
        var hiddenError = false;

        foreach (var message in messages)
        {
            // ✎ integ-issues-stale-consistency AC-3: знахідка рівня аркуша — на першу ВИДИМУ читачеві таблицю аркуша.
            if (SheetTables(message) is { } sheetTables)
            {
                var bare = message with { Params = WithoutSheetTables(message) };
                var seen = sheetTables.Select(id => bare with { TableDefId = id }).FirstOrDefault(candidate => canSee(candidate));
                if (seen is not null)
                {
                    visible.Add(seen);
                }
                else if (message.Severity == ValidationSeverity.Error)
                {
                    hiddenError = true;
                }

                continue;
            }

            if (canSee(message))
            {
                visible.Add(message);
            }
            else if (message.Severity == ValidationSeverity.Error)
            {
                hiddenError = true;
            }
        }

        if (hiddenError)
        {
            visible.Add(Placeholder);
        }

        return visible;
    }
}
