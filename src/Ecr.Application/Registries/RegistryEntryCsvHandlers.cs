// src/Ecr.Application/Registries/RegistryEntryCsvHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Keys;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>Помилка одного рядка імпорту записів довідника.</summary>
/// <param name="Row">Номер рядка у файлі; заголовок — 1.</param>
/// <param name="Key">Код запису, як його записано у файлі.</param>
/// <param name="Field">
/// Поле, якого стосується помилка; <c>null</c> — помилка самого рядка (код,
/// дублікат), а не конкретного поля.
/// </param>
/// <param name="MessageKey">Ключ тексту відмови в каталозі.</param>
/// <param name="Params">
/// Значення для плейсхолдерів <c>{…}</c> тексту каталогу (D1): без них клієнт показує сирий шаблон.
/// <c>null</c> — текст ключа плейсхолдерів не має.
/// </param>
/// <remarks>
/// Рівність — за <c>Row/Key/Field/MessageKey</c>: <c>Params</c> лише підставляє значення в текст і
/// ідентичності помилки не змінює (словник не має значеннєвої рівності).
/// </remarks>
public sealed record RegistryEntryImportError(
    int Row, string Key, string? Field, string MessageKey, IReadOnlyDictionary<string, string>? Params = null)
{
    /// <inheritdoc />
    public bool Equals(RegistryEntryImportError? other)
        => other is not null && Row == other.Row && Key == other.Key && Field == other.Field
           && MessageKey == other.MessageKey;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Row, Key, Field, MessageKey);
}

/// <summary>Звіт імпорту записів довідника (`BE-24`, крок 3).</summary>
/// <param name="Added">Нових записів.</param>
/// <param name="Updated">Записів, у яких змінилося хоча б одне поле.</param>
/// <param name="Unchanged">Наявних записів, для яких файл не передав жодного значення поля.</param>
/// <param name="Errors">Відхилені рядки; є хоч один — не застосовано нічого.</param>
/// <param name="Applied">Чи записано зміни.</param>
public sealed record RegistryEntryImportReport(
    int Added, int Updated, int Unchanged, IReadOnlyList<RegistryEntryImportError> Errors, bool Applied)
{
    /// <summary>
    /// Порушення правил довідника рівнів <c>Info</c>/<c>Warning</c> після застосування файлу (RT-17a):
    /// записи збережено. <c>Error</c> — відмова всього файлу <c>422 ECR-REG-4221</c>. Прев'ю
    /// (<c>dryRun</c>) правил не виконує: воно нічого не записує.
    /// </summary>
    public IReadOnlyList<Rules.RegistryRuleViolationDto> Warnings { get; init; } = [];

    /// <summary>
    /// Зміни значень полів НАЯВНИХ записів, які файл приносить (у перевірці <c>dryRun</c>) або приніс:
    /// старе й нове значення текстом; не більше за 1000 (Y5-07).
    /// </summary>
    /// <remarks>
    /// ⛔ Excel при збереженні CSV змінює значення без жодної правки людини (провідні нулі
    /// «0012» → «12», 16+ цифр → «1.23457E+15», дати регіональним форматом). Звіт із самих
    /// лічильників («оновлено: 37») не давав людині побачити, ЩО саме зміниться.
    /// </remarks>
    public IReadOnlyList<RegistryEntryImportChange> Changes { get; init; } = [];

    /// <summary>Змін більше, ніж показано в <c>Changes</c> (Y5-07).</summary>
    public bool ChangesTruncated { get; init; }

    /// <summary>Codes of every field the file changes in existing records, also of the changes not shown in <c>Changes</c>.</summary>
    public IReadOnlyList<string> ChangedFields { get; init; } = [];

    /// <summary>
    /// Rows that were left out because somebody else changed, created or deleted their record after the check of the file (F404). They do not stop the other
    /// rows, unlike <c>Errors</c>.
    /// </summary>
    public IReadOnlyList<RegistryEntryImportError> Conflicts { get; init; } = [];

    /// <summary>
    /// Only from the check (<c>dryRun</c>): the versions of the records the file leads to. Applying the file sends it back as <c>baseVersions</c>.
    /// </summary>
    public string? BaseVersions { get; init; }
}

/// <summary>Зміна значення поля наявного запису довідника, яку приносить файл (Y5-07).</summary>
/// <param name="Row">Номер рядка у файлі; заголовок — 1.</param>
/// <param name="Key">Код запису, як його записано у файлі.</param>
/// <param name="Field">Код поля.</param>
/// <param name="OldValue">Значення до імпорту текстом (числа й дати — інваріантно); <c>null</c> — порожнє.</param>
/// <param name="NewValue">Значення після імпорту текстом; <c>null</c> — порожнє.</param>
public sealed record RegistryEntryImportChange(int Row, string Key, string Field, string? OldValue, string? NewValue);

/// <summary>
/// Імпорт записів довідника з CSV (`BE-24`, крок 3); право <c>Registry.EditData</c>
/// — те саме, що на ручне створення й редагування запису
/// (<see cref="UpsertRegistryEntryHandler"/>), бо імпорт — це той самий запис
/// даних, лише пакетом.
/// </summary>
/// <remarks>
/// ⚠ Все або нічого: помилка хоча б одного рядка — не застосовано жодного
/// (той самий патерн, що <see cref="Localization.UiStringImportHandler"/> для
/// перекладів, BE-13 ч.2). Колонки — коди полів ОПУБЛІКОВАНОГО опису
/// (<see cref="RegistryDef.Fields"/>, не чернетки) плюс <c>code</c> — бізнес-ключ
/// запису.
/// <para>
/// Перевірка типу й обов'язковості полів — ТОЙ САМИЙ код, що й ручний upsert:
/// <see cref="RegistryEntryWriter.ApplyValuesAsync"/> викликається тут
/// напряму, а не копіюється. Посилання <c>Lookup</c>-поля на запис ІНШОГО
/// довідника резолвиться за бізнес-кодом ТИМ САМИМ методом сховища
/// (<see cref="IRegistryStore.FindEntryByCodeAsync"/>), яким
/// <see cref="UpsertRegistryEntryHandler"/> перевіряє зайнятість коду.
/// </para>
/// </remarks>
public sealed class ImportRegistryEntriesHandler(
    IRegistryStore registries,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    RegistryEntryWriter writer,
    IUnitOfWork? uow = null,
    Rules.IRegistryRuleEngine? rules = null,
    IUnitStore? units = null,
    IRegistryKeyStore? keyStore = null,
    FlaringRegistryLock? flaring = null,
    IRegistryRowsQuery? rows = null)
{
    // ⚠ `units` (RT-16) — код одиниці в полі типу Unit: так його пише експорт. Без порту (тести, що
    // будують обробник руками) поле приймає лише Id, як і досі.

    /// <summary>Ключ помилки рядка: одиниці з таким кодом немає.</summary>
    public const string UnitCodeUnknownKey = "err.ECR-REG-0422.unitCodeUnknown";

    /// <summary>Код одиниці → Id у межах одного файлу: кожен код читається один раз (B-10).</summary>
    /// <remarks>By the text as written: <c>Mg</c> and <c>mg</c> are two units.</remarks>
    private readonly Dictionary<string, int?> _unitIds = new(StringComparer.Ordinal);

    /// <summary>Key of a row whose record is not the one the check of the file has seen (F404).</summary>
    public const string RowChangedKey = "err.ECR-REG-4093.importRowChanged";

    /// <summary>Versions of the records of the file, read before their values (F404).</summary>
    private readonly Dictionary<long, RegistryRowStamp> _versions = [];

    // ⚠ `uow` і `rules` (RT-17a) необов'язкові лише для тестів, що будують обробник руками: контейнер
    // підставляє обидва, і файл проходить ті самі правила, що й ручний upsert і пакет.

    // ⚠ Значення, ключі, ревізія й аудит значень — через `RegistryEntryWriter` (S6), той самий,
    // що в ручного upsert; служба ключів — його (`writer.Keys`): `null` лише в тестах, що
    // будують writer руками (храповик запитів B-10 так і міряє довідник без ключів). Справжній
    // шлях тримає `RegistryKeyLifecycleHttpTests`.

    /// <summary>Ключ помилки рядка: той самий ключ має інший рядок файлу (§4.6).</summary>
    public const string KeyDuplicateInFileKey = "err.ECR-REG-4092.keyDuplicateInFile";

    /// <summary>Ключ помилки рядка: первинний ключ рядка і його код указують на різні записи.</summary>
    public const string KeyCodeMismatchKey = "err.ECR-REG-4092.keyCodeMismatch";

    /// <summary>Файл закінчується всередині лапок (L5-11).</summary>
    public const string UnterminatedQuoteKey = "err.ECR-REG-0422.entriesCsvUnterminatedQuote";

    /// <summary>Файл не в UTF-8 (L5-11).</summary>
    public const string NotUtf8Key = "err.ECR-REG-0422.entriesCsvNotUtf8";

    /// <summary>Стеля розміру файлу, коли конфіг не задає іншої.</summary>
    public const int DefaultMaxBytes = 1024 * 1024;

    /// <summary>Тип події журналу структурних змін.</summary>
    public const string ImportedOperation = "Import";

    /// <summary>Скільки змін полів показує звіт імпорту (Y5-07); решта — <c>ChangesTruncated</c>.</summary>
    public const int MaxReportedChanges = 1000;

    /// <summary>Перевіряє файл і, якщо не <paramref name="dryRun"/> і помилок немає, застосовує.</summary>
    /// <param name="registryCode">Код довідника.</param>
    /// <param name="content">Вміст CSV.</param>
    /// <param name="sizeBytes">Розмір файлу.</param>
    /// <param name="maxBytes">Стеля розміру.</param>
    /// <param name="dryRun">Лише звіт, без запису.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="contentNotUtf8">Файл не декодується як UTF-8 (контролер) — відмова 422 після перевірки права.</param>
    /// <param name="baseVersions">
    /// <c>BaseVersions</c> of the check of this file: a record changed since is left out and named (F404). <c>null</c> - applied without a check.
    /// </param>
    public async Task<RegistryEntryImportReport> HandleAsync(
        string registryCode, string content, long sizeBytes, int maxBytes, bool dryRun, CancellationToken ct, bool contentNotUtf8 = false,
        string? baseVersions = null)
    {
        ArgumentNullException.ThrowIfNull(content);

        // ⚠ Глобальне право АБО ресурсний грант рівня Write на ЦЕЙ довідник
        // (A7-58) — той самий "OR", що UpsertRegistryEntryHandler: імпорт це
        // той самий запис даних, лише пакетом. Резолвер викликається лише
        // тоді, коли глобального Registry.EditData нема; для нього самого
        // definition нижче все одно читається ще раз — другий запит платить
        // лише користувач без глобального права.
        await RegistryAccess
            .RequireAsync(
                access, currentUser, UpsertRegistryEntryHandler.Permission, GrantLevel.Write,
                new RegistryLookup(registries, registryCode), ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "An anonymous request does not change registries.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        RequireSize(sizeBytes, maxBytes);

        var definition = await registries.FindDefinitionAsync(registryCode, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-REG-0404",
                $"Registry '{registryCode}' does not exist.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0404.registry", ["registryCode"] = registryCode });

        // ⛔ D-211: і прев'ю (dryRun), і застосування — прев'ю, яке «проходить», обіцяло б запис,
        // якого не буде.
        ExternalRegistryGuard.EnsureManualEditAllowed(definition);

        // PRMG: імпорт не йде через RegistryEntryWriter.WriteAsync, тож guard прихованого реєстру групи типів дозволів тут
        // окремо - і для прев'ю, і для застосування (запис у PRMG_ збігся б за RegistryDefId із ціллю колонки).
        Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(definition.Code);

        // ⛔ L5-11: файл не в UTF-8 (cp1251 із Excel) контролер раніше декодував із підстановкою «�» і
        // тихо псував кирилицю; тепер він лише позначає це, а відмову (після перевірки права) дає тут.
        if (contentNotUtf8)
        {
            throw Invalid(NotUtf8Key, "The file is not UTF-8 encoded.", registryCode);
        }

        IReadOnlyList<IReadOnlyList<string>> records;
        try
        {
            records = CsvReader.Parse(content);
        }
        catch (FormatException)
        {
            throw Invalid(UnterminatedQuoteKey, "The CSV file has an unclosed quote.", registryCode);
        }

        var header = records.Count > 0 ? records[0] : [];
        var codeColumn = IndexOf(header, "code");

        // ⚠ RT-12 (D-157, §4.8): у довіднику з `CodeMode = Auto` стовпець `code` необов'язковий —
        // наявний запис знаходить первинний ключ, новий отримує код послідовності.
        var autoCode = definition.CodeMode == RegistryCodeMode.Auto;

        if (codeColumn < 0 && !autoCode)
        {
            throw Invalid(
                "err.ECR-REG-0422.entriesCsvHeaderCode",
                $"The CSV header has no code column (registry '{registryCode}').",
                registryCode);
        }

        // Колонки — лише поля ОПУБЛІКОВАНОГО опису: definition.Fields читає
        // саме його, чернетка (RegistryDefinitionDraft) — окрема сутність.
        var fieldsByCode = definition.Fields.ToDictionary(f => f.Code, StringComparer.OrdinalIgnoreCase);
        var columns = new List<(int Index, RegistryFieldDef Field)>();

        for (var i = 0; i < header.Count; i++)
        {
            if (i == codeColumn)
            {
                continue;
            }

            var name = header[i].Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (!fieldsByCode.TryGetValue(name, out var field))
            {
                // Невідома колонка валить УВЕСЬ файл одразу — не рядок: клієнт
                // або переплутав довідник, або читає застарілий опис.
                //
                // ⛔ FP-6 (прохід «від першого обличчя» 2026-10-11, P2): новий довідник без полів не
                // завантажити файлом `code,name` — відмова «немає поля name» не каже, що полів немає
                // ВЗАГАЛІ і що колонки файла — це коди полів. Окремий ключ для цього випадку.
                throw new BusinessRuleException(
                    "ECR-REG-0422",
                    fieldsByCode.Count == 0
                        ? $"Registry '{registryCode}' has no fields yet: column '{name}' has nowhere to import."
                        : $"Registry '{registryCode}' has no field '{name}': unknown column.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = fieldsByCode.Count == 0
                            ? "err.ECR-REG-0422.entriesCsvNoFields"
                            : "err.ECR-REG-0422.entriesCsvUnknownColumn",
                        ["registryCode"] = registryCode,
                        ["column"] = name,
                    });
            }

            columns.Add((i, field));
        }

        // ⛔ Наявний запис розв'язується через FindEntriesByCodesAsync — З
        // відстеженням, як FindEntryByCodeAsync (яким UpsertRegistryEntryHandler.
        // CreateAsync перевіряє зайнятість коду), — НЕ через ListEntriesAsync.
        // Той читає AsNoTracking (правильно для списків), і об'єкт без
        // відстеження, до якого потім прив'язали б нове значення поля через
        // навігацію RegistryValue.Entry, EF вважає щойно доданим — і на
        // SaveChanges намагається вставити його ЗНОВУ з чужим Id
        // (IDENTITY_INSERT). Тут запис лишається «Unchanged», а не «Added».
        //
        // ⛔ B-10: усе, що рядок читав із бази поштучно, читається ПАКЕТОМ до
        // циклу — наявні записи за кодами, їхні значення, записи-цілі Lookup.
        // Доти 80 рядків із двома Lookup-полями давали 245 SELECT TOP(1) з
        // dic.RegistryEntry і 80 ListValues; тепер набір запитів сталий.
        var prefetched = await PrefetchAsync(definition.Id, records, codeColumn, columns, ct).ConfigureAwait(false);
        var lookupCache = prefetched.LookupCache;

        // ✎ DESIGN-sg-flaring §5.7 (C4): довідник факелів — і прев'ю, і застосування. Рядок із кодом наявного запису —
        // зміна на його вікні; з новим кодом — вставка (CSV вікна не задає); без коду (авто-код, запис шукає первинний
        // ключ) — обережно як зміна без меж.
        await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                definition,
                () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>(
                    [.. records.Skip(1).Select(record =>
                    {
                        var rowCode = codeColumn >= 0 && codeColumn < record.Count ? record[codeColumn].Trim() : string.Empty;
                        return rowCode.Length == 0
                            ? FlaringRegistryEdit.Change(new ValidityWindow(null, null))
                            : prefetched.EntriesByCode.TryGetValue(rowCode, out var existing)
                                ? FlaringRegistryEdit.Change(existing.Window)
                                : FlaringRegistryEdit.Insert(null);
                    })]),
                flaring,
                ct,
                willWrite: !dryRun)
            .ConfigureAwait(false);

        // ⛔ RT-10b (§4.6): складений ключ довідника. Первинний ключ знаходить наявний запис
        // рядка раніше за код; дубль ключа у файлі — помилка обох рядків; вільність ключа
        // проти бази — у транзакції запису, тим самим сервісом, що й ручний upsert.
        IReadOnlyList<RegistryKeyDef> keyDefs = writer.Keys is not { } keys
            ? []
            : await keys.ListActiveKeysAsync(definition.Id, ct).ConfigureAwait(false);
        var keyMatch = await MatchPrimaryKeyAsync(definition, keyDefs, records, codeColumn, columns, prefetched, ct)
            .ConfigureAwait(false);
        var keyed = new List<KeyedRow>();
        var seenEntries = new Dictionary<RegistryEntry, (int Row, string Code, bool ByKey, RowOutcome Outcome)>(
            ReferenceEqualityComparer.Instance);
        var flaggedRows = new HashSet<int>();

        var errors = new List<RegistryEntryImportError>();
        // ⚠ L5-07: регістронезалежно, як колація бази й `EntriesByCode`: інакше «a1» і «A1» у файлі проходили
        // як різні, а записи в базі для них — один.
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (added, updated, unchanged) = (0, 0, 0);

        // F404: what the check of the file has seen, and the rows that lead to something else now.
        var seen = dryRun ? null : RegistryImportBase.Decode(baseVersions);
        var toSee = new RegistryImportBase();
        var conflicts = new List<RegistryEntryImportError>();

        // RT-12 (D-157): коди нових рядків без коду — одним зверненням на файл, через writer (та
        // сама точка, що в ручного upsert і пакета). Рядок без коду й без збігу за ключем — новий.
        // ⚠ Прев'ю (dryRun) послідовність не витрачає: запис не зберігається, і код-заглушка
        // нікуди не потрапляє.
        var autoCodes = await writer.ReserveAutoCodesAsync(
                definition,
                dryRun ? 0 : Enumerable.Range(1, Math.Max(0, records.Count - 1))
                    .Count(i => !records[i].All(string.IsNullOrWhiteSpace)
                                && Cell(records[i], codeColumn).Trim().Length == 0
                                && !keyMatch.EntriesByRow.ContainsKey(i)),
                ct)
            .ConfigureAwait(false);

        // ⛔ Прогалина, яку закриває ця правка: на відміну від ручного
        // редагування (UpsertRegistryEntryHandler.HandleAsync), імпорт CSV
        // досі не писав жодного детального сліду зміни поля — лише сумарну
        // aud.StructureChange на весь файл. Тут накопичуємо ЗАПИС (посилання,
        // не Id — Id нового запису відомий лише після SaveChangesAsync, той
        // самий порядок, що в ручному шляху) разом зі списком фактичних змін
        // його полів; порожні (changes.Count == 0) — код без значень або
        // повторний імпорт тим самим значенням — до акумулятора не йдуть.
        var valueChanges = new List<(RegistryEntry Entry, IReadOnlyList<RegistryValueFieldChange> Changes)>();

        // ⛔ Y5-07: ті самі зміни — у звіт людині (і в перевірці dryRun), а не лише в аудит.
        var reported = new List<RegistryEntryImportChange>();
        var reportedTotal = 0;
        var changedFields = new HashSet<string>(StringComparer.Ordinal);

        // RT-17a: записи, які файл створив чи змінив, — на них (і на їхніх батьках композиції)
        // після збереження виконуються правила довідника.
        var touched = new List<RegistryEntry>();

        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            if (record.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var rowNumber = i + 1;
            var code = Cell(record, codeColumn).Trim();

            if (code.Length == 0 && !autoCode)
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, null, "err.ECR-REG-0422.entryCodeRequired"));
                continue;
            }

            if (code.Length > 0 && !seenCodes.Add(code))
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, null, "err.ECR-REG-0422.entryCodeDuplicateInFile"));
                continue;
            }

            var ecrCode = default(EcrCode);
            if (code.Length > 0 && !EcrCode.TryCreate(code, out ecrCode))
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, null, "err.ECR-CFG-0422.invalidCode", RegistryEntryWriter.Param("code", code)));
                continue;
            }

            var byCode = code.Length == 0 ? null : prefetched.EntriesByCode.GetValueOrDefault(code);
            var byKey = keyMatch.EntriesByRow.GetValueOrDefault(i);

            // ⛔ F404: the file was checked against other records than there are now. A row that leads to one record still may go on: it is left out below,
            // and only if it would write something. The checks between here and there would refuse the whole file for what somebody else has done.
            var matched = byKey ?? byCode;

            // A deleted record is never the one of the check, also when it was deleted after its version was read.
            var number = matched is null or { IsDeleted: true } ? 0 : _versions.GetValueOrDefault(matched.Id).Number;
            var isOther = seen?.IsOther(rowNumber, matched?.Id, number) ?? false;
            // A record that was deleted before the check is not changed since: the file is refused for it below, as the check has said.
            if (isOther && !(matched is { IsDeleted: true } && !seen!.Knows(rowNumber)) && (matched is null or { IsDeleted: true } || (byKey is not null && !ReferenceEquals(byKey, byCode) && code.Length > 0)))
            {
                conflicts.Add(new RegistryEntryImportError(rowNumber, code, null, RowChangedKey));
                continue;
            }

            // ⛔ Аудит 2026-10-03 (L5-01): код логічно видаленого запису зайнятий назавжди
            // (UQ_RegistryEntry), а пакет «за кодами» його повертає. Без цієї перевірки рядок мовчки
            // писав значення у видалений запис — звіт «оновлено», а в довіднику нічого.
            if (byCode is { IsDeleted: true } gone)
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, null, RegistryEntryWriter.EntryCodeTakenKey,
                    new Dictionary<string, string>
                    {
                        ["code"] = code,
                        ["id"] = gone.Id.ToString(CultureInfo.InvariantCulture),
                    }));
                continue;
            }

            // RT-12 (D-157): новий запис автоматичного довідника отримує код послідовності; код із
            // файлу, якого в довіднику немає, — чужа шкала, і мовчки його не беремо й не підміняємо.
            if (autoCode && byKey is null && byCode is null)
            {
                if (code.Length > 0)
                {
                    errors.Add(new RegistryEntryImportError(rowNumber, code, null, RegistryEntryWriter.EntryCodeAutomaticKey));
                    continue;
                }

                ecrCode = autoCodes.Count > 0 ? autoCodes.Dequeue() : EcrCode.Create(RegistryEntryWriter.AutoCode(0));
            }

            // ⚠ Код називає один наявний запис, первинний ключ — інший: «оновити за ключем» тихо
            // змінило б не той запис, про який думала людина, а «за кодом» — дало б йому ключ,
            // який уже тримає сусід. Обидва гірші за помилку рядка.
            if (byKey is not null && byCode is not null && !ReferenceEquals(byKey, byCode))
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, keyMatch.PrimaryFields, KeyCodeMismatchKey));
                continue;
            }

            // ⛔ Аудит 2026-10-03 (L5-06): код у файлі НОВИЙ, а первинний ключ тримає наявний запис —
            // раніше рядок мовчки оновлював той запис (код у файлі губився), хоча пакет сітки віддає
            // `keyTaken`. Людина, яка написала новий код, хотіла створити запис, а не змінити сусіда.
            if (byKey is not null && byCode is null && code.Length > 0)
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, keyMatch.PrimaryFields, KeyCodeMismatchKey));
                continue;
            }

            var entry = byKey ?? byCode;
            var isNew = entry is null;

            // Два рядки файлу дійшли до одного запису (один за ключем, інший за кодом): застосувати
            // обидва — означало б мовчки лишити переможцем останній.
            if (entry is not null && seenEntries.TryGetValue(entry, out var first) && (first.ByKey || byKey is not null))
            {
                if (flaggedRows.Add(first.Row))
                {
                    errors.Add(new RegistryEntryImportError(first.Row, first.Code, keyMatch.PrimaryFields, KeyDuplicateInFileKey));
                    (updated, unchanged) = first.Outcome == RowOutcome.Unchanged
                        ? (updated, unchanged - 1)
                        : (updated - 1, unchanged);
                }

                flaggedRows.Add(rowNumber);
                errors.Add(new RegistryEntryImportError(rowNumber, code, keyMatch.PrimaryFields, KeyDuplicateInFileKey));
                continue;
            }

            var (values, refField, refErrorKey, refParams) = await ResolveRowAsync(record, columns, lookupCache, ct)
                .ConfigureAwait(false);

            if (refErrorKey is not null)
            {
                errors.Add(new RegistryEntryImportError(rowNumber, code, refField, refErrorKey, refParams));
                continue;
            }

            // ⚠ Запис, знайдений за ключем, міг не потрапити в пакет «за кодами» — його значення
            // прочитав пошук за ключем. Порожній список тут означав би «полів немає», і кожне
            // значення вставилося б удруге.
            var existingValues = entry is null
                ? null
                : prefetched.ValuesByEntry.GetValueOrDefault(entry.Id)
                  ?? keyMatch.ValuesByEntry.GetValueOrDefault(entry.Id)
                  ?? [];

            if (isOther && Writes(fieldsByCode, values, existingValues ?? []))
            {
                conflicts.Add(new RegistryEntryImportError(rowNumber, code, null, RowChangedKey));
                continue;
            }

            if (entry is not null)
            {
                toSee.Add(rowNumber, entry.Id, _versions.GetValueOrDefault(entry.Id).Number);
            }

            // ⚠ Спершу Add (writer.AddEntry), лише потім ApplyValuesAsync. Навпаки — EF довантажує
            // запис у чергу вставки каскадом через навігацію RegistryValue.Entry, і подвійне
            // додавання дало `IDENTITY_INSERT`.
            entry ??= writer.AddEntry(
                definition.Id,
                ecrCode,
                new LocalizedText(new Dictionary<string, string>
                {
                    [UiStringResolver.DefaultLanguage] = code.Length == 0 ? ecrCode.Value : code,
                }),
                userId);

            IReadOnlyList<RegistryValueFieldChange> changes;
            try
            {
                // Реюз: та сама перевірка типу, обов'язковості й складу полів,
                // що при ручному редагуванні запису — жодного дубля правила.
                var prefetch = new RegistryValuesPrefetch(existingValues, prefetched.LookupTargets);

                changes = await writer
                    .ApplyValuesAsync(definition, entry, values, prefetch, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DomainException or BusinessRuleException)
            {
                errors.Add(new RegistryEntryImportError(
                    rowNumber, code, RegistryEntryWriter.FieldOf(ex), RegistryEntryWriter.MessageKeyOf(ex),
                    RegistryEntryWriter.ParamsOf(ex)));
                continue;
            }

            if (changes.Count > 0)
            {
                valueChanges.Add((entry, changes));
            }

            // ⛔ Y5-07: лише наявні записи — новий запис і так видно лічильником «додано», а
            // його поля набрала людина. Зміни наявного — те, що Excel міг внести без неї.
            if (!isNew)
            {
                foreach (var change in changes)
                {
                    reportedTotal++;
                    changedFields.Add(change.FieldCode);
                    if (reported.Count < MaxReportedChanges)
                    {
                        reported.Add(new RegistryEntryImportChange(
                            rowNumber, code, change.FieldCode, ChangeText(change.OldValue), ChangeText(change.NewValue)));
                    }
                }
            }

            // ⛔ Аудит 2026-10-03 (L5-04): «оновлено» — лише якщо writer справді щось змінив. Рахувати за
            // `values.Count` означало, що повторний імпорт власного експорту давав updated=N,
            // піднімав ревізію даних і мітку зміни та робив застарілими прогони розрахунків.
            var outcome = isNew ? RowOutcome.Added : changes.Count == 0 ? RowOutcome.Unchanged : RowOutcome.Updated;
            if (outcome != RowOutcome.Unchanged)
            {
                touched.Add(entry);
            }

            switch (outcome)
            {
                case RowOutcome.Added:
                    added++;
                    break;

                // Рядок назвав лише код — жодного поля не передано: наявний
                // запис ніхто не торкнувся.
                case RowOutcome.Unchanged:
                    unchanged++;
                    break;

                default:
                    updated++;
                    break;
            }

            // Лише рядок, що пройшов: відхилений рядок запису не торкнувся і сусіда не блокує.
            if (!isNew)
            {
                seenEntries.TryAdd(entry, (rowNumber, code, byKey is not null, outcome));
            }

            if (keyDefs.Count > 0)
            {
                keyed.Add(new KeyedRow(
                    rowNumber, code, entry, RegistryBatchKeys.EffectiveValues(definition, existingValues ?? [], values), outcome));
            }
        }

        // ⛔ RT-10b (§4.6): дубль ключа у файлі — помилка ОБОХ рядків, щоб звіт показав і той,
        // що «переміг би» за порядком. Порівнюються значення ПІСЛЯ застосування рядка, тож
        // рядок, що змінює ключ наявного запису, звіряється з новим ключем, а не зі старим.
        // Та сама звірка, що в RegistryEntryWriter (RegistryBatchKeys) — друга копія розійшлася б.
        var keyedByNumber = keyed.ToDictionary(r => r.Number);
        foreach (var (duplicate, fields) in RegistryBatchKeys.DuplicateKeyRows(
                     definition, keyDefs, [.. keyed.Select(r => new RegistryBatchKeyRow(r.Number, r.Entry, r.Values))]))
        {
            var row = keyedByNumber[duplicate.Number];
            if (!flaggedRows.Add(row.Number))
            {
                continue;
            }

            errors.Add(new RegistryEntryImportError(row.Number, row.Code, fields, KeyDuplicateInFileKey));
            switch (row.Outcome)
            {
                case RowOutcome.Added:
                    added--;
                    break;
                case RowOutcome.Unchanged:
                    unchanged--;
                    break;
                default:
                    updated--;
                    break;
            }
        }

        // Помилки ключа додано після циклу — звіт лишається впорядкованим за рядками (OrderBy
        // стабільний: помилки одного рядка зберігають порядок).
        var ordered = errors.OrderBy(e => e.Row).ToList();
        errors.Clear();
        errors.AddRange(ordered);

        // ⚠ Рядок, відхилений після циклу (дубль ключа), запису не змінить — його змін у звіті немає.
        var reportedChanges = reported.Where(c => !flaggedRows.Contains(c.Row)).ToList();

        // ⛔ Z3-03 (Y5-07): Lookup і Unit у переліку змін - КОДАМИ, а не сирими Id. CSV несе посилання кодом запису й
        // кодом одиниці (експорт: «посилання - кодами»), а `RegistryEntryChange` бере значення з `RawValue`, тобто
        // Id: людина бачила «Поточне 57 -> З файлу 63» і не могла звірити це з файлом, де стоїть `SITE-A`.
        reportedChanges = await WithReferenceCodesAsync(definition, reportedChanges, ct).ConfigureAwait(false);
        var truncated = reportedTotal > reported.Count;
        IReadOnlyList<string> changedCodes = [.. changedFields.Order(StringComparer.Ordinal)];

        if (dryRun || errors.Count > 0 || added + updated == 0)
        {
            return new RegistryEntryImportReport(added, updated, unchanged, errors, Applied: false)
            {
                Changes = reportedChanges,
                ChangesTruncated = truncated,
                ChangedFields = changedCodes,
                Conflicts = conflicts,
                BaseVersions = dryRun ? toSee.Encode() : null,
            };
        }

        // ⛔ Одна транзакція writer'а (`Q-244`): ревізія, ключі RT-10b (ключ, який тримає запис
        // поза файлом, — 409 на весь файл, не помилка рядка: це перевірка під блокуванням, і в
        // dryRun її немає), сумарний журнал імпорту нижче, збереження, per-row події
        // `RegistryValueChanged` одним пакетним викликом — формат DetailsJson той самий, що в
        // ручного upsert.
        Task SaveAsync(CancellationToken token) => writer.SaveBatchAsync(
            definition,
            keyDefs,
            [.. keyed.Select(r => r.Entry)],
            valueChanges,
            userId,
            innerCt => audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "dic.RegistryEntry",

                    // Імпорт — операція над НАБОРОМ рядків, а не над одним
                    // записом; єдиного ідентифікатора немає (той самий вибір,
                    // що в SwitchRegistrySourceHandler).
                    EntityId: 0,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: ImportedOperation,
                    OldJson: null,
                    NewJson: JsonSerializer.Serialize(new { registryCode, added, updated }),
                    ChangeReason: StoredMessage.Encode("audit.reason.registryCsvImported", ("registry", registryCode), ("added", added), ("updated", updated)),
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt),
            token);

        if (rules is null || uow is null)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            return new RegistryEntryImportReport(added, updated, unchanged, errors, Applied: true)
            {
                Changes = reportedChanges,
                ChangesTruncated = truncated,
                ChangedFields = changedCodes,
                Conflicts = conflicts,
            };
        }

        // F404: what is written is what was read, or the file is looked through once more (RegistryWriteRetry). A record that came after the versions
        // were read has none, and is looked at again too.
        var read = touched.Where(e => e.IsPersisted).DistinctBy(e => e.Id).ToDictionary(e => e.Id, e => _versions.GetValueOrDefault(e.Id));

        // ⛔ RT-17a (§6): правила — після збереження, у тій самій транзакції; Error відкочує файл
        // цілком (усе або нічого, як і помилка рядка), Warning — у звіт.
        var check = Rules.RegistryRuleCheck.None;
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                if (rows is not null && read.Count > 0)
                {
                    await RegistryEntryVersionCheck.EnsureStillAsync(rows, registries, definition, read, token).ConfigureAwait(false);
                }

                await SaveAsync(token).ConfigureAwait(false);
                check = await rules.EvaluateAsync(definition, [.. touched.Select(e => e.Id)], [], businessDate: null, token).ConfigureAwait(false);
                check.ThrowIfErrors();
            },
            ct).ConfigureAwait(false);

        return new RegistryEntryImportReport(added, updated, unchanged, errors, Applied: true)
        {
            Warnings = check.Warnings,
            Changes = reportedChanges,
            ChangesTruncated = truncated,
            ChangedFields = changedCodes,
            Conflicts = conflicts,
        };
    }

    /// <summary>Whether the row brings a value that is not stored already.</summary>
    private static bool Writes(
        Dictionary<string, RegistryFieldDef> fields, Dictionary<string, object?> values, IReadOnlyList<RegistryValue> existing)
    {
        var stored = existing.ToDictionary(v => v.RegistryFieldDefId);
        return values.Any(v =>
        {
            var field = fields[v.Key];
            var value = stored.TryGetValue(field.Id, out var held) ? RegistryEntryWriter.RawValue(held, field.DataType) : null;
            return !UpsertRegistryEntryHandler.IsTyped(field, v.Value, value);
        });
    }

    /// <summary>Reads the versions of the records before the records and their values (F403, F404): a deletion in between is a change too.</summary>
    private async Task ReadVersionsAsync(int registryDefId, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        if (rows is null)
        {
            return;
        }

        foreach (var (id, version) in await rows.ReadVersionsByCodesAsync(registryDefId, codes, ct).ConfigureAwait(false))
        {
            _versions[id] = version;
        }
    }

    /// <summary>
    /// Замінює Id запису довідника й одиниці в переліку змін їхніми кодами (Z3-03); те, чого немає в сховищі (або
    /// не число), лишається як було. Без порту кодів (<see cref="IRegistryKeyStore"/>) - перелік без змін.
    /// </summary>
    private async Task<List<RegistryEntryImportChange>> WithReferenceCodesAsync(
        RegistryDef definition, List<RegistryEntryImportChange> changes, CancellationToken ct)
    {
        if (keyStore is null || changes.Count == 0)
        {
            return changes;
        }

        var entryFields = definition.Fields
            .Where(f => f.DataType == CellDataType.Lookup).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        var unitFields = definition.Fields
            .Where(f => f.DataType == CellDataType.Unit).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        if (entryFields.Count == 0 && unitFields.Count == 0)
        {
            return changes;
        }

        static IEnumerable<long> Ids(IEnumerable<RegistryEntryImportChange> source, HashSet<string> fields)
            => source
                .Where(c => fields.Contains(c.Field))
                .SelectMany(c => new[] { c.OldValue, c.NewValue })
                .Select(v => long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (long?)null)
                .OfType<long>();

        var entryIds = Ids(changes, entryFields).Distinct().ToList();
        var unitIds = Ids(changes, unitFields).Where(id => id <= int.MaxValue).Select(id => (int)id).Distinct().ToList();

        var entryCodes = entryIds.Count == 0
            ? new Dictionary<long, string>()
            : await keyStore.FindEntryCodesAsync(entryIds, ct).ConfigureAwait(false);
        var unitCodes = unitIds.Count == 0
            ? new Dictionary<int, string>()
            : await keyStore.FindUnitCodesAsync(unitIds, ct).ConfigureAwait(false);

        string? Translate(string? value, bool unit)
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                return value;
            }

            if (unit)
            {
                return id <= int.MaxValue && unitCodes.TryGetValue((int)id, out var unitCode) ? unitCode : value;
            }

            return entryCodes.TryGetValue(id, out var entryCode) ? entryCode : value;
        }

        return
        [
            .. changes.Select(c => entryFields.Contains(c.Field)
                ? c with { OldValue = Translate(c.OldValue, unit: false), NewValue = Translate(c.NewValue, unit: false) }
                : unitFields.Contains(c.Field)
                    ? c with { OldValue = Translate(c.OldValue, unit: true), NewValue = Translate(c.NewValue, unit: true) }
                    : c),
        ];
    }

    /// <summary>Значення поля текстом для звіту (Y5-07): числа й дати — інваріантно, без культури сервера.</summary>
    private static string? ChangeText(object? value) => value switch
    {
        null => null,
        string text => text,
        DateTime date => date.TimeOfDay == TimeSpan.Zero
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),

        // ⚠ Сховище тримає decimal(34,16): «12.5000000000000000» людині не потрібне.
        decimal number => (number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    /// <summary>
    /// Читає пакетом усе, що цикл рядків інакше читав би поштучно (<c>B-10</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Коди збираються за ТИМИ САМИМИ правилами, що в циклі (обрізка,
    /// <see cref="CsvReader.UnescapeFormula"/>, порожнє пропускається), —
    /// але без відсіву помилкових рядків: зайвий код у запиті нічого не
    /// ламає, а пропущений означав би «запису немає». Порівняння кодів —
    /// регістронезалежне, як колація бази, якою відповідав
    /// <see cref="IRegistryStore.FindEntryByCodeAsync"/>.
    /// </remarks>
    private async Task<ImportPrefetch> PrefetchAsync(
        int registryDefId,
        IReadOnlyList<IReadOnlyList<string>> records,
        int codeColumn,
        List<(int Index, RegistryFieldDef Field)> columns,
        CancellationToken ct)
    {
        var ownCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refCodes = new Dictionary<int, HashSet<string>>();

        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            var code = Cell(record, codeColumn).Trim();
            if (code.Length > 0)
            {
                ownCodes.Add(code);
            }

            foreach (var (idx, field) in columns)
            {
                if (field.DataType != CellDataType.Lookup || field.RefRegistryDefId is not { } refDefId)
                {
                    continue;
                }

                var raw = CsvReader.UnescapeFormula(Cell(record, idx)).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                if (!refCodes.TryGetValue(refDefId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    refCodes[refDefId] = set;
                }

                set.Add(raw);
            }
        }

        await ReadVersionsAsync(registryDefId, ownCodes, ct).ConfigureAwait(false);
        var entriesByCode = (await registries.FindEntriesByCodesAsync(registryDefId, ownCodes, ct).ConfigureAwait(false))
            .ToDictionary(e => e.Code, StringComparer.OrdinalIgnoreCase);

        var lookupCache = new Dictionary<(int RefRegistryDefId, string Code), long?>();
        var lookupTargets = new Dictionary<long, RegistryEntry>();

        foreach (var (refDefId, codes) in refCodes)
        {
            var found = (await registries.FindEntriesByCodesAsync(refDefId, codes, ct).ConfigureAwait(false))
                .ToDictionary(e => e.Code, StringComparer.OrdinalIgnoreCase);

            foreach (var code in codes)
            {
                var target = found.GetValueOrDefault(code);
                lookupCache[(refDefId, code)] = target?.Id;
                if (target is not null)
                {
                    lookupTargets[target.Id] = target;
                }
            }
        }

        var valuesByEntry = entriesByCode.Count == 0
            ? new Dictionary<long, IReadOnlyList<RegistryValue>>()
            : (await registries
                    .ListValuesForEntriesAsync([.. entriesByCode.Values.Select(e => e.Id)], ct)
                    .ConfigureAwait(false))
                .GroupBy(v => v.RegistryEntryId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<RegistryValue>)[.. g]);

        return new ImportPrefetch(entriesByCode, valuesByEntry, lookupCache, lookupTargets);
    }

    /// <summary>
    /// Значення полів рядка: <c>Lookup</c> резолвиться в Id запису-джерела за
    /// бізнес-кодом, решта перевіряється ПРОБНИМ викликом
    /// <see cref="RegistryValue.Set"/> — тим самим методом, який реально
    /// застосує значення далі, у <see cref="RegistryEntryWriter.ApplyValuesAsync"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Проба потрібна САМЕ заради номера поля в звіті. Спільний метод
    /// upsert перевіряє ВСІ поля разом і кидає ОДИН виняток на перше, що не
    /// підійшло, без імені поля в подробиці (<c>RegistryValue.Set</c> знає
    /// лише тип, не код поля) — рядковий звіт CSV без <c>field</c> був би
    /// значно біднішим. Проба працює на одноразовому об'єкті, який ніколи не
    /// додається в контекст (<see cref="RegistryValue(long, int)"/> із
    /// <c>registryEntryId = 0</c>), тож жодного побічного ефекту не лишає;
    /// значення, що пройшло пробу, детерміновано пройде й реальний виклик.
    /// </remarks>
    private async Task<(
        Dictionary<string, object?> Values, string? Field, string? ErrorKey, IReadOnlyDictionary<string, string>? Params)>
        ResolveRowAsync(
        IReadOnlyList<string> record,
        List<(int Index, RegistryFieldDef Field)> columns,
        Dictionary<(int RefRegistryDefId, string Code), long?> lookupCache,
        CancellationToken ct)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var numberCulture = NumberCulture.ForLanguage(currentUser.Language);

        foreach (var (idx, field) in columns)
        {
            var raw = CsvReader.UnescapeFormula(Cell(record, idx));
            if (field.DataType != CellDataType.Lookup)
            {
                if (raw.Length == 0)
                {
                    continue;
                }

                // ✎ 2026-09-29 (рішення людини): число в CSV — текст ЛЮДИНИ, і
                // читається за культурою її мови, а не `Convert.ToDecimal(…,
                // Invariant)` у `RegistryValue.Set`: той бере `NumberStyles.Number`,
                // і «12,5» мовчки ставало 125 (клас `C1`). Далі їде вже `decimal`
                // — проба, ключі й запис бачать те саме число.
                object parsed = raw;

                // RT-16: експорт пише поле Unit КОДОМ одиниці; Id (число) приймається, як і раніше.
                if (field.DataType == CellDataType.Unit && units is not null
                    && !long.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    var unitCode = raw.Trim();
                    if (!_unitIds.TryGetValue(unitCode, out var unitId))
                    {
                        // The database finds `mg` for `Mg`: another unit is the same as none, as in a paste.
                        var unit = await units.FindUnitByCodeAsync(unitCode, ct).ConfigureAwait(false);
                        unitId = unit is null || UnitCodeCase.DiffersInPrefix(unitCode, unit.Code) ? null : unit.Id;
                        _unitIds[unitCode] = unitId;
                    }

                    if (unitId is null)
                    {
                        return (values, field.Code, UnitCodeUnknownKey, null);
                    }

                    parsed = unitId.Value;
                }

                if (field.DataType is CellDataType.Int or CellDataType.Decimal)
                {
                    var reading = CultureNumberReader.Read(raw, numberCulture);
                    if (reading.Kind != NumberTextKind.Number)
                    {
                        return (values, field.Code, "err.ECR-REG-0422.valueNotNumber", new Dictionary<string, string>
                        {
                            ["value"] = raw,
                            ["dataType"] = field.DataType.ToString(),
                        });
                    }

                    if (!RegistryValue.Fits(reading.Value, raw))
                    {
                        return (values, field.Code, RegistryValue.NumberTooLongKey,
                            RegistryValue.NumberTooLongDetails(raw).Where(d => d.Key != "messageKey").ToDictionary(d => d.Key, d => (string)d.Value!));
                    }

                    parsed = reading.Value;
                }

                try
                {
                    new RegistryValue(0L, field.Id).Set(field.DataType, parsed, field.UnitId);
                }
                catch (DomainException ex)
                {
                    return (values, field.Code, RegistryEntryWriter.MessageKeyOf(ex), RegistryEntryWriter.ParamsOf(ex));
                }

                values[field.Code] = parsed;
                continue;
            }

            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (field.RefRegistryDefId is not { } refDefId)
            {
                return (values, field.Code, "err.ECR-REG-0422.fieldTypeNotAllowed", RegistryEntryWriter.Param("dataType", field.DataType.ToString()));
            }

            var cacheKey = (refDefId, trimmed);
            if (!lookupCache.TryGetValue(cacheKey, out var resolvedId))
            {
                var refEntry = await registries.FindEntryByCodeAsync(refDefId, trimmed, ct).ConfigureAwait(false);
                resolvedId = refEntry?.Id;
                lookupCache[cacheKey] = resolvedId;
            }

            if (resolvedId is null)
            {
                return (values, field.Code, "err.ECR-REG-0422.entryRefNotFound", null);
            }

            values[field.Code] = resolvedId.Value;
        }

        return (values, null, null, null);
    }

    /// <summary>
    /// Наявний запис рядка за ПЕРВИННИМ ключем (§4.6): хеш значень полів ключа з рядка → живий
    /// тримач цього хешу. Пакетом — один запит на тримачів і, для тих, кого не прочитав пакет
    /// «за кодами», ще один на записи й один на їхні значення.
    /// </summary>
    /// <remarks>
    /// ⚠ Ключ не шукається, якщо у файлі немає стовпця хоч одного поля первинного ключа: такий
    /// рядок не змінює ключа, і наявний запис знаходить код, як досі.
    ///
    /// ⚠ Темпоральний довідник може мати кілька живих тримачів того самого ключа (вікна не
    /// перетинаються). Тоді береться той, чий код збігається з кодом рядка; немає такого і
    /// тримачів більше одного — рядок лишається пошуку за кодом: вгадувати вікно нема з чого.
    /// </remarks>
    private async Task<KeyMatch> MatchPrimaryKeyAsync(
        RegistryDef definition,
        IReadOnlyList<RegistryKeyDef> keyDefs,
        IReadOnlyList<IReadOnlyList<string>> records,
        int codeColumn,
        List<(int Index, RegistryFieldDef Field)> columns,
        ImportPrefetch prefetched,
        CancellationToken ct)
    {
        var keys = writer.Keys;
        var primary = keyDefs.FirstOrDefault(k => k.IsPrimary);
        var present = columns.Select(c => c.Field.Id).ToHashSet();
        if (keys is null || primary is null || !primary.Fields.All(f => present.Contains(f.RegistryFieldDefId)))
        {
            return KeyMatch.None;
        }

        var fieldCodes = definition.Fields.ToDictionary(f => f.Id, f => f.Code);
        var primaryFields = string.Join(
            ", ", primary.Fields.OrderBy(f => f.Ordinal).Select(f => fieldCodes[f.RegistryFieldDefId]));

        var rowHashes = new Dictionary<int, byte[]>();
        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            if (record.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            // Рядок із помилкою значення тут пропускається: основний цикл і так його відхилить.
            var (values, _, errorKey, _) = await ResolveRowAsync(record, columns, prefetched.LookupCache, ct)
                .ConfigureAwait(false);
            if (errorKey is not null)
            {
                continue;
            }

            if (RegistryKeyService.HashOf(definition, primary, RegistryBatchKeys.EffectiveValues(definition, [], values)) is { } hash)
            {
                rowHashes[i] = hash;
            }
        }

        var holders = (await keys
                .FindHoldersAsync(primary.Id, [.. rowHashes.Values.DistinctBy(Convert.ToHexString)], ct)
                .ConfigureAwait(false))
            .GroupBy(h => Convert.ToHexString(h.KeyHash!), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var codeByRow = new Dictionary<int, string>();
        foreach (var (row, hash) in rowHashes)
        {
            if (!holders.TryGetValue(Convert.ToHexString(hash), out var candidates))
            {
                continue;
            }

            var code = Cell(records[row], codeColumn).Trim();
            var holder = candidates.FirstOrDefault(h => string.Equals(h.EntryCode, code, StringComparison.OrdinalIgnoreCase))
                ?? (candidates.Count == 1 ? candidates[0] : null);
            if (holder is not null)
            {
                codeByRow[row] = holder.EntryCode;
            }
        }

        var missing = codeByRow.Values
            .Where(c => !prefetched.EntriesByCode.ContainsKey(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        await ReadVersionsAsync(definition.Id, missing, ct).ConfigureAwait(false);
        IReadOnlyList<RegistryEntry> extra = missing.Count == 0
            ? []
            : [
                .. (await registries.FindEntriesByCodesAsync(definition.Id, missing, ct).ConfigureAwait(false))

                    // Deleted after the holder of the key was read: its key is free again, so the row leads to no record.
                    .Where(e => !e.IsDeleted),
            ];
        IReadOnlyList<RegistryValue> extraValues = extra.Count == 0
            ? []
            : await registries.ListValuesForEntriesAsync([.. extra.Select(e => e.Id)], ct).ConfigureAwait(false);

        var entriesByCode = new Dictionary<string, RegistryEntry>(prefetched.EntriesByCode, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in extra)
        {
            entriesByCode[entry.Code] = entry;
        }

        return new KeyMatch(
            codeByRow
                .Where(c => entriesByCode.ContainsKey(c.Value))
                .ToDictionary(c => c.Key, c => entriesByCode[c.Value]),
            extraValues
                .GroupBy(v => v.RegistryEntryId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<RegistryValue>)[.. g]),
            primaryFields);
    }

    private static void RequireSize(long length, int maxBytes)
    {
        if (length > maxBytes)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"File is {length} bytes, the limit is {maxBytes}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.registryEntriesCsvTooLarge",
                    ["size"] = length,
                    ["max"] = maxBytes,
                });
        }
    }

    private static BusinessRuleException Invalid(string messageKey, string message, string registryCode)
        => new(
            "ECR-REG-0422",
            message,
            new Dictionary<string, object?> { ["messageKey"] = messageKey, ["registryCode"] = registryCode });

    private static int IndexOf(IReadOnlyList<string> header, string name)
    {
        for (var i = 0; i < header.Count; i++)
        {
            if (string.Equals(header[i].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Cell(IReadOnlyList<string> record, int index)
        => index >= 0 && index < record.Count ? record[index] : string.Empty;

    /// <summary>Прочитане пакетом до циклу рядків.</summary>
    /// <param name="EntriesByCode">Наявні записи довідника за кодом.</param>
    /// <param name="ValuesByEntry">Значення полів наявних записів.</param>
    /// <param name="LookupCache">Код посилання → Id запису-цілі (<c>null</c> — немає).</param>
    /// <param name="LookupTargets">Записи-цілі посилань за Id.</param>
    private sealed record ImportPrefetch(
        IReadOnlyDictionary<string, RegistryEntry> EntriesByCode,
        IReadOnlyDictionary<long, IReadOnlyList<RegistryValue>> ValuesByEntry,
        Dictionary<(int RefRegistryDefId, string Code), long?> LookupCache,
        IReadOnlyDictionary<long, RegistryEntry> LookupTargets);

    /// <summary>Наявні записи, знайдені за первинним ключем (RT-10b).</summary>
    /// <param name="EntriesByRow">Індекс рядка у файлі → запис.</param>
    /// <param name="ValuesByEntry">Значення тих із них, кого не прочитав пакет «за кодами».</param>
    /// <param name="PrimaryFields">Поля первинного ключа — для поля <c>field</c> помилки рядка.</param>
    private sealed record KeyMatch(
        IReadOnlyDictionary<int, RegistryEntry> EntriesByRow,
        IReadOnlyDictionary<long, IReadOnlyList<RegistryValue>> ValuesByEntry,
        string? PrimaryFields)
    {
        public static KeyMatch None { get; } = new(
            new Dictionary<int, RegistryEntry>(), new Dictionary<long, IReadOnlyList<RegistryValue>>(), null);
    }

    /// <summary>Рядок, що пройшов, — для звірки ключів у межах файлу.</summary>
    /// <param name="Number">Номер рядка у файлі.</param>
    /// <param name="Code">Код, як його записано у файлі.</param>
    /// <param name="Entry">Запис рядка.</param>
    /// <param name="Values">Значення полів після застосування рядка.</param>
    /// <param name="Outcome">Як рядок пораховано у звіті.</param>
    private sealed record KeyedRow(
        int Number, string Code, RegistryEntry Entry, IReadOnlyDictionary<int, RegistryValue> Values, RowOutcome Outcome);

    private enum RowOutcome
    {
        Added,
        Updated,
        Unchanged,
    }
}
