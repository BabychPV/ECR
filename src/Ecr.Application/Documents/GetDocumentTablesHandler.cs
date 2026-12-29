// src/Ecr.Application/Documents/GetDocumentTablesHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Екземпляри таблиць документа за період, згруповані за аркушами.
/// </summary>
/// <remarks>
/// ⛔ Ендпоінт додано після аудиту (`A7-05`). Екран документа не міг
/// працювати взагалі: <c>GET /api/v1/documents/{id}</c> віддає
/// <c>DocumentSummary</c> — бізнес-ключ, кількість аркушів і зведений стан, —
/// а grid потребує <c>TableInstanceId</c>, якого там немає. Структуру версії
/// шаблону віддає інший ендпоінт, але й у ній є лише <b>описи</b> таблиць, не
/// екземпляри.
/// <para>
/// ⚠ Екземпляр існує <b>на кожен період окремо</b> (R-A6), тому період тут —
/// не фільтр показу, а частина адреси даних: без нього питання «які таблиці в
/// документі» не має відповіді.
/// </para>
/// </remarks>
public sealed class GetDocumentTablesHandler(
    IRowStore rowStore,
    IPermitBindingStore permitBindings,
    IMetadataCache metadata,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    // RS: назви груп і копії аркушів; необов'язковий лише заради тестів, що конструюють обробник вручну (без нього копій
    // у відповіді немає — лише оригінали).
    IDocumentSheetCopyStore? sheetCopies = null,
    // SHEETNAME(): перше відкриття (нові екземпляри, зокрема нової копії) ставить перерахунок аркушів, формули яких
    // згадують SHEETNAME, — інакше формула без входів чекала б ручного «Перерахувати». Необов'язковий заради тестів.
    IBackgroundJobScheduler? jobs = null,
    // ⛔ CNT-4: період має бути в календарі проєкту ДО створення екземплярів (`DocumentPeriodGuard`). Необов'язковий лише
    // заради тестів, що конструюють обробник вручну; у контейнері розв'язується завжди.
    IPeriodStore? periods = null,
    // F337: tables of source events that hold other rows in every month. Optional for tests that build the handler by hand.
    IMonthlyEventTables? eventTables = null)
{
    /// <summary>Право на перегляд документа (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.View";

    /// <summary>Віддає таблиці документа за період.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; екземпляри існують окремо на кожен.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="known">
    /// C06: the profile of a reader for whom the caller has already checked in this request that he sees the document; <c>null</c> - both are
    /// done here.
    /// </param>
    public async Task<IReadOnlyList<DocumentTableDto>> HandleAsync(
        long documentId, int periodKey, CancellationToken ct, AccessProfile? known = null)
    {
        var profile = known ?? await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ І ГРАНТ на проєкт (Q-172, аудит фази 2). Право саме по собі каже
        // «цей користувач узагалі працює з документами», а не «з ЦИМ».
        // Метод іще й МАТЕРІАЛІЗУЄ екземпляри таблиць нижче — без цієї
        // перевірки будь-хто із загальним `Document.View` міг перелічити
        // `tableInstanceId` чужого документа (і зробити це для документа, що
        // ще не відкривали, — власним записом).
        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        if (known is null)
        {
            await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);
        }

        var key = PeriodKey.Parse(periodKey);

        // ⛔ CNT-4 (аудит 2026-12): ключ періоду — з запиту, а створення екземплярів нижче період не перевіряє
        // (`doc.fn_VersionOf` дає версію для будь-якого ключа). Періоду немає в проєкті документа — порожній перелік, як
        // і для періоду без таблиць, і ЖОДНОГО запису (екземплярів, перерахунку).
        if (!await DocumentPeriodGuard.ExistsAsync(periods, documentId, periodKey, ct).ConfigureAwait(false))
        {
            return [];
        }

        // ⛔ Екземпляри створюються ПЕРЕД читанням, при першому відкритті
        // документа за цей період (`A7-30`). Доти їх не створював ніхто: у
        // всій системі `doc.TableInstance` лише читався, і документ, створений
        // через API, лишався без жодної таблиці назавжди.
        //
        // ⚠ Це запис на шляху читання — свідомо, за тією самою схемою, що й
        // побудова календаря періодів: виклик ідемпотентний, а альтернатива
        // (заводити тисячу рядків наперед на кожен документ) коштує більше й
        // здебільшого дарма.
        var created = await rowStore.EnsureTableInstancesAsync(documentId, key, ct).ConfigureAwait(false);

        var instances = await rowStore
            .GetTableInstancesAsync(documentId, key, ct)
            .ConfigureAwait(false);

        if (instances.Count == 0)
        {
            // ⚠ Порожній перелік, а не 404: документ існує, просто за цей
            // період його ще не відкривали. Помилка тут виглядала б як
            // «документа немає», і користувач шукав би його в іншому місці.
            return [];
        }

        var snapshot = await metadata
            .GetAsync(instances[0].TemplateVersionId, ct)
            .ConfigureAwait(false);

        // SHEETNAME(): щойно створені екземпляри (перше відкриття періоду чи нової копії) — перерахунок аркушів із
        // SHEETNAME за цей період. Після коміту створення (EnsureTableInstancesAsync комітить сам), тож задача бачить
        // нові екземпляри; задача сама перевіряє, чи в період можна писати.
        if (created > 0 && jobs is not null)
        {
            await SheetNameRecalculation
                .EnqueueForOpenedAsync(jobs, snapshot, instances, documentId, key, currentUser.UserId, ct).ConfigureAwait(false);
        }

        // ⛔ S6 (ФВ-6.6): таблиця під забороною (своєю чи аркуша) не з'являється
        // в переліку — ні назвою, ні кодом, ні `tableInstanceId`. Зріз на неї
        // однаково дав би 404, а назва в навігації сама розповідала б про неї.
        var limits = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = limits.InPeriod(key);

        // PM-11b: ознака «таблиця з дозволу» - ОДИН запит на всю відповідь, за власною версією документа (не проєкту).
        // Лише код/режим/тип: дані дозволу (номери, ліміти, рядки) лишаються за Registry.View. Права окремо не питаємо -
        // це та сама структура версії, що й назви таблиць вище, а читання вже вимагало Document.View.
        //
        // PM-11c: у версії без чинних прив'язок (Land та решта) запиту немає взагалі - прапор бере знімок метаданих, який
        // уже прочитано вище. Прив'язки міняються лише в чернетці з скиданням знімка (див. HasActivePermitBindings).
        var bindings = snapshot.HasActivePermitBindings
            ? (await permitBindings
                .ListActiveSummariesAsync(instances[0].TemplateVersionId, ct)
                .ConfigureAwait(false))
                .ToDictionary(b => b.SheetTableDefId)
            : new Dictionary<int, PermitBindingSummary>();

        // ⛔ RS: екземпляр — за (таблиця, копія); `0` — оригінал. Копії стоять ПІСЛЯ оригінала свого аркуша за номером
        // (`sheetOrdinal`, потім `copyOrdinal`) і ділять з ним `sheetCode`/`sheetOrdinal`.
        var byTableCopy = instances.ToDictionary(i => (i.TableDefId, CopyKey: i.SheetCopyId ?? 0));
        IReadOnlyList<SheetCopyGroupInfo> groups = sheetCopies is null
            ? []
            : await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false);
        var groupOf = groups.ToDictionary(g => g.SheetDefId);

        // ✎ B2 L4 (знахідка 8): склад документа вказує на аркуші ЧИННОЇ версії, а період до X перенесення «з місяця» показує
        // аркуші СТАРОЇ — Id різні, код той самий. Група (назва, копії) знаходиться за Id, а за його відсутності — за кодом.
        var groupByCode = new Dictionary<string, SheetCopyGroupInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups.Where(g => g.SheetCode is not null))
        {
            groupByCode.TryAdd(g.SheetCode!, g);
        }

        // TC02: скільки живих повідомлень чату в кожній копії — для підтвердження видалення (ОДИН запит до зведень чату,
        // лише коли в документі є копії).
        var chatCounts = sheetCopies is not null && groups.Any(g => g.Copies.Count > 0)
            ? await sheetCopies.ChatMessageCountsAsync(documentId, ct).ConfigureAwait(false)
            : new Dictionary<long, int>();
        var result = new List<DocumentTableDto>(instances.Count);

        // F337: a table of source events has other rows in every month of the year; the page is told which months, each only when its reader
        // may see the table in it: the table on the page and, after a move to another version, the one that month stands on.
        var events = eventTables is null
            ? MonthlyEventTables.None
            : await eventTables.ReadAsync(documentId, snapshot, key.Year, ct).ConfigureAwait(false);
        var eventMonths = events.Months
            .Where(m => limits.InPeriod(new PeriodKey(m.PeriodKey)) is var month
                        && month.CanReadTable(m.TableDefId) && month.CanReadTable(m.InstanceTableDefId))
            .ToLookup(m => m.TableDefId, m => new TableMonthInstanceDto(m.PeriodKey, m.TableInstanceId));

        foreach (var sheet in snapshot.Sheets.Where(s => !s.IsDeleted).OrderBy(s => s.Ordinal))
        {
            if (!groupOf.TryGetValue(sheet.Id, out var group))
            {
                groupByCode.TryGetValue(sheet.Code, out group);
            }

            var groupName = SheetCopyNaming.Effective(sheet.NameL10n, group?.NameOverride);
            var hasCopies = group is { Copies.Count: > 0 };

            var copyKeys = Enumerable.Repeat(0L, 1)
                .Concat(sheet.Tables
                    .Where(t => !t.IsDeleted)
                    .SelectMany(t => instances.Where(i => i.TableDefId == t.Id && i.SheetCopyId is not null))
                    .Select(i => i.SheetCopyId!.Value)
                    .Distinct()
                    .OrderBy(id => group?.Copies.FirstOrDefault(c => c.SheetCopyId == id)?.Ordinal ?? short.MaxValue)
                    .ThenBy(id => id));

            foreach (var copyKey in copyKeys)
            {
                var ordinal = copyKey == 0
                    ? DocumentSheet.OriginalOrdinal
                    : group?.Copies.FirstOrDefault(c => c.SheetCopyId == copyKey)?.Ordinal
                      ?? (short)(DocumentSheet.OriginalOrdinal + 1);
                var display = SheetCopyNaming.Display(groupName, ordinal, hasCopies);

                foreach (var table in sheet.Tables.Where(t => !t.IsDeleted && readable.CanReadTable(t.Id)).OrderBy(t => t.Ordinal))
                {
                    if (!byTableCopy.TryGetValue((table.Id, copyKey), out var instance))
                    {
                        // Таблиця описана в шаблоні, але екземпляра за цей період
                        // немає: аркуш до документа не входить (ФВ-3.2).
                        continue;
                    }

                    result.Add(new DocumentTableDto(
                        sheet.Id,
                        sheet.Code,
                        sheet.NameL10n,
                        sheet.Ordinal,
                        instance.TableInstanceId,
                        table.Id,
                        table.Code,
                        table.NameL10n,
                        table.Ordinal,

                    // ⛔ Віддається ВІДПОВІДЬ домену, а не режим таблиці.
                    // Клієнту потрібна кнопка «додати рядок», і питання, на
                    // яке він відповідає, — «чи можна тут додавати». Віддати
                    // `RowMode` означало б попросити клієнта скласти
                    // `Dynamic || Mixed` самому, тобто завести ДРУГЕ
                    // визначення того самого правила. Перше вже розійшлося
                    // саме з собою всередині сервера, і коштувало це режиму
                    // `Mixed` цілком.
                    table.AllowsDynamicRows,
                    table.MaxDynamicRows,

                    // Q5: рядки з дозволу — лише оригінал; копія — порожня форма без прив'язки.
                    copyKey == 0 && bindings.TryGetValue(table.Id, out var binding)
                        ? new DocumentTablePermitBindingDto(binding.Code, binding.Mode, binding.PermitTypeCode)
                        : null,
                    instance.SheetCopyId,
                    ordinal,
                    display,
                    sheet.IsCopyable,
                    copyKey == 0 ? null : chatCounts.GetValueOrDefault(copyKey))
                    {
                        RowExclusion = Templates.Dto.TableRowExclusionDto.Of(table),
                        MonthInstances = copyKey == 0 && events.TableDefIds.Contains(table.Id) ? [.. eventMonths[table.Id]] : null,
                    });
                }
            }
        }

        return result;
    }
}

/// <summary>Екземпляр таблиці разом з аркушем, якому він належить.</summary>
/// <param name="SheetDefId">Аркуш; ним подають і затверджують.</param>
/// <param name="SheetCode">Код аркуша; він же ключ у <c>DocumentSummary.SheetStates</c>.</param>
/// <param name="SheetNameL10n">Назва аркуша мовами каталогу.</param>
/// <param name="SheetOrdinal">Порядок аркуша.</param>
/// <param name="TableInstanceId">Екземпляр таблиці — саме його читає й пише grid.</param>
/// <param name="TableDefId">Опис таблиці.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу.</param>
/// <param name="TableOrdinal">Порядок таблиці в аркуші.</param>
/// <param name="AllowsDynamicRows">Чи додає рядки користувач (<c>ФВ-3.2</c>).</param>
/// <param name="MaxDynamicRows">Стеля кількості рядків; <c>null</c> — без стелі.</param>
/// <param name="PermitBinding">
/// PM-11b: таблиця прив'язана до дозволу у версії шаблону ДОКУМЕНТА; <c>null</c> - ні. Лише ознака (код, режим, тип) -
/// даних дозволу тут немає й бути не може (вони за <c>Registry.View</c>).
/// </param>
/// <param name="SheetCopyId">
/// RS: копія аркуша (<c>doc.DocumentSheet.Id</c>), якій належить екземпляр; <c>null</c> — оригінал. Саме нею подають,
/// затверджують і повертають копію (<c>sheetCopyId</c> у запитах), а в <c>SheetStates</c> вона має ключ <c>КОД#sheetCopyId</c>.
/// </param>
/// <param name="CopyOrdinal">RS: номер у групі — 1 оригінал, 2… копії; копії діляться <c>sheetCode</c>/<c>sheetOrdinal</c> з оригіналом.</param>
/// <param name="DisplayNameL10n">
/// RS: назва аркуша для показу — «&lt;Назва&gt; N» (оригінал «&lt;Назва&gt; 1», коли копії є; без копій — назва як є).
/// <paramref name="SheetNameL10n"/> лишається назвою з шаблону.
/// </param>
/// <param name="IsCopyable">RS: шаблон дозволяє копіювати аркуш («Додати копію»).</param>
/// <param name="ChatMessageCount">
/// TC02: живих повідомлень чату цієї копії в усіх її таблицях (видалення копії забирає їх разом з даними); <c>null</c> — оригінал,
/// 0 — чат копії порожній. Клієнт показує число ДО підтвердження видалення.
/// </param>
public sealed record DocumentTableDto(
    int SheetDefId,
    string SheetCode,
    Domain.ValueObjects.LocalizedText SheetNameL10n,
    int SheetOrdinal,
    long TableInstanceId,
    int TableDefId,
    string TableCode,
    Domain.ValueObjects.LocalizedText TableNameL10n,
    int TableOrdinal,
    bool AllowsDynamicRows,
    int? MaxDynamicRows,
    DocumentTablePermitBindingDto? PermitBinding = null,
    long? SheetCopyId = null,
    int CopyOrdinal = 1,
    Domain.ValueObjects.LocalizedText? DisplayNameL10n = null,
    bool IsCopyable = false,
    int? ChatMessageCount = null)
{
    /// <summary>
    /// ✎ R3 row-active-condition F2 (DESIGN §4): правило таблиці «Rows excluded when» версії документа — клієнт миттєво
    /// прибирає/повертає «Required» і показує причину; <c>null</c> — правила немає.
    /// </summary>
    public Templates.Dto.TableRowExclusionDto? RowExclusion { get; init; }

    /// <summary>
    /// Source events are written into this table of a year document, each into the month it happened in, so every month has its own rows: the
    /// months that already have an instance and that the reader may see. <c>null</c> - an ordinary table, the same for the whole year.
    /// </summary>
    public IReadOnlyList<TableMonthInstanceDto>? MonthInstances { get; init; }
}

/// <summary>A month of a table that has its own rows in every month.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="TableInstanceId">The table in that month.</param>
public sealed record TableMonthInstanceDto(int PeriodKey, long TableInstanceId);

/// <summary>Ознака прив'язки таблиці документа до дозволу (PM-11b): без даних дозволу.</summary>
/// <param name="Code">Код прив'язки.</param>
/// <param name="Mode"><c>Rows</c> або <c>Formulas</c>.</param>
/// <param name="PermitTypeCode">Код типу дозволу.</param>
public sealed record DocumentTablePermitBindingDto(string Code, string Mode, string PermitTypeCode);
