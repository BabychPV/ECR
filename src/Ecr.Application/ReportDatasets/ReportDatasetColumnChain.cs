using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Errors;

namespace Ecr.Application.ReportDatasets;

/// <summary>Хто збирає колонку: джерело → сутність збору → поле джерела.</summary>
/// <param name="SourceId">Джерело даних.</param>
/// <param name="SourceCode">Код джерела.</param>
/// <param name="EntityId">Сутність збору.</param>
/// <param name="EntityKind">Вид сутності (<c>D-597</c>).</param>
/// <param name="OwnerCode">Власник сутності (шаблон PI) або <c>null</c>.</param>
/// <param name="EntityCode">Код сутності.</param>
/// <param name="SourceField">Поле (атрибут) джерела, з якого береться значення.</param>
public sealed record ColumnChainCollectorDto(
    int SourceId, string SourceCode, int EntityId, string EntityKind, string? OwnerCode, string EntityCode, string SourceField);

/// <summary>Вхід методології — поле таблиці, яке читає скрипт (<c>D-568</c>), і хто його збирає.</summary>
public sealed record ColumnChainInputDto(string FieldCode, IReadOnlyList<ColumnChainCollectorDto> CollectedBy);

/// <summary>Методологія, що пише в колонку таблиці (<c>cfg.CalculationBinding</c>).</summary>
public sealed record ColumnChainMethodologyDto(int Id, string Code, string OutputCode, IReadOnlyList<ColumnChainInputDto> Inputs);

/// <summary>Колонка таблиці шаблону, з якої гілка бере значення.</summary>
/// <param name="ColumnCode">Код колонки (стабільної вʼюхи).</param>
/// <param name="Found">Чи є така колонка в таблиці хоч однієї версії шаблону (інакше — службова колонка вʼюхи).</param>
/// <param name="CollectedBy">Збір пише в колонку напряму.</param>
/// <param name="WrittenBy">Методології, що пишуть у колонку.</param>
public sealed record ColumnChainColumnDto(
    string ColumnCode, bool Found, IReadOnlyList<ColumnChainCollectorDto> CollectedBy, IReadOnlyList<ColumnChainMethodologyDto> WrittenBy);

/// <summary>Гілка набору (джерело) для обраної колонки.</summary>
/// <param name="SourceOrdinal">Номер джерела, з 1.</param>
/// <param name="Label">Підпис джерела.</param>
/// <param name="TemplateCode">Шаблон.</param>
/// <param name="SheetCode">Аркуш.</param>
/// <param name="TableCode">Таблиця (для приєднаної таблиці шаблону — вона).</param>
/// <param name="MapKind"><c>column</c>, <c>firstNonEmpty</c>, <c>constant</c>, <c>empty</c>, <c>service</c>.</param>
/// <param name="Value">Для <c>constant</c> — значення, для <c>service</c> — службове значення.</param>
/// <param name="JoinKind">Колонка з приєднаної вʼюхи: вид приєднання (<c>PermitHeader</c>, <c>Registry</c>, …) або <c>null</c>.</param>
/// <param name="Columns">Колонки таблиці шаблону з родоводом.</param>
/// <param name="CalcSubject">Джерело «зовнішній розрахунок»: колонка вʼюхи потоку → потік → методологія; інакше <c>null</c>.</param>
public sealed record ColumnChainBranchDto(
    int SourceOrdinal,
    string? Label,
    string TemplateCode,
    string SheetCode,
    string TableCode,
    string MapKind,
    string? Value,
    string? JoinKind,
    IReadOnlyList<ColumnChainColumnDto> Columns,
    ColumnChainCalcSubjectDto? CalcSubject = null);

/// <summary>
/// Ланцюг колонки джерела «зовнішній розрахунок» (integ-calc-pi-3, AC-4): колонка вʼюхи <c>rpt.cs_&lt;Код&gt;</c> → потік
/// розрахунку → методологія потоку.
/// </summary>
/// <param name="Code">Код потоку.</param>
/// <param name="Name">Назва потоку; <c>null</c> — потоку немає.</param>
/// <param name="Found">Чи потік існує.</param>
/// <param name="IsActive">Чи потік діє.</param>
/// <param name="MethodologyId">Методологія потоку.</param>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="ColumnName">Колонка вʼюхи потоку, з якої гілка бере значення; <c>null</c> — стала, порожня чи службова.</param>
/// <param name="ColumnKind">Вид колонки за конфігурацією потоку: <c>Input</c>, <c>Output</c>, <c>Permit</c>, <c>Service</c>; <c>null</c> — немає в конфігурації.</param>
/// <param name="SourceName">Звідки колонка в потоці: поле входу, вихід методології, поле дозволу.</param>
public sealed record ColumnChainCalcSubjectDto(
    string Code,
    string? Name,
    bool Found,
    bool IsActive,
    int? MethodologyId,
    string? MethodologyCode,
    string? ColumnName,
    string? ColumnKind,
    string? SourceName);

/// <summary>
/// «Показати ланцюг» колонки звітного набору (PI-FLOW-B, <c>D-600</c>): колонка <c>rpt.ds_*</c> → колонка таблиці шаблону →
/// методологія, що її пише, → входи методології → сутність збору → джерело.
/// </summary>
/// <param name="DatasetId">Набір.</param>
/// <param name="ColumnCode">Колонка набору.</param>
/// <param name="FromDraft">Ланцюг за чернеткою (як у редакторі), інакше — за діючою редакцією.</param>
/// <param name="Branches">Гілки (джерела набору) у порядку вʼюхи.</param>
public sealed record ReportDatasetColumnChainDto(int DatasetId, string ColumnCode, bool FromDraft, IReadOnlyList<ColumnChainBranchDto> Branches);

/// <summary>
/// <c>GET /api/v1/report-datasets/{id}/column-chain?column=</c> — родовід колонки набору. Лише читання метаданих; право
/// <c>ReportDataset.View</c> (як перегляд опису набору).
/// </summary>
public sealed class ReportDatasetColumnChainHandler(
    IReportDatasetStore store,
    IDataLineageReader lineage,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Потрібне право — те саме, що в перегляду опису набору (<see cref="ReportDatasetQueries.Permission"/>).</summary>
    public const string Permission = "ReportDataset.View";

    /// <summary>Ключ відмови «такої колонки в наборі немає».</summary>
    public const string ColumnMissingKey = "err.ECR-RDS-0404.column";

    /// <summary>Ланцюг колонки.</summary>
    /// <param name="datasetId">Набір.</param>
    /// <param name="columnCode">Колонка набору.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ReportDatasetColumnChainDto> HandleAsync(int datasetId, string? columnCode, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var draft = await store.GetDraftAsync(datasetId, ct).ConfigureAwait(false);
        var shown = draft ?? await store.GetPublishedAsync(datasetId, ct).ConfigureAwait(false)
            ?? throw ReportDatasetChecker.NotFound(datasetId);
        var column = shown.Spec.Columns.FirstOrDefault(c => string.Equals(c.Code, columnCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw ColumnMissing(datasetId, columnCode);

        var plan = Plan(shown.Spec, column.Code);
        var addresses = plan.SelectMany(p => p.Addresses).Distinct().ToList();
        var lineages = addresses.Count == 0
            ? []
            : await lineage.ReadColumnsAsync(addresses, ct).ConfigureAwait(false);
        var byAddress = lineages.ToDictionary(l => l.Address);

        // Потоки розрахунку гілок «зовнішній розрахунок»: потік, методологія, вид колонки вʼюхи за конфігурацією.
        var calcCodes = plan.Where(p => p.Branch.CalcSubject is not null).Select(p => p.Branch.CalcSubject!.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var calc = calcCodes.Count == 0 ? [] : await store.CalcSubjectDetailsAsync(calcCodes, ct).ConfigureAwait(false);

        return new ReportDatasetColumnChainDto(
            datasetId,
            column.Code,
            draft is not null,
            [.. plan.Select(p => p.Branch with
            {
                Columns = [.. p.Addresses.Select(a => byAddress.TryGetValue(a, out var l) ? ToDto(l) : new ColumnChainColumnDto(a.ColumnCode, false, [], []))],
                CalcSubject = p.Branch.CalcSubject is { } cs ? Resolve(cs, calc) : null,
            })]);
    }

    /// <summary>Доповнює гілку потоку даними потоку й конфігурацією колонки його вʼюхи.</summary>
    private static ColumnChainCalcSubjectDto Resolve(ColumnChainCalcSubjectDto branch, IReadOnlyList<DatasetCalcSubjectDetail> subjects)
    {
        var detail = subjects.FirstOrDefault(d => string.Equals(d.Subject.Code, branch.Code, StringComparison.OrdinalIgnoreCase));
        if (detail is null)
        {
            return branch;
        }

        var viewColumn = branch.ColumnName is null
            ? null
            : detail.Columns.FirstOrDefault(c => string.Equals(c.ColumnName, branch.ColumnName, StringComparison.OrdinalIgnoreCase));
        return branch with
        {
            Name = detail.Subject.Name,
            Found = true,
            IsActive = detail.Subject.IsActive,
            MethodologyId = detail.Subject.MethodologyId,
            MethodologyCode = detail.Subject.MethodologyCode,
            ColumnKind = viewColumn?.Kind,
            SourceName = viewColumn?.SourceName,
        };
    }

    /// <summary>Гілка плану: каркас відповіді й адреси колонок таблиць, чий родовід треба прочитати.</summary>
    public sealed record PlannedBranch(ColumnChainBranchDto Branch, IReadOnlyList<LineageColumnAddress> Addresses);

    /// <summary>
    /// Гілки набору для колонки: звідки кожне джерело бере її значення. Колонки приєднаної таблиці того самого шаблону
    /// (<see cref="ReportDatasetJoinKind.TemplateTable"/>) — адреси цієї таблиці; інші приєднання (дозвіл, реєстр) —
    /// гілка з видом приєднання, без колонок шаблону.
    /// </summary>
    /// <param name="spec">Опис набору.</param>
    /// <param name="columnCode">Колонка набору.</param>
    public static IReadOnlyList<PlannedBranch> Plan(ReportDatasetSpec spec, string columnCode)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var branches = new List<PlannedBranch>();

        for (var i = 0; i < spec.Sources.Count; i++)
        {
            var source = spec.Sources[i];
            var map = source.Map.FirstOrDefault(m => string.Equals(m.Key, columnCode, StringComparison.OrdinalIgnoreCase)).Value
                ?? new DatasetMapSpec(ReportDatasetMapKind.Empty);

            // integ-calc-pi-3: потік розрахунку — не таблиця шаблону; родовід шаблону не читається, ланцюг іде через потік.
            if (source.Shape == ReportDatasetSourceShape.CalcSubject)
            {
                var calcJoinKind = string.IsNullOrWhiteSpace(map.Join)
                    ? null
                    : source.Joins?.FirstOrDefault(j => string.Equals(j.Alias, map.Join, StringComparison.OrdinalIgnoreCase))?.Kind.ToString() ?? map.Join;
                var calcColumn = calcJoinKind is null
                    ? map.Kind switch
                    {
                        ReportDatasetMapKind.Column => map.Column,
                        ReportDatasetMapKind.FirstNonEmpty => map.Columns?.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)),
                        _ => null,
                    }
                    : null;
                branches.Add(new PlannedBranch(
                    new ColumnChainBranchDto(
                        i + 1, source.Label, string.Empty, string.Empty, string.Empty,
                        JsonNamingPolicyCamel(map.Kind.ToString()),
                        map.Kind switch { ReportDatasetMapKind.Constant => map.Value, ReportDatasetMapKind.Service => map.Service, _ => null },
                        calcJoinKind,
                        [],
                        new ColumnChainCalcSubjectDto(source.CalcSubjectCode ?? string.Empty, null, false, false, null, null, calcColumn, null, null)),
                    []));
                continue;
            }

            var (sheet, table, joinKind) = (source.SheetCode, source.TableCode, (string?)null);
            if (!string.IsNullOrWhiteSpace(map.Join))
            {
                var join = source.Joins?.FirstOrDefault(j => string.Equals(j.Alias, map.Join, StringComparison.OrdinalIgnoreCase));
                if (join is { Kind: ReportDatasetJoinKind.TemplateTable, Target.Table: { Length: > 0 } joined })
                {
                    (sheet, table) = (join.Target.Sheet ?? source.SheetCode, joined);
                }
                else
                {
                    joinKind = join?.Kind.ToString() ?? map.Join;
                }
            }

            IReadOnlyList<string> columns = joinKind is not null || ReportDatasetBaseRules.IsBase(source)
                ? []
                : map.Kind switch
                {
                    ReportDatasetMapKind.Column when !string.IsNullOrWhiteSpace(map.Column) => [map.Column],
                    ReportDatasetMapKind.FirstNonEmpty => [.. (map.Columns ?? []).Where(c => !string.IsNullOrWhiteSpace(c))],
                    _ => [],
                };

            var value = map.Kind switch
            {
                ReportDatasetMapKind.Constant => map.Value,
                ReportDatasetMapKind.Service => map.Service,
                _ => null,
            };

            branches.Add(new PlannedBranch(
                new ColumnChainBranchDto(
                    i + 1, source.Label, source.TemplateCode, sheet, table,
                    JsonNamingPolicyCamel(map.Kind.ToString()), value, joinKind, []),
                [.. columns.Select(c => new LineageColumnAddress(source.TemplateCode, sheet, table, c))]));
        }

        return branches;
    }

    private static ColumnChainColumnDto ToDto(LineageColumn l)
        => new(
            l.Address.ColumnCode,
            l.Found,
            [.. l.CollectedBy.Select(ToDto)],
            [.. l.WrittenBy.Select(m => new ColumnChainMethodologyDto(
                m.Id, m.Code, m.OutputCode, [.. m.Inputs.Select(i => new ColumnChainInputDto(i.FieldCode, [.. i.CollectedBy.Select(ToDto)]))]))]);

    private static ColumnChainCollectorDto ToDto(LineageCollector c)
        => new(c.SourceId, c.SourceCode, c.EntityId, c.EntityKind.ToString(), c.OwnerCode, c.EntityCode, c.SourceField);

    private static string JsonNamingPolicyCamel(string name)
        => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    private static NotFoundException ColumnMissing(int datasetId, string? columnCode) => new(
        ErrorCodes.ReportDatasetNotFound,
        $"У звітному наборі {datasetId} немає колонки «{columnCode}».",
        new Dictionary<string, object?>
        {
            ["messageKey"] = ColumnMissingKey,
            ["datasetId"] = datasetId.ToString(CultureInfo.InvariantCulture),
            ["column"] = columnCode ?? string.Empty,
        });
}
