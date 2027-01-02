using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;

namespace Ecr.Application.Ports;

/// <summary>Рядок списку звітних наборів.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва мовами.</param>
/// <param name="Consumer">Споживач.</param>
/// <param name="IsActive">Чи діє.</param>
/// <param name="PublishedRevision">Номер діючої редакції.</param>
/// <param name="PublishedAt">Коли її опубліковано.</param>
/// <param name="HasDraft">Чи є чернетка.</param>
/// <param name="Templates">Коди шаблонів, які читає діюча редакція (без неї — чернетка).</param>
public sealed record ReportDatasetListItem(
    int Id,
    string Code,
    IReadOnlyDictionary<string, string> Name,
    string? Consumer,
    bool IsActive,
    int? PublishedRevision,
    DateTime? PublishedAt,
    bool HasDraft,
    IReadOnlyList<string> Templates)
{
    /// <summary>
    /// Since when (UTC) the report views of one of its templates are being built again: until this ends, new documents may be missing.
    /// <c>null</c> - they are not.
    /// </summary>
    public DateTime? ViewsRebuildingSince { get; init; }

    /// <summary>
    /// When (UTC) the last rebuild of these views ended without finishing: new documents may be missing until it is repeated. <c>null</c> - it
    /// finished, or runs now.
    /// </summary>
    public DateTime? ViewsRebuildFailedAt { get; init; }
}

/// <summary>The report views of a template are behind (<c>rpt.fn_ReportViewRebuilds</c>); a template that is not named is current.</summary>
/// <param name="TemplateCode">Template.</param>
/// <param name="RebuildingSince">Since when they are being built again (UTC); <c>null</c> - they are not.</param>
/// <param name="FailedAt">When the last rebuild ended without finishing (UTC); <c>null</c> - it runs now.</param>
public sealed record ReportViewRebuild(string TemplateCode, DateTime? RebuildingSince, DateTime? FailedAt)
{
    /// <summary>What a data set that reads these templates has to say.</summary>
    /// <param name="rebuilds">The templates that are behind.</param>
    /// <param name="templates">Codes of the templates the data set reads.</param>
    /// <returns>The earliest running rebuild; only without one - the latest that did not finish.</returns>
    public static (DateTime? Since, DateTime? FailedAt) Of(IReadOnlyList<ReportViewRebuild> rebuilds, IEnumerable<string?> templates)
    {
        ArgumentNullException.ThrowIfNull(rebuilds);
        var codes = templates.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mine = rebuilds.Where(r => codes.Contains(r.TemplateCode)).ToList();
        var since = mine.Min(r => r.RebuildingSince);
        return (since, since is null ? mine.Max(r => r.FailedAt) : null);
    }
}

/// <summary>Редакція набору разом з описом.</summary>
/// <param name="DatasetId">Набір.</param>
/// <param name="RevisionId">Редакція.</param>
/// <param name="Revision">Номер редакції.</param>
/// <param name="Status">Стан.</param>
/// <param name="Spec">Опис.</param>
/// <param name="RowVersion">Відмітка конкурентності.</param>
public sealed record ReportDatasetRevisionSpec(
    int DatasetId,
    int RevisionId,
    int Revision,
    ReportDatasetRevisionStatus Status,
    ReportDatasetSpec Spec,
    byte[] RowVersion);

/// <summary>Рядок історії редакцій.</summary>
public sealed record ReportDatasetRevisionInfo(
    int RevisionId,
    int Revision,
    ReportDatasetRevisionStatus Status,
    DateTime? PublishedAt,
    int? PublishedByUserId,
    string? PublishReason);

/// <summary>Сховище описів звітних наборів (<c>cfg.ReportDataset*</c>).</summary>
public interface IReportDatasetStore
{
    /// <summary>Templates whose report views are behind; empty - all are current. One cheap read of the queue.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ReportViewRebuild>> ViewRebuildsAsync(CancellationToken ct);

    /// <summary>Список наборів.</summary>
    /// <param name="templateCode">Лише набори, що читають цей шаблон; <c>null</c> — усі.</param>
    /// <param name="includeArchived"><c>false</c> — архівні набори (<c>IsActive = false</c>) у переліку не показувати.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ReportDatasetListItem>> ListAsync(string? templateCode, bool includeArchived, CancellationToken ct);

    /// <summary>Чи набір в архіві (виведений з ужитку); <c>null</c> — набору немає.</summary>
    public Task<bool?> IsArchivedAsync(int datasetId, CancellationToken ct);

    /// <summary>Чи публікувався набір коли-небудь (є редакція не-чернетка); <c>null</c> — набору немає.</summary>
    public Task<bool?> WasPublishedAsync(int datasetId, CancellationToken ct);

    /// <summary>
    /// Видаляє набір, який жодного разу не публікувався, разом із чернеткою: мапінг, колонки, джерела, редакцію, сам набір.
    /// Одна транзакція.
    /// </summary>
    /// <returns><c>true</c> — видалено; <c>false</c> — набір тим часом опублікували (або його немає): нічого не змінено.</returns>
    public Task<bool> DeleteNeverPublishedAsync(int datasetId, CancellationToken ct);

    /// <summary>Ідентифікатор набору за кодом; <c>null</c> — такого немає.</summary>
    public Task<int?> FindIdByCodeAsync(string code, CancellationToken ct);

    /// <summary>Чернетка набору; <c>null</c> — чернетки немає (або набору немає).</summary>
    public Task<ReportDatasetRevisionSpec?> GetDraftAsync(int datasetId, CancellationToken ct);

    /// <summary>Діюча (опублікована) редакція; <c>null</c> — ще не публікувався (або набору немає).</summary>
    public Task<ReportDatasetRevisionSpec?> GetPublishedAsync(int datasetId, CancellationToken ct);

    /// <summary>Чи існує набір.</summary>
    public Task<bool> ExistsAsync(int datasetId, CancellationToken ct);

    /// <summary>Створює набір і його першу чернетку.</summary>
    /// <returns>Ідентифікатор набору; <c>null</c> — код уже зайнятий.</returns>
    public Task<int?> CreateAsync(ReportDatasetSpec spec, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Зберігає чернетку цілком. <paramref name="rowVersion"/> = <c>null</c> — чернетки ще немає, її треба створити
    /// (наступний номер після діючої редакції).
    /// </summary>
    /// <returns>Нова відмітка; <c>null</c> — чернетку тим часом змінив або створив хтось інший.</returns>
    public Task<byte[]?> SaveDraftAsync(
        int datasetId, ReportDatasetSpec spec, byte[]? rowVersion, DateTime utcNow, CancellationToken ct);

    /// <summary>Публікує чернетку: вона стає діючою, попередня діюча — заміненою. Одна транзакція.</summary>
    /// <returns>Опублікована редакція; <c>null</c> — чернетку тим часом змінено чи опубліковано, або її потік став тінню.</returns>
    public Task<ReportDatasetRevisionInfo?> PublishDraftAsync(
        int datasetId, byte[] rowVersion, int userId, string reason, DateTime utcNow, CancellationToken ct);

    /// <summary>Історія редакцій, новіші першими.</summary>
    public Task<IReadOnlyList<ReportDatasetRevisionInfo>> ListRevisionsAsync(int datasetId, CancellationToken ct);

    /// <summary>
    /// Перейменування колонок таблиці шаблону (<c>cfg.ColumnRename</c>) у всіх її версіях: старий код → новий. Для
    /// автомапінгу нового джерела.
    /// </summary>
    /// <param name="templateCode">Код шаблону.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetColumnRename>> ColumnRenamesAsync(
        string templateCode, string sheetCode, string tableCode, CancellationToken ct);

    /// <summary>Діючі (опубліковані) редакції чинних наборів — для покриття.</summary>
    /// <param name="datasetId">Один набір; <c>null</c> — усі.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ReportDatasetRevisionSpec>> PublishedSpecsAsync(int? datasetId, CancellationToken ct);

    /// <summary>
    /// Історія таблиць шаблону за версіями (опубліковані й застарілі, від найстарішої) — структура <c>cfg.*</c>, без даних.
    /// </summary>
    /// <param name="tables">Таблиці.</param>
    /// <param name="candidateVersionId">Версія-кандидат (може бути чернеткою): стає останньою у своєму шаблоні.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<TemplateTableHistory>> TableHistoriesAsync(
        IReadOnlyList<DatasetTableKey> tables, int? candidateVersionId, CancellationToken ct);

    /// <summary>Потоки розрахунку (<c>calc.CalcSubject</c>) — для джерела «зовнішній розрахунок»; за кодом.</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetCalcSubject>> CalcSubjectsAsync(CancellationToken ct);

    /// <summary>Потоки розрахунку з колонками вʼюхи (<c>calc.CalcSubjectViewColumn</c>) за кодами; невідомих кодів немає у відповіді.</summary>
    /// <param name="codes">Коди потоків.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetCalcSubjectDetail>> CalcSubjectDetailsAsync(IReadOnlyCollection<string> codes, CancellationToken ct);

    /// <summary>F198: which of the codes are shadow streams, each with the code of the calculation it only compares; the others are not in the answer.</summary>
    /// <param name="codes">Codes of streams.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<string, string>> ShadowsAsync(IReadOnlyCollection<string> codes, CancellationToken ct);

    /// <summary>F399: the registry the headers of a permit type are kept in, by the code of the type; unknown codes are not in the answer.</summary>
    /// <param name="codes">Codes of permit types.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<string, int>> PermitTypeRegistriesAsync(IReadOnlyCollection<string> codes, CancellationToken ct);

    /// <summary>F399: the registries the tables of these permit types are kept in; unknown types are not in the answer.</summary>
    /// <param name="permitTypes">Codes of permit types.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<DatasetPermitTableRegistry>> PermitTableRegistriesAsync(IReadOnlyCollection<string> permitTypes, CancellationToken ct);

    /// <summary>F448: the registry of each level of the gas composition, by its role; a level without one is not in the answer.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<DatasetGasLevel, string>> GasLevelRegistriesAsync(CancellationToken ct);

    /// <summary>F399: ids of registries by code; unknown codes are not in the answer.</summary>
    /// <param name="codes">Codes of registries.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<string, int>> RegistryIdsAsync(IReadOnlyCollection<string> codes, CancellationToken ct);
}

/// <summary>The registry a table of a permit type is kept in.</summary>
/// <param name="PermitType">Code of the permit type.</param>
/// <param name="Table">Code of the table.</param>
/// <param name="RegistryDefId">The registry.</param>
public sealed record DatasetPermitTableRegistry(string PermitType, string Table, int RegistryDefId);

/// <summary>Наслідок генерації вʼюхи одного набору.</summary>
/// <param name="ViewName">Імʼя вʼюхи без схеми.</param>
/// <param name="Action"><c>Created</c>, <c>Altered</c>, <c>Unchanged</c>, <c>Kept</c>, <c>Blocked</c> або <c>Busy</c>.</param>
/// <param name="Warning">Причина для <c>Kept</c> / <c>Blocked</c> / <c>Busy</c>; for a view that is made - what it had to leave out.</param>
public sealed record DatasetViewResult(string ViewName, string Action, string? Warning)
{
    /// <summary>Вʼюха відповідає діючій редакції.</summary>
    public bool IsCurrent => Action is "Created" or "Altered" or "Unchanged";

    /// <summary>Варто повторити пізніше: вʼюху тримали читачі.</summary>
    public bool IsBusy => Action == "Busy";
}

/// <summary>Наслідок архівації набору.</summary>
/// <param name="Action"><c>Archived</c>, <c>Blocked</c> (вʼюху читають інші обʼєкти бази) або <c>Busy</c> (набір тримає інша сесія).</param>
/// <param name="Dependants">Обʼєкти бази, що читають вʼюху (<c>Blocked</c>); інакше порожньо.</param>
public sealed record DatasetArchiveResult(string Action, IReadOnlyList<string> Dependants);

/// <summary>Стан вʼюхи набору з опублікованою редакцією (картка <c>reportdatasets</c>).</summary>
/// <param name="ViewName">Імʼя вʼюхи без схеми.</param>
/// <param name="PublishedRevision">Номер опублікованої редакції.</param>
/// <param name="ViewRevision">Редакція, з якої збудована вʼюха; <c>null</c> — вʼюхи немає або вона чужа.</param>
/// <param name="State"><c>Current</c>, <c>Missing</c>, <c>Stale</c>, <c>Foreign</c>, <c>Rebuilding</c> or <c>RebuildFailed</c>.</param>
public sealed record DatasetViewState(string ViewName, int PublishedRevision, int? ViewRevision, string State)
{
    /// <summary>Вʼюха відповідає опублікованій редакції.</summary>
    public bool IsCurrent => State == "Current";

    /// <summary>The view is the published one, but the report views it reads are being built again.</summary>
    public bool IsRebuilding => State == "Rebuilding";

    /// <summary>The view is the published one, but the last rebuild of the report views it reads did not finish.</summary>
    public bool IsRebuildFailed => State == "RebuildFailed";
}

/// <summary>Рядки з даними поза межею джерел діючої редакції: місяць вʼюхи-джерела, якого не читає жодна гілка набору.</summary>
/// <param name="SourceOrdinal">Перша гілка над цією вʼюхою.</param>
/// <param name="ViewName">Стабільна вʼюха джерела.</param>
/// <param name="PeriodKey">Місяць <c>yyyymm</c>.</param>
/// <param name="Rows">Кількість рядків із даними.</param>
public sealed record DatasetOutOfRangeRows(int SourceOrdinal, string ViewName, int PeriodKey, long Rows)
{
    /// <summary>
    /// <c>PeriodKind</c> of the projects that have the template of the source, for the name of <see cref="PeriodKey"/>. Empty - the source is
    /// one of months (its months are columns, or it is an external calculation).
    /// </summary>
    public IReadOnlyList<string> PeriodKinds { get; init; } = [];
}

/// <summary>Підсумок останньої нічної перевірки «рядки поза межею» для одного набору.</summary>
/// <param name="CheckedAt">Коли завершилась нічна перевірка (UTC); <c>null</c> — набір ще не перевірявся.</param>
/// <param name="Rows">Знайдені рядки поза межею; порожньо — їх немає (або перевірки ще не було).</param>
/// <param name="Truncated">Список обрізано стелею журналу: рядків більше, ніж показано.</param>
public sealed record DatasetRangeCheck(DateTime? CheckedAt, IReadOnlyList<DatasetOutOfRangeRows> Rows, bool Truncated);

/// <summary>Рядки перегляду набору.</summary>
/// <param name="Columns">Імена колонок.</param>
/// <param name="Rows">Значення за порядком колонок.</param>
public sealed record DatasetPreview(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows)
{
    /// <summary>
    /// Since when (UTC) the report views the rows come from are being built again: new documents may be missing here. <c>null</c> - they are not.
    /// </summary>
    public DateTime? ViewsRebuildingSince { get; init; }

    /// <summary>When (UTC) the last rebuild of these views ended without finishing. <c>null</c> - it finished, or runs now.</summary>
    public DateTime? ViewsRebuildFailedAt { get; init; }
}

/// <summary>
/// Вʼюхи звітних наборів у базі. Реалізація лише ВИКЛИКАЄ процедури <c>rpt.usp_*Dataset*</c> (<c>EXECUTE AS OWNER</c>):
/// застосунок DDL не виконує (D-66).
/// </summary>
public interface IReportDatasetViewGenerator
{
    /// <summary>Генерує вʼюхи діючих редакцій: одного набору або всіх (<paramref name="datasetId"/> = <c>null</c>).</summary>
    public Task<IReadOnlyList<DatasetViewResult>> GenerateAsync(int? datasetId, CancellationToken ct);

    /// <summary>Колонки стабільної вʼюхи джерела.</summary>
    public Task<DatasetSourceSchema> DescribeSourceAsync(
        string templateCode, string sheetCode, string tableCode, ReportDatasetSourceShape shape, CancellationToken ct);

    /// <summary>Колонки вʼюхи потоку розрахунку <c>rpt.cs_&lt;Код&gt;</c> (джерело «зовнішній розрахунок»). Лише метадані.</summary>
    /// <param name="calcSubjectCode">Код потоку.</param>
    /// <param name="ct">Скасування.</param>
    public Task<DatasetSourceSchema> DescribeCalcSubjectAsync(string calcSubjectCode, CancellationToken ct);

    /// <summary>
    /// Колонки вʼюхи приєднання (<c>rpt.usp_DescribeDatasetJoin</c>): шапка чи таблиця дозволу, реєстр, шапка документа.
    /// A registry without a view is described as well; the view itself is created when a dataset that joins it is published.
    /// </summary>
    /// <param name="kind">Вид приєднання; <c>null</c> — шапка документа шаблону <paramref name="code"/>.</param>
    /// <param name="code">Код типу дозволу, реєстру або шаблону.</param>
    /// <param name="table">Код таблиці типу дозволу.</param>
    /// <param name="ct">Скасування.</param>
    public Task<DatasetSourceSchema> DescribeJoinAsync(ReportDatasetJoinKind? kind, string code, string? table, CancellationToken ct);

    /// <summary>
    /// Кратність приєднання одного джерела редакції (<c>rpt.usp_CheckDatasetJoin</c>). ⚠ Читає дані джерела: на вимогу.
    /// </summary>
    /// <param name="revisionId">Редакція (чернетка теж).</param>
    /// <param name="rowVersion">The version the caller has read and allowed; <c>null</c> - whatever is there.</param>
    /// <param name="sourceOrdinal">Номер джерела з 1.</param>
    /// <param name="alias">Псевдонім приєднання.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">The revision is not of that version any more.</exception>
    /// <exception cref="Errors.BusinessRuleException">Опис редакції не збирається або приєднання в ній немає.</exception>
    public Task<DatasetJoinCardinality> CheckJoinAsync(int revisionId, byte[]? rowVersion, int sourceOrdinal, string alias, CancellationToken ct);

    /// <summary>Стан вʼюх усіх діючих наборів з опублікованою редакцією.</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetViewState>> ViewStatesAsync(CancellationToken ct);

    /// <summary>
    /// Будує широкі вʼюхи реєстрів і типів дозволів (<c>rpt.pt_*</c>, <c>rpt.reg_*</c>; <c>rpt.usp_GenerateRegistryViews</c>):
    /// рядок на запис, колонка на поле. Основа приєднань у наборах.
    /// </summary>
    /// <param name="registryDefId">Один реєстр (для звичайного — створює <c>rpt.reg_&lt;Код&gt;</c>); <c>null</c> — усі типи дозволів і вже наявні.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetViewResult>> GenerateRegistryViewsAsync(int? registryDefId, CancellationToken ct);

    /// <summary>
    /// Будує вʼюхи шапки документа <c>rpt.hdr_&lt;Шаблон&gt;</c> (<c>rpt.usp_GenerateHeaderViews</c>): рядок на документ,
    /// колонка на поле шапки за кодом через усі опубліковані версії шаблону.
    /// </summary>
    /// <param name="templateId">Один шаблон; <c>null</c> — усі з опублікованою версією.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetViewResult>> GenerateHeaderViewsAsync(int? templateId, CancellationToken ct);

    /// <summary>
    /// Архівує набір (<c>rpt.usp_ArchiveDataset</c>): прибирає вʼюху й виводить набір з ужитку одним кроком. Якщо вʼюху читає
    /// інший обʼєкт бази — нічого не міняє й повертає перелік залежних.
    /// </summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="ct">Скасування.</param>
    public Task<DatasetArchiveResult> ArchiveAsync(int datasetId, CancellationToken ct);

    /// <summary>
    /// Рядки з даними поза межею джерел діючої редакції (<c>rpt.usp_DatasetOutOfRangeRows</c>). ⚠ Читає дані: на вимогу й
    /// нічною перевіркою, не в запитах сторінок.
    /// </summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<DatasetOutOfRangeRows>> OutOfRangeRowsAsync(int datasetId, CancellationToken ct);

    /// <summary>
    /// Підсумок останньої нічної перевірки «рядки поза межею» з журналу обслуговування. Даних не читає — можна
    /// показувати при відкритті сторінки набору.
    /// </summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="ct">Скасування.</param>
    public Task<DatasetRangeCheck> LastRangeCheckAsync(int datasetId, CancellationToken ct);

    /// <summary>Перші рядки редакції (чернетки теж) для одного проєкту.</summary>
    /// <exception cref="Errors.ConcurrencyConflictException">The revision is not of the version the caller has read (<c>rowVersion</c>).</exception>
    /// <exception cref="Errors.BusinessRuleException">Опис редакції не збирається у вʼюху.</exception>
    public Task<DatasetPreview> PreviewAsync(
        int revisionId, byte[]? rowVersion, int projectId, int? periodFrom, int? periodTo, int? sourceOrdinal, int top, CancellationToken ct);
}
