// src/Ecr.Application/Templates/GetTemplateStructureHandler.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates;

/// <summary>
/// Структура версії — **з кешу, без звернення до БД** для самого дерева
/// аркушів/таблиць/колонок.
/// </summary>
/// <remarks>
/// Ключ `v{id}:r{rev}` (ФВ-2.5) робить інвалідацію непотрібною для
/// презентаційних правок: інша ревізія — інший ключ. Структурні правки
/// чернетки (<c>PUT …/sheets/{code}</c>) ревізію не піднімають — вони
/// скидають кеш явно (<see cref="IMetadataCache.InvalidateAsync"/>), тим
/// самим способом, що й публікація.
/// </remarks>
public sealed class GetTemplateStructureHandler(
    IMetadataCache metadata,
    IUnitCatalog units,
    IRepository<TemplateVersion, int> versions,
    IDocumentStore documents,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Повертає структуру версії.</summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<TemplateStructureDto> HandleAsync(int templateVersionId, CancellationToken ct)
    {
        // ⛔ Право перевіряється ТУТ (`A7-53`). До цього ендпоінт мав лише
        // `[Authorize]`, тобто оголошене контрактом право не перевіряв ніхто.
        await Security.PermissionCheck
            .RequireAsync(access, currentUser, "Template.View", ct)
            .ConfigureAwait(false);

        // ⛔ Жодного звернення до DbContext звідси: воно заборонене
        // архітектурним тестом, і не заради чистоти шарів. Структура читається
        // на кожне відкриття таблиці; похід у базу тут з'їв би весь бюджет
        // запиту ще до того, як почнеться читання даних.
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);

        // ⚠ Легкий запит поверх кешованого дерева — той самий клас, що й
        // запит ревізії в `MetadataCache.GetAsync` сам: PK-пошук, не Include.
        // Статус — НЕ частина кешованого знімка (`ФВ-2.5` прив'язує кеш до
        // структури, а не до стану), тому питається окремо і завжди свіжий.
        var version = await versions.FindAsync(templateVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.TemplateNotFound,
                $"Template version {templateVersionId} does not exist.",
                new Dictionary<string, object?>
                {
                    // Той самий ключ, що Repository<T,TId>.GetAsync/TemplateVersionStore
                    // та решта: той самий факт «версії немає».
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        // ⛔ Одиниці розв'язуються і тут: конфігуратор без позначень
        // показував би «тип: Decimal» і жодної підказки, у чому саме
        // вимірюється колонка (`ФВ-16.1`).
        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        var symbolById = catalogue.Units.Values.ToDictionary(u => u.Id, u => Units.UnitSymbolText.Of(u).Get(currentUser.Language) ?? u.Code);

        // ⚠ Директива "live-попередження про порушення SheetGroupRule":
        // правила складу читаються ОКРЕМИМ легким запитом поверх кешованого
        // дерева (той самий клас звернення, що й `versions.FindAsync` вище) —
        // вони не частина презентаційного знімка `ФВ-2.5`, а клієнту потрібні
        // ДО того, як він обере склад, щоб попередити ще на чекбоксах.
        var groupRules = await documents.GetGroupRulesAsync(templateVersionId, ct).ConfigureAwait(false);

        var sheets = snapshot.Sheets
            .OrderBy(s => s.Ordinal)
            .Select(sheet => new SheetDto(
                sheet.Id,
                sheet.Code,
                sheet.NameL10n,
                sheet.Ordinal,
                sheet.SheetGroup,
                sheet.IsMandatory,
                sheet.IsVisible,
                [.. sheet.Tables.OrderBy(t => t.Ordinal).Select(table => Table(table, symbolById))],
                sheet.IsCopyable))
            .ToList();

        return new TemplateStructureDto(
            snapshot.TemplateVersionId, snapshot.PresentationRevision, !version.IsStructurallyFrozen, sheets,
            [.. groupRules.Select(r => new SheetGroupRuleDto(r.SheetGroup, r.RuleKind, r.TargetGroup))])
        {
            Layout = version.Layout,
            WorkflowMode = version.WorkflowMode,
        };
    }

    // ⚠ Сигнатура тримає крок за `TableDto` (W5.1: `NameL10n`/`Ordinal`
    // додано, щоб редактор таблиці міг попередньо заповнити форму зі
    // структури, а не лише зі свіжого `PUT`). Це єдиний виробник DTO —
    // конструктор запису вимагає значення для кожного поля, тож зміна форми
    // `TableDto` без цього рядка просто не збереться.
    private static TableDto Table(TableDef table, IReadOnlyDictionary<int, string> symbols)
    {
        // ⛔ Формули читаються тут, один раз на таблицю, а не всередині
        // Column()/Row(): table.Formulas — плоский список без індексу за
        // ціллю, і без цих словників кожна колонка/рядок перебирала б його
        // цілком (квадратична проєкція від розміру таблиці). Лише НЕ
        // видалені — той самий фільтр, що вже стоїть у
        // FormulaDefHandlers.FindTarget: м'яко видалена формула не мала б
        // з'являтися в редакторі, ніби вона все ще діє.
        var columnFormulas = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope == FormulaScope.Column && f.ColumnDefId is not null)
            .ToDictionary(f => f.ColumnDefId!.Value, f => f);
        var rowFormulas = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope == FormulaScope.Row && f.RowDefId is not null)
            .ToDictionary(f => f.RowDefId!.Value, f => f);

        return new TableDto(
            table.Id,
            table.Code,
            table.NameL10n,
            table.Ordinal,
            table.LayoutKind,
            table.RowMode,
            table.MaxDynamicRows,
            [.. table.Columns.OrderBy(c => c.Ordinal).Select(c => Column(c, symbols, columnFormulas))],
            [.. RowsOf(table, rowFormulas)])
        {
            HeaderGroups =
            [
                .. table.HeaderGroups
                    .OrderBy(g => g.Ordinal).ThenBy(g => g.Id)
                    .Select(g => new TemplateHeaderGroupDto(g.Id, g.Code, g.ParentGroupId, g.Ordinal, g.HeaderL10n)),
            ],
            CellFormulas = [.. CellFormulasOf(table)],
            RowExclusion = TableRowExclusionDto.Of(table),
            ZeroInputMonthGivesZeroResults = table.ZeroInputMonthGivesZeroResults,
        };
    }

    /// <summary>✎ D-461: формули окремих комірок (Id і прапорець ручного значення) — зі знімка, без запитів.</summary>
    private static IEnumerable<TemplateCellFormulaDto> CellFormulasOf(TableDef table)
    {
        var keys = table.Rows.ToDictionary(r => r.Id, r => r.RowKeyValue);
        return table.Formulas
            .Where(f => !f.IsDeleted && f.Scope == FormulaScope.Cell && f.ColumnDefId is not null
                        && f.RowDefId is { } rowId && keys.ContainsKey(rowId))
            .OrderBy(f => f.Id)
            .Select(f => new TemplateCellFormulaDto(
                f.Id, keys[f.RowDefId!.Value], f.ColumnDefId!.Value, f.Expression, f.Dialect, f.AllowManualOverride));
    }

    /// <summary>Рядки таблиці з розгорнутою ієрархією за ключами.</summary>
    private static IEnumerable<TemplateRowDto> RowsOf(
        TableDef table, IReadOnlyDictionary<int, FormulaDef> rowFormulas)
    {
        var keysById = table.Rows.ToDictionary(r => r.Id, r => r.RowKeyValue);
        return table.Rows.OrderBy(r => r.Ordinal).Select(r => Row(r, keysById, rowFormulas));
    }

    private static TemplateColumnDto Column(
        ColumnDef column, IReadOnlyDictionary<int, string> symbols, IReadOnlyDictionary<int, FormulaDef> formulas)
    {
        var formula = formulas.GetValueOrDefault(column.Id);

        return new TemplateColumnDto(
            column.Id,
            column.Code,

            // ⚠ Заголовок віддається ВСІМА мовами, а не однією. Екран
            // структури — це редактор презентаційного шару, і правка підпису
            // англійською не має стирати російський із казахським.
            column.HeaderL10n,
            column.DataType.ToString(),
            column.Ordinal,
            column.IsReadOnly,
            column.IsRequired,
            column.IsHidden,
            column.DisplayFormat,
            column.UnitId is { } unitId && symbols.TryGetValue(unitId, out var symbol) ? symbol : null,
            formula?.Expression,
            formula?.Dialect,
            column.WidthPx,
            column.HeaderGroupId,
            column.IsMonthColumn,
            column.MonthNumber)
        {
            ShowTotal = column.ShowsTotal,
            FormulaId = formula?.Id,
            AllowManualOverride = formula?.AllowManualOverride == true,
            LookupRegistryDefId = column.LookupRegistryDefId,
        };
    }

    private static TemplateRowDto Row(
        RowDef row, Dictionary<int, string> keysById, IReadOnlyDictionary<int, FormulaDef> rowFormulas)
    {
        var formula = rowFormulas.GetValueOrDefault(row.Id);

        return new TemplateRowDto(
            row.Id,
            row.RowKeyValue,
            row.Ordinal,
            row.RowKind.ToString(),
            row.LabelL10n.Get("en"),

            // ⚠ Батько віддається КЛЮЧЕМ, а не Id: клієнт будує ієрархію за
            // ідентичностями, які переживають клон версії. Id після клону інші.
            row.ParentRowDefId is { } parent && keysById.TryGetValue(parent, out var key) ? key : null,
            row.IsReadOnly,
            formula?.Expression,
            formula?.Dialect)
        {
            FormulaId = formula?.Id,
            AllowManualOverride = formula?.AllowManualOverride == true,
            ExportName = row.ExportName,
            ExportAliases = row.ExportAliases.Count == 0 ? null : row.ExportAliases,
            CalculationRole = row.CalculationRole,
            CalculationTarget = row.CalculationTarget,
            MonthNumber = row.MonthNumber,
            UnitId = row.UnitId,
        };
    }
}
