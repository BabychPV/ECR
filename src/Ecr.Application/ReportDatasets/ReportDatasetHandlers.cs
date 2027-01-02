using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.ReportDatasets;

/// <summary>Права на звітні набори.</summary>
public static class ReportDatasetPermissions
{
    /// <summary>Бачити набори, їхній опис і стан вʼюх.</summary>
    public const string View = "ReportDataset.View";

    /// <summary>Створювати набори й редагувати чернетки.</summary>
    public const string Edit = "ReportDataset.Edit";

    /// <summary>Публікувати редакцію — міняти вʼюху, яку читає звіт.</summary>
    public const string Publish = "ReportDataset.Publish";

    /// <summary>
    /// Бачити РЯДКИ ДАНИХ у перегляді набору (рішення людини 03.12). Перегляд читає вʼюхи повз права на окремі документи,
    /// тому право окреме, не входить у <see cref="Edit"/> і <see cref="Publish"/> і жодній ролі сідом не видається.
    /// </summary>
    public const string PreviewData = "ReportDataset.PreviewData";
}

/// <summary>Опис набору для редактора: чернетка, а якщо її немає — діюча редакція як основа нової чернетки.</summary>
/// <param name="DatasetId">Набір.</param>
/// <param name="IsDraft"><c>true</c> — це збережена чернетка; <c>false</c> — діюча редакція (чернетки немає).</param>
/// <param name="Revision">Номер показаної редакції.</param>
/// <param name="PublishedRevision">Номер діючої редакції.</param>
/// <param name="ViewName">Імʼя вʼюхи набору.</param>
/// <param name="Spec">Опис.</param>
/// <param name="RowVersion">Відмітка чернетки (Base64) для збереження й публікації; <c>null</c> без чернетки.</param>
/// <param name="PublishedSpec">
/// Опис діючої редакції — з ним редактор порівнює чернетку перед публікацією (що зміниться для автора звіту);
/// <c>null</c>, поки набір не публікували.
/// </param>
public sealed record ReportDatasetEditorDto(
    int DatasetId,
    bool IsDraft,
    int Revision,
    int? PublishedRevision,
    string ViewName,
    ReportDatasetSpec Spec,
    string? RowVersion,
    ReportDatasetSpec? PublishedSpec);

/// <summary>Запит збереження чернетки.</summary>
/// <param name="Spec">Опис цілком.</param>
/// <param name="RowVersion">Відмітка з попереднього читання; <c>null</c> — чернетки ще не було.</param>
public sealed record SaveReportDatasetDraftRequest(ReportDatasetSpec Spec, string? RowVersion);

/// <summary>Наслідок збереження чернетки.</summary>
public sealed record ReportDatasetSavedDto(int DatasetId, string RowVersion);

/// <summary>Наслідок перевірки.</summary>
/// <param name="CanPublish">Помилок немає.</param>
/// <param name="Diagnostics">Зауваження.</param>
public sealed record ReportDatasetCheckDto(bool CanPublish, IReadOnlyList<DatasetDiagnostic> Diagnostics);

/// <summary>Запит публікації.</summary>
public sealed record PublishReportDatasetRequest(string RowVersion, string Reason);

/// <summary>Наслідок публікації.</summary>
/// <param name="Revision">Номер опублікованої редакції.</param>
/// <param name="ViewName">Вʼюха набору.</param>
/// <param name="ViewAction">Що зробив генератор (<see cref="DatasetViewResult.Action"/>).</param>
/// <param name="ViewWarning">Чому вʼюха не оновилась, якщо так.</param>
/// <param name="Diagnostics">Попередження й довідки перевірки.</param>
public sealed record ReportDatasetPublishedDto(
    int Revision, string ViewName, string ViewAction, string? ViewWarning, IReadOnlyList<DatasetDiagnostic> Diagnostics);

/// <summary>Запит перегляду даних.</summary>
public sealed record PreviewReportDatasetRequest(int? ProjectId, int? PeriodFrom, int? PeriodTo, int? SourceOrdinal, int? Top);

/// <summary>Файл опису набору.</summary>
/// <summary>Зауваження покриття одного набору.</summary>
/// <param name="DatasetId">Набір.</param>
/// <param name="DatasetCode">Його код.</param>
/// <param name="Level">Рівень.</param>
/// <param name="MessageKey">Ключ каталогу рядків (<c>rds.coverage.*</c>).</param>
/// <param name="Message">Текст англійською — запасний.</param>
/// <param name="SourceOrdinal">Джерело (гілка).</param>
/// <param name="ColumnCode">Колонка набору.</param>
/// <param name="MessageParams">Підстановки для ключа.</param>
public sealed record ReportDatasetCoverageItemDto(
    int DatasetId,
    string DatasetCode,
    DatasetDiagnosticLevel Level,
    string MessageKey,
    string Message,
    int? SourceOrdinal,
    string? ColumnCode,
    IReadOnlyDictionary<string, string>? MessageParams);

/// <summary>
/// Розрахунок покриття наборів (docs/design/report-datasets/PLAN.md, 6.2) без перевірки прав: його кличуть і запит API,
/// і публікація версії шаблону.
/// </summary>
public sealed class ReportDatasetCoverage(IReportDatasetStore store)
{
    /// <summary>Рахує зауваження покриття діючих редакцій.</summary>
    /// <param name="datasetId">Один набір; <c>null</c> — усі чинні.</param>
    /// <param name="templateVersionId">Версія-кандидат: лише набори, що читають її шаблон.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<ReportDatasetCoverageItemDto>> EvaluateAsync(int? datasetId, int? templateVersionId, CancellationToken ct)
    {
        var specs = await store.PublishedSpecsAsync(datasetId, ct).ConfigureAwait(false);
        var tables = specs
            .SelectMany(s => ReportDatasetCoverageRules.Tables(s.Spec))
            .DistinctBy(k => $"{k.TemplateCode}\u0001{k.SheetCode}\u0001{k.TableCode}".ToUpperInvariant())
            .ToList();

        // integ-calc-pi-3: потоки розрахунку, які читають джерела «зовнішній розрахунок», — колонки вʼюхи за конфігурацією.
        var calcCodes = specs.SelectMany(s => ReportDatasetCoverageRules.CalcSubjects(s.Spec)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tables.Count == 0 && calcCodes.Count == 0)
        {
            return [];
        }

        // Версія-кандидат шаблону потоків не змінює: їх покриття — лише в загальному огляді.
        var calcSubjects = calcCodes.Count == 0 || templateVersionId is not null
            ? []
            : await store.CalcSubjectDetailsAsync(calcCodes, ct).ConfigureAwait(false);

        var histories = tables.Count == 0 ? [] : await store.TableHistoriesAsync(tables, templateVersionId, ct).ConfigureAwait(false);
        var candidateTemplates = histories
            .Where(h => h.Versions.Any(v => v.IsCandidate))
            .Select(h => h.Table.TemplateCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<ReportDatasetCoverageItemDto>();
        foreach (var revision in specs)
        {
            if (templateVersionId is not null && !(revision.Spec.Sources ?? []).Any(s => candidateTemplates.Contains(s.TemplateCode)))
            {
                continue;
            }

            result.AddRange(ReportDatasetCoverageRules.Evaluate(revision.Spec, histories, templateVersionId is null ? calcSubjects : null).Select(d => new ReportDatasetCoverageItemDto(
                revision.DatasetId, revision.Spec.Code, d.Level, d.MessageKey, d.Message, d.SourceOrdinal, d.ColumnCode, d.MessageParams)));
        }

        return result;
    }
}

/// <summary>Запит автомапінгу нового джерела.</summary>
/// <param name="Columns">Колонки набору (з чернетки, збереженої чи ні).</param>
/// <param name="TemplateCode">Код шаблону джерела.</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="Shape">Форма джерела.</param>
/// <param name="CalcSubjectCode">Для <see cref="ReportDatasetSourceShape.CalcSubject"/> — код потоку розрахунку.</param>
public sealed record ReportDatasetAutoMapRequest(
    IReadOnlyList<DatasetColumnSpec>? Columns, string TemplateCode, string SheetCode, string TableCode, ReportDatasetSourceShape Shape,
    string? CalcSubjectCode = null);

/// <summary>Пропозиція автомапінгу.</summary>
/// <param name="ViewName">Стабільна вʼюха джерела.</param>
/// <param name="SourceExists">Чи є ця вʼюха (немає — пропозицій немає).</param>
/// <param name="Proposals">Пропозиція на кожну колонку набору, у порядку колонок.</param>
public sealed record ReportDatasetAutoMapDto(string ViewName, bool SourceExists, IReadOnlyList<DatasetMapProposal> Proposals);

public sealed record ReportDatasetFile(byte[] Content, string FileBaseName);

/// <summary>Запит кратності приєднання.</summary>
/// <param name="SourceOrdinal">Номер джерела з 1.</param>
/// <param name="Alias">Псевдонім приєднання.</param>
public sealed record CheckReportDatasetJoinRequest(int SourceOrdinal, string Alias);

/// <summary>Спільне для обробників: пошук набору, перевірка опису, відмови.</summary>
public sealed class ReportDatasetChecker(IReportDatasetStore store, IReportDatasetViewGenerator views, ReportDatasetLimits limits)
{
    /// <summary>Стелі опису: з конфігурації (<c>ReportDatasets:MaxColumns</c>), типові — <see cref="ReportDatasetLimits"/>.</summary>
    public ReportDatasetLimits Limits { get; } = limits ?? throw new ArgumentNullException(nameof(limits));

    /// <summary>Перевіряє опис проти бази: колонки джерел беруться зі стабільних вʼюх.</summary>
    public async Task<IReadOnlyList<DatasetDiagnostic>> CheckAsync(ReportDatasetSpec spec, int? datasetId, AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var gasLevels = await GasLevelsAsync(store, spec, ct).ConfigureAwait(false);
        var notKnown = await UnknownTargetsAsync(store, spec, profile, gasLevels, ct).ConfigureAwait(false);

        var schemas = new Dictionary<int, DatasetSourceSchema>();
        var known = new Dictionary<(string, string, string, ReportDatasetSourceShape), DatasetSourceSchema>();

        // integ-calc-pi-3: джерела «зовнішній розрахунок» — потік має існувати й діяти, колонки — з вʼюхи rpt.cs_<Код>.
        var calcCodes = (spec.Sources ?? [])
            .Where(s => s.Shape == ReportDatasetSourceShape.CalcSubject && !string.IsNullOrWhiteSpace(s.CalcSubjectCode))
            .Select(s => s.CalcSubjectCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Dictionary<string, DatasetCalcSubject>? calcSubjects = null;
        IReadOnlyDictionary<string, string>? shadows = null;
        if (calcCodes.Count > 0)
        {
            var details = await store.CalcSubjectDetailsAsync(calcCodes, ct).ConfigureAwait(false);
            calcSubjects = details.ToDictionary(d => d.Subject.Code, d => d.Subject, StringComparer.OrdinalIgnoreCase);

            // F198: a code that cannot be read may be a shadow; then the answer names the calculation to choose.
            var unknown = calcCodes.Where(c => !calcSubjects.ContainsKey(c)).ToList();
            shadows = unknown.Count == 0 ? null : await store.ShadowsAsync(unknown, ct).ConfigureAwait(false);
        }

        for (var i = 0; i < (spec.Sources?.Count ?? 0); i++)
        {
            var s = spec.Sources![i];
            if (s.Shape == ReportDatasetSourceShape.CalcSubject)
            {
                if (!string.IsNullOrWhiteSpace(s.CalcSubjectCode) && calcSubjects!.ContainsKey(s.CalcSubjectCode.Trim()))
                {
                    var calcKey = (string.Empty, string.Empty, s.CalcSubjectCode.Trim().ToUpperInvariant(), s.Shape);
                    if (!known.TryGetValue(calcKey, out var calcSchema))
                    {
                        calcSchema = await views.DescribeCalcSubjectAsync(s.CalcSubjectCode.Trim(), ct).ConfigureAwait(false);
                        known[calcKey] = calcSchema;
                    }

                    schemas[i + 1] = calcSchema;
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(s.TemplateCode) || string.IsNullOrWhiteSpace(s.SheetCode) || string.IsNullOrWhiteSpace(s.TableCode))
            {
                continue;
            }

            var key = (s.TemplateCode, s.SheetCode, s.TableCode, s.Shape);
            if (!known.TryGetValue(key, out var schema))
            {
                schema = await views.DescribeSourceAsync(s.TemplateCode, s.SheetCode, s.TableCode, s.Shape, ct).ConfigureAwait(false);
                known[key] = schema;
            }

            schemas[i + 1] = schema;
        }

        // Приєднання: шапка документа — лише коли з неї щось береться; описані — усі з заданою ціллю.
        var joinSchemas = new Dictionary<(int Ordinal, string Alias), DatasetSourceSchema>();
        var knownJoins = new Dictionary<(ReportDatasetJoinKind?, string, string?), DatasetSourceSchema>();
        for (var i = 0; i < (spec.Sources?.Count ?? 0); i++)
        {
            var s = spec.Sources![i];
            var isCalc = s.Shape == ReportDatasetSourceShape.CalcSubject || ReportDatasetBaseRules.IsBase(s); // without a document
            if (string.IsNullOrWhiteSpace(s.TemplateCode) && !isCalc)
            {
                continue;
            }

            // F399: a permit, its table and a registry are read from the same view as a join by their codes.
            if (ReportDatasetBaseRules.ViewOf(s, gasLevels) is { } start)
            {
                schemas[i + 1] = notKnown.Contains((i + 1, null))
                    ? new DatasetSourceSchema(string.Empty, Exists: false, [])
                    : await Cached(start.Kind, start.Code, start.Table).ConfigureAwait(false);
            }

            // Потік розрахунку не має шапки документа й інших таблиць шаблону — лише дозвіл і реєстри (про решту скаже перевірка).
            var headerUsed = (s.Map?.Values ?? []).Any(m => string.Equals(m.Join, DatasetJoinSpec.HeaderAlias, StringComparison.OrdinalIgnoreCase))
                || (s.Joins ?? []).Any(j => (j.Keys ?? []).Any(k => string.Equals(k.From, DatasetJoinSpec.HeaderAlias, StringComparison.Ordinal)));
            if (headerUsed && !isCalc)
            {
                joinSchemas[(i + 1, DatasetJoinSpec.HeaderAlias)] = await Cached(null, s.TemplateCode, null).ConfigureAwait(false);
            }

            foreach (var join in s.Joins ?? [])
            {
                // «Інша таблиця документа» — стабільна вʼюха таблиці того самого шаблону: ті самі колонки, що в джерела.
                if (join.Kind == ReportDatasetJoinKind.TemplateTable)
                {
                    if (!isCalc && !string.IsNullOrWhiteSpace(join.Alias) && !string.IsNullOrWhiteSpace(join.Target?.Sheet)
                        && !string.IsNullOrWhiteSpace(join.Target?.Table))
                    {
                        var tableKey = (s.TemplateCode, join.Target.Sheet, join.Target.Table, ReportDatasetSourceShape.Wide);
                        if (!known.TryGetValue(tableKey, out var tableSchema))
                        {
                            tableSchema = await views
                                .DescribeSourceAsync(s.TemplateCode, join.Target.Sheet, join.Target.Table, ReportDatasetSourceShape.Wide, ct)
                                .ConfigureAwait(false);
                            known[tableKey] = tableSchema;
                        }

                        joinSchemas[(i + 1, join.Alias)] = tableSchema;
                    }

                    continue;
                }

                var (code, table) = join.Kind switch
                {
                    ReportDatasetJoinKind.PermitHeader => (join.Target?.PermitType, null),
                    ReportDatasetJoinKind.PermitTable => (join.Target?.PermitType, join.Target?.Table),
                    ReportDatasetJoinKind.Registry => (join.Target?.Registry, (string?)null),
                    _ => (null, null),
                };
                if (string.IsNullOrWhiteSpace(join.Alias) || string.IsNullOrWhiteSpace(code)
                    || (join.Kind == ReportDatasetJoinKind.PermitTable && string.IsNullOrWhiteSpace(table)))
                {
                    continue; // про неповний опис скаже перевірка
                }

                joinSchemas[(i + 1, join.Alias)] = notKnown.Contains((i + 1, join.Alias))
                    ? new DatasetSourceSchema(string.Empty, Exists: false, [])
                    : await Cached(join.Kind, code.Trim(), table?.Trim()).ConfigureAwait(false);
            }
        }

        var published = datasetId is { } id ? await store.GetPublishedAsync(id, ct).ConfigureAwait(false) : null;
        var found = ReportDatasetValidator.Validate(spec, published?.Spec, schemas, Limits, joinSchemas, calcSubjects, shadows);
        return found;

        async Task<DatasetSourceSchema> Cached(ReportDatasetJoinKind? kind, string code, string? table)
        {
            if (!knownJoins.TryGetValue((kind, code, table), out var schema))
            {
                schema = await views.DescribeJoinAsync(kind, code, table, ct).ConfigureAwait(false);
                knownJoins[(kind, code, table)] = schema;
            }

            return schema;
        }
    }

    /// <summary>The registries of the levels of the gas composition, asked for only when a source starts from one.</summary>
    private static async Task<IReadOnlyDictionary<DatasetGasLevel, string>> GasLevelsAsync(IReportDatasetStore store, ReportDatasetSpec spec, CancellationToken ct)
        => ReportDatasetBaseRules.AsksGas(spec)
            ? await store.GasLevelRegistriesAsync(ct).ConfigureAwait(false)
            : new Dictionary<DatasetGasLevel, string>();

    /// <summary>
    /// What a source starts from or joins that is not known to this reader (<c>null</c> - the base itself, otherwise the alias of the join): the rule of the
    /// registries it is kept in. The joined types are checked like the base; the tables of the source's own template are not asked for here.
    /// </summary>
    private static async Task<HashSet<(int Ordinal, string? Alias)>> UnknownTargetsAsync(
        IReportDatasetStore store, ReportDatasetSpec spec, AccessProfile profile, IReadOnlyDictionary<DatasetGasLevel, string> gasLevels, CancellationToken ct)
    {
        var types = new List<(int Ordinal, string? Alias, string Type, string? Table)>();
        var registries = new List<(int Ordinal, string? Alias, string Code)>();
        var refused = new List<(int Ordinal, string? Alias)>();
        foreach (var (source, ordinal) in (spec.Sources ?? []).Select((s, i) => (s, i + 1)))
        {
            if (ReportDatasetBaseRules.ViewOf(source, gasLevels) is { } start)
            {
                if (start.Kind == ReportDatasetJoinKind.Registry)
                {
                    registries.Add((ordinal, null, start.Code));
                }
                else
                {
                    types.Add((ordinal, null, start.Code, start.Table));
                }
            }

            // A join is read only when it is known: one that names nothing to ask about, or is of a kind these rows cannot have, is refused.
            foreach (var join in source.Joins ?? [])
            {
                var target = join.Target?.WithTrimmedCodes();
                switch (join.Kind)
                {
                    case ReportDatasetJoinKind.PermitHeader when !string.IsNullOrWhiteSpace(join.Alias) && !string.IsNullOrEmpty(target?.PermitType):
                        types.Add((ordinal, join.Alias, target.PermitType, null));
                        break;
                    case ReportDatasetJoinKind.PermitTable
                        when !string.IsNullOrWhiteSpace(join.Alias) && !string.IsNullOrEmpty(target?.PermitType) && !string.IsNullOrEmpty(target.Table):
                        types.Add((ordinal, join.Alias, target.PermitType, target.Table));
                        break;
                    case ReportDatasetJoinKind.Registry when !string.IsNullOrWhiteSpace(join.Alias) && !string.IsNullOrEmpty(target?.Registry):
                        registries.Add((ordinal, join.Alias, target.Registry));
                        break;
                    case ReportDatasetJoinKind.TemplateTable when !ReportDatasetBaseRules.IsBase(source):
                        break;
                    default:
                        refused.Add((ordinal, join.Alias ?? string.Empty));
                        break;
                }
            }
        }

        // One command for each kind of target there is, for any number of sources and joins.
        var headers = types.Count == 0 ? null : await store.PermitTypeRegistriesAsync(Codes(types.Select(t => t.Type)), ct).ConfigureAwait(false);
        IReadOnlyList<DatasetPermitTableRegistry> tables = types.All(t => t.Table is null)
            ? []
            : await store.PermitTableRegistriesAsync(Codes(types.Where(t => t.Table is not null).Select(t => t.Type)), ct).ConfigureAwait(false);
        var ids = registries.Count == 0 ? null : await store.RegistryIdsAsync(Codes(registries.Select(r => r.Code)), ct).ConfigureAwait(false);
        return
        [
            .. refused,
            .. types.Where(t => !Known(headers!.TryGetValue(t.Type, out var header) ? header : null) || (t.Table is not null && !Known(TableOf(t.Type, t.Table))))
                .Select(t => (t.Ordinal, t.Alias)),
            .. registries.Where(r => !Known(ids!.TryGetValue(r.Code, out var id) ? id : null)).Select(r => (r.Ordinal, r.Alias)),
        ];

        int? TableOf(string type, string table) => tables.FirstOrDefault(
            t => string.Equals(t.PermitType, type, StringComparison.OrdinalIgnoreCase) && string.Equals(t.Table, table, StringComparison.OrdinalIgnoreCase))?.RegistryDefId;

        bool Known(int? registry) => registry is { } id && !RegistryAccess.IsDenied(profile, id)
            && RegistryAccess.CanAccess(profile, "Registry.View", GrantLevel.Read, id);

        static List<string> Codes(IEnumerable<string> codes) => [.. codes.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Refuses to read rows when a source starts from or joins what is not known to this reader, in the words of the check.</summary>
    internal static async Task RequireTargetsAsync(IReportDatasetStore store, ReportDatasetSpec spec, AccessProfile profile, CancellationToken ct)
    {
        var gasLevels = await GasLevelsAsync(store, spec, ct).ConfigureAwait(false);
        var unknown = await UnknownTargetsAsync(store, spec, profile, gasLevels, ct).ConfigureAwait(false);
        if (unknown.Count > 0)
        {
            throw Invalid(
            [
                .. unknown.OrderBy(u => u.Ordinal).ThenBy(u => u.Alias, StringComparer.Ordinal).Select(u => u.Alias is null
                    ? ReportDatasetBaseRules.BaseMissing(spec.Sources[u.Ordinal - 1], u.Ordinal)
                    : ReportDatasetBaseRules.JoinTargetMissing(u.Ordinal, u.Alias)),
            ]);
        }
    }

    /// <summary>Whether a permit type, its table or a registry is known to this reader, by the rule of the joins.</summary>
    internal static async Task<bool> IsKnownAsync(
        IReportDatasetStore store, ReportDatasetJoinKind kind, string code, string? table, AccessProfile profile, CancellationToken ct)
    {
        var join = new DatasetJoinSpec("j", kind, new DatasetJoinTarget(PermitType: code, Table: table, Registry: code), []);
        var source = new DatasetSourceSpec(null, string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.Wide, null, null, null, null, null, null!, [join]);
        var spec = new ReportDatasetSpec(ReportDatasetSpec.CurrentSchema, string.Empty, new Dictionary<string, string>(), null, null, [], [source]);
        return (await UnknownTargetsAsync(store, spec, profile, new Dictionary<DatasetGasLevel, string>(), ct).ConfigureAwait(false)).Count == 0;
    }

    /// <summary>Refuses to describe the columns of a source with a base: the request has no code of a permit type; a join by that type gives them.</summary>
    internal static void RequireBuilt(ReportDatasetSourceShape shape)
    {
        if (ReportDatasetSource.HasBase(shape))
        {
            throw Invalid([ReportDatasetBaseRules.NotBuilt(1) with { SourceOrdinal = null }]);
        }
    }

    /// <summary>Відмова «набору немає».</summary>
    public static NotFoundException NotFound(int datasetId) => new(
        ErrorCodes.ReportDatasetNotFound,
        $"Звітного набору {datasetId} не існує.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-RDS-0404.dataset",
            ["datasetId"] = datasetId.ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>Відмова «чернетку змінив інший користувач».</summary>
    public static ConcurrencyConflictException DraftChanged(int datasetId) => new(
        ErrorCodes.ReportDatasetConflict,
        "Чернетку звітного набору тим часом змінив або опублікував інший користувач. Перечитайте її.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-RDS-0409.draftChanged",
            ["datasetId"] = datasetId.ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>Відмова «опис не проходить перевірку».</summary>
    public static BusinessRuleException Invalid(IReadOnlyList<DatasetDiagnostic> diagnostics) => new(
        ErrorCodes.ReportDatasetInvalid,
        "Опис звітного набору не проходить перевірку.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-RDS-0422.invalid",
            ["diagnostics"] = diagnostics.Where(d => d.Level == DatasetDiagnosticLevel.Error).ToList(),
        });

    /// <summary>Розбирає відмітку з Base64; хибна — як змінена чернетка.</summary>
    public static byte[] ParseRowVersion(string? rowVersion, int datasetId)
    {
        try
        {
            var bytes = Convert.FromBase64String(rowVersion ?? string.Empty);
            return bytes.Length == 0 ? throw DraftChanged(datasetId) : bytes;
        }
        catch (FormatException)
        {
            throw DraftChanged(datasetId);
        }
    }
}

/// <summary>Читання: список, опис для редактора, історія, колонки джерела, перевірка, файл.</summary>
public sealed class ReportDatasetQueries(
    IReportDatasetStore store,
    IReportDatasetViewGenerator views,
    ReportDatasetChecker checker,
    ReportDatasetCoverage coverage,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Потрібне право.</summary>
    public const string Permission = "ReportDataset.View";

    /// <summary>Розширення файла опису.</summary>
    public const string FileExtension = "ecr-report-dataset.json";

    /// <summary>Список наборів.</summary>
    public async Task<IReadOnlyList<ReportDatasetListItem>> ListAsync(string? templateCode, bool includeArchived, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await store.ListAsync(string.IsNullOrWhiteSpace(templateCode) ? null : templateCode.Trim(), includeArchived, ct).ConfigureAwait(false);
    }

    /// <summary>Опис для редактора.</summary>
    public async Task<ReportDatasetEditorDto> GetEditorAsync(int datasetId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var published = await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false);
        var draft = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false);
        var shown = draft ?? published ?? throw ReportDatasetChecker.NotFound(datasetId);
        return new ReportDatasetEditorDto(
            datasetId,
            IsDraft: draft is not null,
            shown.Revision,
            published?.Revision,
            ReportDatasetValidator.ViewName(shown.Spec.Code),
            shown.Spec,
            draft is null ? null : Convert.ToBase64String(draft.RowVersion),
            published?.Spec);
    }

    /// <summary>Історія редакцій.</summary>
    public async Task<IReadOnlyList<ReportDatasetRevisionInfo>> ListRevisionsAsync(int datasetId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (!await store.ExistsAsync(datasetId, ct).ConfigureAwait(false))
        {
            throw ReportDatasetChecker.NotFound(datasetId);
        }

        return await store.ListRevisionsAsync(datasetId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Колонки стабільної вʼюхи таблиці — для вибору в редакторі; для «зовнішнього розрахунку» — вʼюхи потоку
    /// <c>rpt.cs_&lt;Код&gt;</c> (<paramref name="calcSubjectCode"/>). Лише метадані, даних не читає.
    /// For a source of the gas composition - of its level (<paramref name="gasLevel"/>).
    /// </summary>
    public async Task<DatasetSourceSchema> DescribeSourceAsync(
        string? templateCode, string? sheetCode, string? tableCode, ReportDatasetSourceShape shape, CancellationToken ct, string? calcSubjectCode = null,
        DatasetGasLevel? gasLevel = null)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (shape == ReportDatasetSourceShape.GasComposition && gasLevel is { } level)
        {
            // A level is the registry with its role, so its columns and its right are those of the registry.
            var levels = await store.GasLevelRegistriesAsync(ct).ConfigureAwait(false);
            return levels.TryGetValue(level, out var registry)
                ? await DescribeJoinAsync(ReportDatasetJoinKind.Registry, registry, null, ct).ConfigureAwait(false)
                : new DatasetSourceSchema(string.Empty, Exists: false, []);
        }

        ReportDatasetChecker.RequireBuilt(shape);
        if (shape == ReportDatasetSourceShape.CalcSubject)
        {
            if (string.IsNullOrWhiteSpace(calcSubjectCode))
            {
                throw ReportDatasetChecker.Invalid(
                [
                    new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Error,
                        "rds.check.calcSubjectSource",
                        "An external calculation source needs a calculation stream and no template, sheet or table."),
                ]);
            }

            return await views.DescribeCalcSubjectAsync(calcSubjectCode.Trim(), ct).ConfigureAwait(false);
        }

        return await views.DescribeSourceAsync(templateCode ?? string.Empty, sheetCode ?? string.Empty, tableCode ?? string.Empty, shape, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Потоки розрахунку для джерела «зовнішній розрахунок» (integ-calc-pi-3): код, назва, чи діє, тип дозволу, методологія.
    /// Лише метадані; право перегляду наборів.
    /// </summary>
    public async Task<IReadOnlyList<DatasetCalcSubject>> ListCalcSubjectsAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await store.CalcSubjectsAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Колонки вʼюхи приєднання — шапки чи таблиці дозволу, реєстру, шапки документа — для вибору в редакторі. Лише
    /// метадані, даних не читає.
    /// </summary>
    /// <param name="kind">Вид приєднання; без нього — шапка документа шаблону <paramref name="code"/>.</param>
    /// <param name="code">Код типу дозволу, реєстру або шаблону.</param>
    /// <param name="table">Код таблиці типу дозволу.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<DatasetSourceSchema> DescribeJoinAsync(ReportDatasetJoinKind? kind, string? code, string? table, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        // Колонки «іншої таблиці документа» віддає source-columns (це стабільна вʼюха таблиці), не цей запит.
        if (string.IsNullOrWhiteSpace(code) || (kind is { } k && !Enum.IsDefined(k)) || kind == ReportDatasetJoinKind.TemplateTable
            || (kind == ReportDatasetJoinKind.PermitTable && string.IsNullOrWhiteSpace(table)))
        {
            throw ReportDatasetChecker.Invalid(
            [
                new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error,
                    "rds.check.joinTarget",
                    "Choose what to join — a permit type, a permit type table or a registry."),
            ]);
        }

        code = code.Trim();
        table = kind == ReportDatasetJoinKind.PermitTable ? table!.Trim() : null;
        if (kind is { } joined && !await ReportDatasetChecker.IsKnownAsync(store, joined, code, table, profile, ct).ConfigureAwait(false))
        {
            return new DatasetSourceSchema(string.Empty, Exists: false, []); // one answer, whatever the reason
        }

        return await views.DescribeJoinAsync(kind, code, table, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Кратність приєднання в чернетці (а без неї — в діючій редакції): скільки рядків джерела лишилось без пари і скільки
    /// розмножилось. ⚠ Читає дані джерела (лише лічить) — кнопкою в редакторі; право редагування наборів.
    /// </summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="request">Джерело й псевдонім приєднання.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<DatasetJoinCardinality> CheckJoinAsync(int datasetId, CheckReportDatasetJoinRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, SaveReportDatasetHandler.Permission, ct).ConfigureAwait(false);

        var revision = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false)
            ?? await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false)
            ?? throw ReportDatasetChecker.NotFound(datasetId);
        var source = request.SourceOrdinal >= 1 && request.SourceOrdinal <= revision.Spec.Sources.Count
            ? revision.Spec.Sources[request.SourceOrdinal - 1]
            : null;
        if (source is null || !(source.Joins ?? []).Any(j => string.Equals(j.Alias, request.Alias, StringComparison.OrdinalIgnoreCase)))
        {
            throw ReportDatasetChecker.Invalid(
            [
                new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error,
                    "rds.check.joinUnknown",
                    $"Source {request.SourceOrdinal} has no join '{request.Alias}'. Save the draft before checking a join.",
                    request.SourceOrdinal,
                    MessageParams: new Dictionary<string, string> { ["join"] = request.Alias ?? string.Empty }),
            ]);
        }

        await ReportDatasetChecker.RequireTargetsAsync(store, revision.Spec, profile, ct).ConfigureAwait(false);
        return await views.CheckJoinAsync(revision.RevisionId, revision.RowVersion, request.SourceOrdinal, request.Alias, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Покриття діючих редакцій при зміні шаблону: що набір втратить чи пропустить в останній версії шаблону. Лише
    /// структура, даних не читає.
    /// </summary>
    /// <param name="datasetId">Один набір; <c>null</c> — усі чинні.</param>
    /// <param name="templateVersionId">«Що буде, якщо опублікувати цю версію шаблону»: лише набори, що її читають.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<ReportDatasetCoverageItemDto>> CoverageAsync(int? datasetId, int? templateVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        return await coverage.EvaluateAsync(datasetId, templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Рядки з даними поза межею джерел діючої редакції — «хтось вніс дані у стару таблицю після межі». ⚠ Читає дані
    /// (лише кількості за місяцями): кнопкою на сторінці набору, не при кожному відкритті.
    /// </summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<DatasetOutOfRangeRows>> OutOfRangeRowsAsync(int datasetId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (!await store.ExistsAsync(datasetId, ct).ConfigureAwait(false))
        {
            throw ReportDatasetChecker.NotFound(datasetId);
        }

        return await views.OutOfRangeRowsAsync(datasetId, ct).ConfigureAwait(false);
    }

    /// <summary>Підсумок останньої нічної перевірки «рядки поза межею». Даних не читає.</summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<DatasetRangeCheck> LastRangeCheckAsync(int datasetId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (!await store.ExistsAsync(datasetId, ct).ConfigureAwait(false))
        {
            throw ReportDatasetChecker.NotFound(datasetId);
        }

        return await views.LastRangeCheckAsync(datasetId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Що публікація версії шаблону зробить зі звітними наборами — для діалогу публікації версії. Те саме покриття з
    /// версією-кандидатом, але під правом публікації шаблону: той, хто публікує версію, має бачити наслідки й без прав
    /// на набори. Лише структура; публікації не блокує.
    /// </summary>
    /// <param name="templateVersionId">Версія шаблону, яку збираються опублікувати.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<ReportDatasetCoverageItemDto>> TemplateVersionImpactAsync(int templateVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, "Template.Publish", ct).ConfigureAwait(false);
        return await coverage.EvaluateAsync(null, templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Автомапінг нового джерела: пропозиція на кожну колонку набору (той самий код → перейменування колонок шаблону →
    /// схожість назв). Лише метадані; у чернетку нічого не пише — пропозицію підтверджує людина.
    /// </summary>
    public async Task<ReportDatasetAutoMapDto> AutoMapAsync(ReportDatasetAutoMapRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        ReportDatasetChecker.RequireBuilt(request.Shape);
        var isCalc = request.Shape == ReportDatasetSourceShape.CalcSubject;
        var schema = isCalc
            ? await views.DescribeCalcSubjectAsync(request.CalcSubjectCode ?? string.Empty, ct).ConfigureAwait(false)
            : await views.DescribeSourceAsync(request.TemplateCode, request.SheetCode, request.TableCode, request.Shape, ct).ConfigureAwait(false);
        var columns = request.Columns ?? [];
        if (!schema.Exists)
        {
            return new ReportDatasetAutoMapDto(
                schema.ViewName, false, [.. columns.Select(c => new DatasetMapProposal(c.Code, null, DatasetMapConfidence.None))]);
        }

        // У потоку розрахунку перейменувань колонок шаблону немає.
        var renames = isCalc
            ? []
            : await store.ColumnRenamesAsync(request.TemplateCode, request.SheetCode, request.TableCode, ct).ConfigureAwait(false);
        return new ReportDatasetAutoMapDto(schema.ViewName, true, ReportDatasetAutoMapper.Propose(columns, schema, renames));
    }

    /// <summary>Перевіряє опис (збережений чи ні) тими самими правилами, що й публікація.</summary>
    public async Task<ReportDatasetCheckDto> CheckAsync(int? datasetId, ReportDatasetSpec spec, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (datasetId is { } id && !await store.ExistsAsync(id, ct).ConfigureAwait(false))
        {
            throw ReportDatasetChecker.NotFound(id);
        }

        var diagnostics = await checker.CheckAsync(spec, datasetId, profile, ct).ConfigureAwait(false);
        return new ReportDatasetCheckDto(diagnostics.All(d => d.Level != DatasetDiagnosticLevel.Error), diagnostics);
    }

    /// <summary>Файл опису: чернетка, а без неї — діюча редакція.</summary>
    public async Task<ReportDatasetFile> ExportAsync(int datasetId, CancellationToken ct)
    {
        var editor = await GetEditorAsync(datasetId, ct).ConfigureAwait(false);
        var content = JsonSerializer.SerializeToUtf8Bytes(editor.Spec, ReportDatasetSpec.SerializerOptions);
        return new ReportDatasetFile(content, editor.Spec.Code);
    }
}

/// <summary>Створення набору й збереження чернетки.</summary>
public sealed class SaveReportDatasetHandler(
    IReportDatasetStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Потрібне право.</summary>
    public const string Permission = "ReportDataset.Edit";

    /// <summary>Створює набір із першою чернеткою. Опис може бути неповним: повну перевірку робить публікація.</summary>
    public async Task<ReportDatasetSavedDto> CreateAsync(ReportDatasetSpec spec, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        RequireStorable(spec);

        var id = await store.CreateAsync(spec, clock.UtcNow, ct).ConfigureAwait(false)
            ?? throw new ConcurrencyConflictException(
                ErrorCodes.ReportDatasetConflict,
                $"Звітний набір із кодом «{spec.Code}» уже існує.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-RDS-0409.codeTaken", ["code"] = spec.Code });

        var draft = await store.GetDraftAsync(id, ct).ConfigureAwait(false) ?? throw ReportDatasetChecker.NotFound(id);
        return new ReportDatasetSavedDto(id, Convert.ToBase64String(draft.RowVersion));
    }

    /// <summary>Зберігає чернетку цілком.</summary>
    public async Task<ReportDatasetSavedDto> SaveDraftAsync(int datasetId, SaveReportDatasetDraftRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        RequireStorable(request.Spec);

        var current = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false)
            ?? await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false)
            ?? throw ReportDatasetChecker.NotFound(datasetId);
        await RequireNotArchivedAsync(store, datasetId, ct).ConfigureAwait(false);

        // Код набору — частина імені вʼюхи й незмінний: чужий код у тілі — помилка викликача, а не перейменування.
        if (!string.Equals(current.Spec.Code, request.Spec.Code, StringComparison.Ordinal))
        {
            throw ReportDatasetChecker.Invalid(
            [
                new DatasetDiagnostic(DatasetDiagnosticLevel.Error, "rds.check.codeImmutable", "The dataset code cannot be changed."),
            ]);
        }

        var rowVersion = request.RowVersion is null ? null : ReportDatasetChecker.ParseRowVersion(request.RowVersion, datasetId);
        var saved = await store.SaveDraftAsync(datasetId, request.Spec, rowVersion, clock.UtcNow, ct).ConfigureAwait(false)
            ?? throw ReportDatasetChecker.DraftChanged(datasetId);
        return new ReportDatasetSavedDto(datasetId, Convert.ToBase64String(saved));
    }

    /// <summary>Архівний набір (вʼюху прибрано) не редагується й не публікується: інакше редакція зʼявилась би без вʼюхи.</summary>
    internal static async Task RequireNotArchivedAsync(IReportDatasetStore store, int datasetId, CancellationToken ct)
    {
        if (await store.IsArchivedAsync(datasetId, ct).ConfigureAwait(false) == true)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.ReportDatasetConflict,
                "Набір в архіві: редагувати й публікувати його не можна.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-RDS-0409.archived", ["datasetId"] = datasetId });
        }
    }

    /// <summary>
    /// Мінімум, без якого опис не лягає в таблиці: коди (вони ж обмеження бази) і унікальність колонок. Решту правил
    /// перевіряє публікація — чернетка має право бути недоробленою.
    /// </summary>
    private static void RequireStorable(ReportDatasetSpec? spec)
    {
        var problems = new List<DatasetDiagnostic>();
        if (spec is null)
        {
            problems.Add(new DatasetDiagnostic(DatasetDiagnosticLevel.Error, "rds.check.fileFormat", "The description is empty."));
            throw ReportDatasetChecker.Invalid(problems);
        }

        if (!ReportDataset.IsValidCode(spec.Code))
        {
            problems.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Error, "rds.check.datasetCode", "Dataset code: letters, digits and underscore, up to 100 characters."));
        }

        if (spec.Name is null || !spec.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
        {
            problems.Add(new DatasetDiagnostic(DatasetDiagnosticLevel.Error, "rds.check.nameRequired", "The dataset needs a name in at least one language."));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in spec.Columns ?? [])
        {
            if (!ReportDataset.IsValidCode(column.Code) || !Enum.IsDefined(column.Kind))
            {
                problems.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error, "rds.check.columnCode",
                    $"Column code '{column.Code}': letters, digits and underscore, up to 100 characters.", ColumnCode: column.Code));
            }
            else if (!seen.Add(column.Code))
            {
                problems.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error, "rds.check.columnDuplicate", $"Column '{column.Code}' is declared twice.", ColumnCode: column.Code));
            }
        }

        for (var i = 0; i < (spec.Sources?.Count ?? 0); i++)
        {
            var s = spec.Sources![i];
            var boundsOk = IsYearMonth(s.FromYearMonth) && IsYearMonth(s.ToYearMonth)
                           && !(s.FromYearMonth > s.ToYearMonth);
            foreach (var join in (s.Joins ?? []).Where(j => !Enum.IsDefined(j.Kind)))
            {
                problems.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error, "rds.check.joinTarget",
                    $"Source {i + 1}, join '{join.Alias}': choose what to join — a permit type, a permit type table or a registry.",
                    SourceOrdinal: i + 1,
                    MessageParams: new Dictionary<string, string> { ["join"] = join.Alias ?? string.Empty }));
            }

            if (ReportDatasetBaseRules.NotStorable(s, i + 1) is { } refused)
            {
                problems.Add(refused);
                continue;
            }

            if (ReportDatasetBaseRules.IsBase(s))
            {
                if (!boundsOk)
                {
                    problems.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Error, "rds.check.sourceBoundFormat",
                        $"Source {i + 1}: a bound is a year and month, yyyymm, and the first is not later than the last.", SourceOrdinal: i + 1));
                }

                continue;
            }

            if (s.Shape == ReportDatasetSourceShape.CalcSubject)
            {
                // «Зовнішній розрахунок»: лише код потоку, без таблиці шаблону (те саме тримає CK_ReportDatasetSource_CalcSubject).
                if (string.IsNullOrWhiteSpace(s.CalcSubjectCode) || s.CalcSubjectCode.Trim().Length > ReportDatasetSource.MaxCalcSubjectCodeLength
                    || !string.IsNullOrEmpty(s.TemplateCode) || !string.IsNullOrEmpty(s.SheetCode) || !string.IsNullOrEmpty(s.TableCode) || !boundsOk)
                {
                    problems.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Error, "rds.check.calcSubjectSource",
                        $"Source {i + 1}: an external calculation source needs a calculation stream, no template, sheet or table, and valid yyyymm bounds.",
                        SourceOrdinal: i + 1));
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(s.TemplateCode) || string.IsNullOrWhiteSpace(s.SheetCode) || string.IsNullOrWhiteSpace(s.TableCode)
                || s.TemplateCode.Length > 100 || s.SheetCode.Length > 100 || s.TableCode.Length > 100
                || !Enum.IsDefined(s.Shape) || !boundsOk || s.CalcSubjectCode is not null)
            {
                problems.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Error, "rds.check.sourceTable",
                    $"Source {i + 1}: template, sheet and table codes and valid yyyymm bounds are required.", SourceOrdinal: i + 1));
            }
        }

        if (problems.Count > 0)
        {
            throw ReportDatasetChecker.Invalid(problems);
        }

        static bool IsYearMonth(int? v) => v is null || (v is >= 190001 and <= 999912 && v % 100 is >= 1 and <= 12);
    }
}

/// <summary>Публікація чернетки: редакція стає діючою, вʼюха <c>rpt.ds_&lt;Код&gt;</c> перегенеровується.</summary>
public sealed class PublishReportDatasetHandler(
    IReportDatasetStore store,
    IReportDatasetViewGenerator views,
    ReportDatasetChecker checker,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Потрібне право.</summary>
    public const string Permission = "ReportDataset.Publish";

    /// <summary>Тип сутності в журналі публікацій.</summary>
    public const string AuditEntityType = "ReportDatasetRevision";

    /// <summary>Публікує чернетку.</summary>
    public async Task<ReportDatasetPublishedDto> HandleAsync(int datasetId, PublishReportDatasetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw ReportDatasetChecker.Invalid(
            [
                new DatasetDiagnostic(DatasetDiagnosticLevel.Error, "rds.check.reasonRequired", "A reason is required to publish a revision."),
            ]);
        }

        var draft = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false);
        if (draft is null)
        {
            throw await store.ExistsAsync(datasetId, ct).ConfigureAwait(false)
                ? ReportDatasetChecker.DraftChanged(datasetId)
                : ReportDatasetChecker.NotFound(datasetId);
        }

        await SaveReportDatasetHandler.RequireNotArchivedAsync(store, datasetId, ct).ConfigureAwait(false);
        var rowVersion = ReportDatasetChecker.ParseRowVersion(request.RowVersion, datasetId);
        if (!rowVersion.AsSpan().SequenceEqual(draft.RowVersion))
        {
            throw ReportDatasetChecker.DraftChanged(datasetId);
        }

        var diagnostics = await checker.CheckAsync(draft.Spec, datasetId, profile, ct).ConfigureAwait(false);
        if (diagnostics.Any(d => d.Level == DatasetDiagnosticLevel.Error))
        {
            throw ReportDatasetChecker.Invalid(diagnostics);
        }

        // F442: a draft that says what the revision in force says makes no new revision; the view is made anew if it is not there.
        var inForce = await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false);
        if (inForce is not null && inForce.Spec.SaysTheSameAs(draft.Spec))
        {
            var kept = await GenerateAsync(datasetId, draft.Spec.Code, ct).ConfigureAwait(false);
            return Answer(inForce.Revision, kept, diagnostics);
        }

        var now = clock.UtcNow;
        var published = await store.PublishDraftAsync(datasetId, rowVersion, profile.UserId, request.Reason.Trim(), now, ct).ConfigureAwait(false);
        if (published is null)
        {
            // The draft was changed, or a stream became a shadow after the check: a second check names it.
            var since = await checker.CheckAsync(draft.Spec, datasetId, profile, ct).ConfigureAwait(false);
            if (since.Any(d => d.Level == DatasetDiagnosticLevel.Error))
            {
                throw ReportDatasetChecker.Invalid(since);
            }

            throw ReportDatasetChecker.DraftChanged(datasetId);
        }

        await audit.WritePublicationEventAsync(
            new PublicationEventRecord(
                now,
                AuditEntityType,
                published.RevisionId,
                WhatIsPublished(draft.Spec, published.Revision),
                request.Reason.Trim(),
                profile.UserId),
            ct).ConfigureAwait(false);

        // Вʼюха — одразу: публікація без вʼюхи нічого не міняє для звіту. Не вдалося (читачі тримають вʼюху, джерело
        // зникло між перевіркою і генерацією) — редакція лишається опублікованою, вʼюха попередньою, причина у відповіді;
        // повторить фонова генерація.
        return Answer(published.Revision, await GenerateAsync(datasetId, draft.Spec.Code, ct).ConfigureAwait(false), diagnostics);
    }

    private async Task<DatasetViewResult> GenerateAsync(int datasetId, string code, CancellationToken ct)
    {
        var generated = await views.GenerateAsync(datasetId, ct).ConfigureAwait(false);
        return generated.Count > 0
            ? generated[0]
            : new DatasetViewResult(ReportDatasetValidator.ViewName(code), "Kept", "the generator returned nothing");
    }

    private static ReportDatasetPublishedDto Answer(int revision, DatasetViewResult view, IReadOnlyList<DatasetDiagnostic> diagnostics)
        => new(revision, view.ViewName, view.Action, view.Warning, [.. diagnostics.Where(d => d.Level != DatasetDiagnosticLevel.Error)]);

    /// <summary>What the journal keeps of a publication; the numbers of the sources that show drafts or rows not in force only when there are such.</summary>
    private static string WhatIsPublished(ReportDatasetSpec spec, int revision)
    {
        var bases = spec.Sources.Select((s, i) => (s.Base, Ordinal: i + 1)).Where(x => x.Base is not null).ToList();
        var drafts = bases.Where(x => x.Base!.Drafts == DatasetRowsAnswer.Show).Select(x => x.Ordinal).ToList();
        var notInForce = bases.Where(x => x.Base!.NotInForce == DatasetRowsAnswer.Show).Select(x => x.Ordinal).ToList();
        return drafts.Count == 0 && notInForce.Count == 0
            ? JsonSerializer.Serialize(new { dataset = spec.Code, revision })
            : JsonSerializer.Serialize(new { dataset = spec.Code, revision, sourcesWithDrafts = drafts, sourcesWithRowsNotInForce = notInForce });
    }
}

/// <summary>Перегляд рядків даних набору (чернетки, а без неї — діючої редакції).</summary>
/// <remarks>
/// ⛔ Рішення людини 03.12: перегляд читає стабільні вʼюхи напряму й оминає права на окремі документи. Тому окреме право
/// <see cref="ReportDatasetPermissions.PreviewData"/>, обовʼязковий проєкт і запис кожного перегляду в журнал безпеки.
/// </remarks>
public sealed class PreviewReportDatasetHandler(
    IReportDatasetStore store,
    IReportDatasetViewGenerator views,
    IAuditWriter audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Потрібне право.</summary>
    public const string Permission = "ReportDataset.PreviewData";

    /// <summary>Тип події в журналі безпеки.</summary>
    public const string PreviewedEventType = "ReportDatasetPreviewed";

    /// <summary>Рядків за замовчуванням.</summary>
    public const int DefaultTop = 200;

    /// <summary>Найбільше рядків за запит.</summary>
    public const int MaxTop = 1000;

    /// <summary>Повертає перші рядки.</summary>
    public async Task<DatasetPreview> HandleAsync(int datasetId, PreviewReportDatasetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        if (request.ProjectId is not { } projectId)
        {
            throw new BusinessRuleException(
                ErrorCodes.ReportDatasetInvalid,
                "Перегляд даних набору потребує проєкту.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-RDS-0422.projectRequired" });
        }

        var revision = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false)
            ?? await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false)
            ?? throw ReportDatasetChecker.NotFound(datasetId);

        await ReportDatasetChecker.RequireTargetsAsync(store, revision.Spec, profile, ct).ConfigureAwait(false);

        // Before the rows: a rebuild that ends in between is told once too often, not once too few.
        var rebuilds = await store.ViewRebuildsAsync(ct).ConfigureAwait(false);
        var top = Math.Clamp(request.Top ?? DefaultTop, 1, MaxTop);
        var preview = await views.PreviewAsync(
            revision.RevisionId, revision.RowVersion, projectId, request.PeriodFrom, request.PeriodTo, request.SourceOrdinal, top, ct).ConfigureAwait(false);
        if (preview.Rows.Count == 0 && DatasetSourceSchema.CutsYear(request.PeriodFrom, request.PeriodTo))
        {
            await RequireNoYearRowAsync(revision.Spec, request.SourceOrdinal, ct).ConfigureAwait(false);
        }

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                PreviewedEventType,
                TargetUserId: null,
                TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    dataset = revision.Spec.Code,
                    revision = revision.Revision,
                    projectId,
                    periodFrom = request.PeriodFrom,
                    periodTo = request.PeriodTo,
                    sourceOrdinal = request.SourceOrdinal,
                    rows = preview.Rows.Count,
                }),
                profile.UserId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        var sources = revision.Spec.Sources ?? [];
        var (since, failedAt) = ReportViewRebuild.Of(
            rebuilds, sources.Where((_, i) => request.SourceOrdinal is not { } only || only == i + 1).Select(s => s.TemplateCode));
        return preview with { ViewsRebuildingSince = since, ViewsRebuildFailedAt = failedAt };
    }

    /// <summary>Nothing was found for some months: a table that keeps a whole year in one row says so, instead of an empty list.</summary>
    private async Task RequireNoYearRowAsync(ReportDatasetSpec spec, int? sourceOrdinal, CancellationToken ct)
    {
        for (var i = 0; i < (spec.Sources?.Count ?? 0); i++)
        {
            var source = spec.Sources![i];
            if (source.Shape != ReportDatasetSourceShape.Wide || (sourceOrdinal is { } only && only != i + 1))
            {
                continue;
            }

            var schema = await views
                .DescribeSourceAsync(source.TemplateCode, source.SheetCode, source.TableCode, source.Shape, ct).ConfigureAwait(false);
            if (schema.OneRowAYear)
            {
                throw new BusinessRuleException(
                    ErrorCodes.ReportDatasetInvalid,
                    "The source keeps a whole year in one row, so there is nothing to show for some of its months.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = schema.MonthRowsSplit ? "err.ECR-RDS-0422.yearRowMonths" : "err.ECR-RDS-0422.yearRowWhole",
                    });
            }
        }
    }
}
