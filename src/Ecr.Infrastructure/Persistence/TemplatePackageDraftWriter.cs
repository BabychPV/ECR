// src/Ecr.Infrastructure/Persistence/TemplatePackageDraftWriter.cs
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Точка відмови для тестів атомарності імпорту: кличеться після запису структури, до формул.</summary>
/// <remarks>
/// ⚠ Лише шов для тесту «пізня відмова → нічого не записано»; у продукті — <see cref="NoTemplateImportFault"/>.
/// </remarks>
public interface ITemplateImportFaultProbe
{
    /// <summary>Викликається всередині транзакції імпорту після запису структури чернетки.</summary>
    public void AfterStructure();
}

/// <summary>Продуктова реалізація шва: нічого не робить.</summary>
public sealed class NoTemplateImportFault : ITemplateImportFaultProbe
{
    /// <inheritdoc />
    public void AfterStructure()
    {
    }
}

/// <summary>
/// Чернетка версії шаблону з пакета — у порядку клону (<see cref="TemplateVersionCloner"/>): шаблон і версія → структура
/// (аркуші, таблиці, групи заголовків, колонки, рядки, поля шапки) → стилі й перев'язування (групи, каскади, батьки, стилі)
/// за кодами → формули й правила (їм потрібні ключі колонок і рядків, <c>CK_Formula_Scope</c>) → псевдоніми, зв'язки, умовне
/// форматування, правила груп, «рядки, що не рахуються».
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Сутності — КОНСТРУКТОРАМИ й методами домену (ті самі інваріанти, що й ручна правка: коди, місячні колонки, точність,
/// одиниця не для Unit-колонки, дублі кодів у таблиці). Лише властивості, яких ручний конструктор не задає взагалі
/// (<c>IsBusinessKey</c>, <c>IsScopeField</c>, <c>IsIndexed</c>, <c>CascadeFromColumnId</c>, <c>IsCrossSheet</c>,
/// <c>IsSnapshot</c>, теги шаблону), ставляться так само, як їх переносить клон, — віддзеркаленням.
/// </para>
/// <para>
/// ⛔ Пише в транзакції ВИКЛИКАЧА й не комітить. Шаблон серіалізується <c>sp_getapplock</c> на код (власник —
/// транзакція): два однакові імпорти не будують дві чернетки — другий після першого впирається в зайнятий номер версії
/// (<c>409</c>), а не в <c>UQ_*</c> (<c>500</c>).
/// </para>
/// </remarks>
public sealed class TemplatePackageDraftWriter(
    EcrDbContext db, ITemplateVersionStore store, ITemplateImportFaultProbe? fault = null) : ITemplatePackageDraftWriter
{
    /// <inheritdoc />
    public async Task<TemplateImportWriteResult> WriteAsync(
        TemplatePackageDto package, string versionNumber, int userId, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Template import writes only in the caller's transaction.");
        }

        // integ-source-doc-reader-generic: a package of an older build gets the former source reader rules.
        package = package with { TemplateVersion = TemplatePackageFormerReaderRules.Fill(package.TemplateVersion) };

        await LockTemplateCodeAsync(package.Template.Code, ct).ConfigureAwait(false);

        // ── Шаблон ───────────────────────────────────────────────────────────────
        var template = await db.Templates.FirstOrDefaultAsync(t => t.Code == package.Template.Code, ct).ConfigureAwait(false);
        if (template is null)
        {
            var templateId = await store.CreateTemplateAsync(
                package.Template.Code, package.Template.NameL10n.Values, userId, utcNow, ct).ConfigureAwait(false);
            template = await db.Templates.SingleAsync(t => t.Id == templateId, ct).ConfigureAwait(false);
            template.SetSingleDocumentPerProject(package.Template.SingleDocumentPerProject);
            template.SetYearEditWindow(package.Template.YearEditWindow);
            template.SetMaxDocumentsPerProject(package.Template.MaxDocumentsPerProject);
            if (package.Template.Tags.Count > 0)
            {
                Set(template, nameof(Template.TagsJson), JsonSerializer.Serialize(package.Template.Tags));
            }
        }

        // ── Посилання на каталоги за кодами ───────────────────────────────────────
        var registryCodes = package.TemplateVersion.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns)
            .Select(c => c.LookupRegistry)
            .Concat(package.TemplateVersion.HeaderFields.Select(f => f.LookupRegistry))
            .Concat(package.TemplateVersion.Sheets.SelectMany(s => s.Tables)
                .SelectMany(t => t.RowExclusion?.CountedEntries.Select(e => e.Registry) ?? []))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => registryCodes.Contains(r.Code))
            .Select(r => new { r.Id, r.Code })
            .ToDictionaryAsync(r => r.Code, r => r.Id, StringComparer.OrdinalIgnoreCase, ct).ConfigureAwait(false);
        var unitCodes = package.Dependencies.Units.Select(u => u.Code).ToList();
        var units = await db.Units.AsNoTracking()
            .Where(u => unitCodes.Contains(u.Code))
            .Select(u => new { u.Id, u.Code })
            .ToDictionaryAsync(u => u.Code, u => u.Id, StringComparer.OrdinalIgnoreCase, ct).ConfigureAwait(false);

        int Registry(string code) => registries.TryGetValue(code, out var id) ? id : throw Reference("registry", code);
        int Unit(string code) => units.TryGetValue(code, out var id) ? id : throw Reference("unit", code);

        // ── Версія і структура (без формул і правил) ─────────────────────────────
        await store.CreateDraftAsync(template.Id, versionNumber, userId, utcNow, ct).ConfigureAwait(false);
        var version = await db.TemplateVersions.SingleAsync(v => v.TemplateId == template.Id && v.Version == versionNumber, ct)
            .ConfigureAwait(false);
        version.SetLayout(package.TemplateVersion.Layout);
        version.SetWorkflowMode(package.TemplateVersion.WorkflowMode);

        var tables = new Dictionary<(string Sheet, string Table), (TableDef Table, TemplatePackageTableDto Dto)>();
        foreach (var sheetDto in package.TemplateVersion.Sheets)
        {
            var sheet = new SheetDef(version.Id, EcrCode.Create(sheetDto.Code), sheetDto.NameL10n, sheetDto.Ordinal);
            sheet.SetGroup(sheetDto.SheetGroup);
            sheet.SetMandatory(sheetDto.IsMandatory);
            sheet.SetCopyable(sheetDto.IsCopyable);
            sheet.SetVisible(sheetDto.IsVisible);
            version.AddSheet(sheet);

            foreach (var tableDto in sheetDto.Tables)
            {
                var table = new TableDef(0, EcrCode.Create(tableDto.Code), tableDto.NameL10n, tableDto.Ordinal, tableDto.LayoutKind, tableDto.RowMode);
                table.SetMaxDynamicRows(tableDto.MaxDynamicRows);
                table.SwitchStorage(tableDto.StorageMode);
                table.SetZeroInputMonthGivesZeroResults(tableDto.ZeroInputMonthGivesZeroResults ?? false);
                sheet.AddTable(table);
                tables[(sheetDto.Code, tableDto.Code)] = (table, tableDto);

                foreach (var groupDto in tableDto.HeaderGroups)
                {
                    table.AddHeaderGroup(new ColumnHeaderGroupDef(0, EcrCode.Create(groupDto.Code), groupDto.HeaderL10n, groupDto.Ordinal));
                }

                foreach (var c in tableDto.Columns)
                {
                    var column = new ColumnDef(0, EcrCode.Create(c.Code), c.HeaderL10n, c.Ordinal, c.DataType);
                    column.SetNumericFormat(c.Precision, c.Scale);
                    if (c.LookupRegistry is not null)
                    {
                        column.SetLookup(Registry(c.LookupRegistry), c.LookupFilter);
                    }

                    if (c.Unit is not null)
                    {
                        column.SetUnit(Unit(c.Unit));
                    }

                    if (c.IsMonthColumn || c.MonthNumber is not null)
                    {
                        column.SetMonth(c.IsMonthColumn, c.MonthNumber);
                    }

                    column.SetPresentation(c.DefaultValue, c.DisplayFormat, null);
                    column.SetWidth(c.WidthPx);
                    column.SetHidden(c.IsHidden);
                    if (c.ShowTotal is { } showTotal)
                    {
                        column.SetShowTotal(showTotal);
                    }

                    column.SetRequired(c.IsRequired);
                    column.SetReadOnly(c.IsReadOnly);
                    Set(column, nameof(ColumnDef.IsBusinessKey), c.IsBusinessKey);
                    Set(column, nameof(ColumnDef.IsScopeField), c.IsScopeField);
                    Set(column, nameof(ColumnDef.IsIndexed), c.IsIndexed);
                    table.AddColumn(column);
                }

                foreach (var r in tableDto.Rows)
                {
                    var row = new RowDef(0, RowKey.Create(r.RowKey), r.Ordinal, r.LabelL10n, r.RowKind);
                    row.SetReadOnly(r.IsReadOnly);
                    row.SetCellDefaults(r.CellDefaults);
                    row.SetExportName(r.ExportName);
                    row.SetExportAliases(r.ExportAliases);
                    row.SetCalculationRole(r.CalculationRole ?? Domain.Enums.RowCalculationRole.None);
                    row.SetCalculationTarget(r.CalculationTarget);
                    row.SetMonthNumber(r.MonthNumber is 0 ? null : r.MonthNumber);
                    row.SetUnit(r.Unit is null ? null : Unit(r.Unit));
                    table.AddRow(row);
                }
            }
        }

        foreach (var f in package.TemplateVersion.HeaderFields)
        {
            var field = new HeaderFieldDef(version.Id, EcrCode.Create(f.Code), f.LabelL10n, f.Ordinal, f.DataType);
            field.SetRequired(f.IsRequired);
            field.AssignSystemRole(f.SystemRole);
            if (f.LookupRegistry is not null)
            {
                field.SetLookup(Registry(f.LookupRegistry));
            }

            version.AddHeaderField(field);
        }

        var styles = new Dictionary<string, StyleDef>(StringComparer.Ordinal);
        foreach (var s in package.TemplateVersion.Styles)
        {
            var style = new StyleDef(version.Id, EcrCode.Create(s.Code));
            style.SetAppearance(
                s.FontName, s.FontSize is null ? null : decimal.Parse(s.FontSize, CultureInfo.InvariantCulture), s.IsBold, s.IsItalic,
                s.ForegroundArgb, s.BackgroundArgb, s.BorderJson, s.HorizontalAlign, s.VerticalAlign, s.WrapText, s.NumberFormat);
            db.StyleDefs.Add(style);
            styles[s.Code] = style;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // ── Перев'язування за кодами (ключі вже є) ───────────────────────────────
        int? Style(string? code) => code is null ? null : styles.TryGetValue(code, out var s) ? s.Id : throw Reference("style", code);

        var columnIds = new Dictionary<(string, string, string), int>();
        foreach (var ((sheetCode, tableCode), (table, _)) in tables)
        {
            foreach (var column in table.Columns)
            {
                columnIds[(sheetCode, tableCode, column.Code)] = column.Id;
            }
        }

        foreach (var ((sheetCode, tableCode), (table, dto)) in tables)
        {
            table.SetHeaderStyle(Style(dto.HeaderStyle));
            var groups = table.HeaderGroups.ToDictionary(g => g.Code, StringComparer.Ordinal);
            foreach (var groupDto in dto.HeaderGroups.Where(g => g.Parent is not null))
            {
                groups[groupDto.Code].SetParent(groups.TryGetValue(groupDto.Parent!, out var parent) ? parent.Id : throw Reference("headerGroup", groupDto.Parent!));
            }

            foreach (var c in dto.Columns)
            {
                var column = table.Columns.Single(x => x.Code == c.Code);
                if (c.HeaderGroup is not null)
                {
                    column.SetHeaderGroup(groups.TryGetValue(c.HeaderGroup, out var group) ? group.Id : throw Reference("headerGroup", c.HeaderGroup));
                }

                if (c.CascadeFrom is { } cascade)
                {
                    Set(column, nameof(ColumnDef.CascadeFromColumnId),
                        columnIds.TryGetValue((cascade.Sheet, cascade.Table, cascade.Column), out var id) ? id : throw Reference("column", $"{cascade.Sheet}/{cascade.Table}/{cascade.Column}"));
                }

                column.SetPresentation(c.DefaultValue, c.DisplayFormat, Style(c.Style));
            }

            var rows = table.Rows.ToDictionary(r => r.RowKeyValue, StringComparer.Ordinal);
            foreach (var r in dto.Rows)
            {
                var row = rows[r.RowKey];
                row.SetStyle(Style(r.Style));
                if (r.ParentRowKey is not null)
                {
                    row.SetParent(rows.TryGetValue(r.ParentRowKey, out var parent) ? parent.Id : throw Reference("row", $"{sheetCode}/{tableCode}/{r.ParentRowKey}"));
                }
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        fault?.AfterStructure();

        // ── Формули, правила, псевдоніми, «рядки, що не рахуються» ───────────────
        var entryRefs = package.TemplateVersion.Sheets.SelectMany(s => s.Tables)
            .SelectMany(t => t.RowExclusion?.CountedEntries ?? [])
            .ToList();
        var entryIds = new Dictionary<(string, string), long>();
        foreach (var group in entryRefs.GroupBy(e => e.Registry, StringComparer.OrdinalIgnoreCase))
        {
            var registryId = Registry(group.Key);
            var codes = group.Select(e => e.Entry).Distinct(StringComparer.Ordinal).ToList();
            foreach (var row in await db.RegistryEntries.AsNoTracking()
                         .Where(e => e.RegistryDefId == registryId && codes.Contains(e.Code) && !e.IsDeleted)
                         .Select(e => new { e.Id, e.Code })
                         .ToListAsync(ct).ConfigureAwait(false))
            {
                entryIds[(group.Key.ToUpperInvariant(), row.Code.ToUpperInvariant())] = row.Id;
            }
        }

        foreach (var ((sheetCode, tableCode), (table, dto)) in tables)
        {
            var columns = table.Columns.ToDictionary(c => c.Code, StringComparer.Ordinal);
            var rows = table.Rows.ToDictionary(r => r.RowKeyValue, StringComparer.Ordinal);
            int ColumnId(string code) => columns.TryGetValue(code, out var c) ? c.Id : throw Reference("column", $"{sheetCode}/{tableCode}/{code}");
            int RowId(string key) => rows.TryGetValue(key, out var r) ? r.Id : throw Reference("row", $"{sheetCode}/{tableCode}/{key}");

            foreach (var f in dto.Formulas)
            {
                var formula = new FormulaDef(table.Id, f.Scope, f.Expression, f.Dialect);
                if (f.Scope == Domain.Enums.FormulaScope.Cell && f.Column is not null && f.RowKey is not null)
                {
                    formula.AssignCell(RowId(f.RowKey), ColumnId(f.Column));
                }
                else
                {
                    if (f.Column is not null)
                    {
                        formula.AssignColumn(ColumnId(f.Column));
                    }

                    if (f.RowKey is not null)
                    {
                        formula.AssignRow(RowId(f.RowKey));
                    }
                }

                formula.SetAllowManualOverride(f.AllowManualOverride);
                Set(formula, nameof(FormulaDef.IsCrossSheet), f.IsCrossSheet);
                Set(formula, nameof(FormulaDef.IsSnapshot), f.IsSnapshot);
                db.FormulaDefs.Add(formula);
            }

            foreach (var v in dto.ValidationRules)
            {
                var rule = new ValidationRule(
                    table.Id, EcrCode.Create(v.Code), v.Severity, v.Scope, v.Expression, v.MessageL10n,
                    v.Column is null ? null : ColumnId(v.Column));
                rule.Update(v.Severity, v.Scope, v.Expression, v.MessageL10n, v.Column is null ? null : ColumnId(v.Column), v.IsActive);
                db.ValidationRules.Add(rule);
            }

            foreach (var a in dto.MonthInputAliases)
            {
                db.MonthInputAliases.Add(new MonthInputAlias(table.Id, a.Alias, a.MonthNumber, ColumnId(a.Column)));
            }

            if (dto.RowExclusion is { } exclusion)
            {
                var counted = exclusion.CountedEntries
                    .Select(e => entryIds.TryGetValue((e.Registry.ToUpperInvariant(), e.Entry.ToUpperInvariant()), out var id)
                        ? id
                        : throw Reference("registryEntry", $"{e.Registry}/{e.Entry}"))
                    .ToList();
                table.SetRowExclusion(new TableRowExclusion(exclusion.StatusColumn, counted, exclusion.EmptyIsExcluded, exclusion.StatusRequired));
            }
        }

        foreach (var c in package.TemplateVersion.ConditionalFormats)
        {
            db.ConditionalFormatRules.Add(new ConditionalFormatRule(
                version.Id, c.ColumnCode, c.Ordinal, c.Operator, c.Value, c.ValueTo, c.BackgroundHex, c.ForegroundHex, c.IsBold,
                c.Scope, c.TableCode, c.RowKeys, c.RefColumnCode, c.Pattern));
        }

        foreach (var g in package.TemplateVersion.SheetGroupRules)
        {
            db.SheetGroupRules.Add(new SheetGroupRule(version.Id, g.SheetGroup, g.RuleKind, g.TargetGroup));
        }

        // Код зв'язку унікальний по ВСІЙ системі (UQ_TableRelationDef): зайнятий — той самий суфікс, що й у клоні.
        var renames = new List<TemplateImportRenameDto>();
        var relationCodes = package.TemplateVersion.Relations.Select(r => r.Code).ToList();
        var taken = (await db.TableRelations.AsNoTracking().Where(r => relationCodes.Contains(r.Code)).Select(r => r.Code)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in package.TemplateVersion.Relations)
        {
            var source = tables.TryGetValue((r.Source.Sheet, r.Source.Table), out var s) ? s.Table.Id : throw Reference("table", $"{r.Source.Sheet}/{r.Source.Table}");
            var target = tables.TryGetValue((r.Target.Sheet, r.Target.Table), out var t) ? t.Table.Id : throw Reference("table", $"{r.Target.Sheet}/{r.Target.Table}");
            var code = r.Code;
            if (taken.Contains(code))
            {
                code = TemplateVersionStore.ClonedRelationCode(code, version.Id);
                renames.Add(new TemplateImportRenameDto("relation", r.Code, code));
            }

            var relation = new TableRelationDef(EcrCode.Create(code), source, target, r.RelationKind, r.MatchJson);
            relation.Update(source, target, r.RelationKind, r.MatchJson, r.MapJson, r.OnSourceChange, r.IsActive);
            db.TableRelations.Add(relation);
        }

        await AddCalculationBindingsAsync(package, tables, columnIds, ct).ConfigureAwait(false);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return new TemplateImportWriteResult(template.Id, version.Id, renames);
    }

    /// <summary>
    /// Прив'язки розрахунку пакета (D-588) — на колонки НОВОЇ чернетки, як їх копіює клон версії
    /// (<c>TemplateVersionStore.CloneCalculationBindingsAsync</c>): <c>TableDefId</c> — з колонки, ключі предиката — шляхи → Id
    /// колонок чернетки, вимкнена лишається вимкненою.
    /// </summary>
    /// <remarks>
    /// ⛔ Лише додавання на колонки щойно створеної чернетки: прив'язки інших версій (і опублікованих) не чіпаються — адреса
    /// прив'язки містить <c>ColumnDefId</c>, а колонки чернетки нові. Усе вже перевірив план (ті самі правила, що ручний запис);
    /// посилання, що тут не розв'язалось, — відмова всього імпорту, а не пропуск.
    /// </remarks>
    private async Task AddCalculationBindingsAsync(
        TemplatePackageDto package,
        Dictionary<(string Sheet, string Table), (TableDef Table, TemplatePackageTableDto Dto)> tables,
        Dictionary<(string, string, string), int> columnIds,
        CancellationToken ct)
    {
        var bindings = package.TemplateVersion.CalculationBindings ?? [];
        if (bindings.Count == 0)
        {
            return;
        }

        var codes = bindings.Select(b => b.Methodology).Distinct(StringComparer.Ordinal).ToList();
        var methodologies = await db.Methodologies.AsNoTracking()
            .Where(m => codes.Contains(m.Code))
            .Select(m => new { m.Id, m.Code })
            .ToDictionaryAsync(m => m.Code, m => m.Id, StringComparer.OrdinalIgnoreCase, ct).ConfigureAwait(false);

        int? ColumnId(TemplatePackageColumnRefDto c) => columnIds.TryGetValue((c.Sheet, c.Table, c.Column), out var id) ? id : null;

        foreach (var b in bindings)
        {
            var path = TemplatePackageBindingMatch.Path(b.Column);
            var columnId = ColumnId(b.Column) ?? throw Reference("column", path);
            var tableId = tables[(b.Column.Sheet, b.Column.Table)].Table.Id;
            var methodologyId = methodologies.TryGetValue(b.Methodology, out var id) ? id : throw Reference("methodology", b.Methodology);
            var match = TemplatePackageBindingMatch.FromPackage(b.Match, ColumnId, out var unresolved)
                ?? throw Reference("column", unresolved ?? path);

            var binding = new CalculationBinding(tableId, columnId, methodologyId, b.Output, match);

            // ⚠ Через метод домену й для активної: він відхиляє порожній предикат (ECR-CFG-0422), а конструктор — ні.
            binding.Update(match, b.IsActive);
            db.CalculationBindings.Add(binding);
        }
    }

    private async Task LockTemplateCodeAsync(string code, CancellationToken ct)
    {
        // ⛔ Власник — транзакція: замок звільняє коміт або відкат, а не кінець запиту.
        var result = await db.Database
            .SqlQueryRaw<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 30000; SELECT @rc AS [Value];",
                "ecr:template-import:" + code.ToUpperInvariant())
            .ToListAsync(ct).ConfigureAwait(false);
        if (result.Count == 0 || result[0] < 0)
        {
            throw new BusinessRuleException(
                "ECR-TMPL-0409",
                $"Шаблон «{code}» саме імпортується іншим запитом: спробуйте ще раз.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-TMPL-0409.templateImportBusy", ["code"] = code });
        }
    }

    private static BusinessRuleException Reference(string kind, string code)
        => new(
            "ECR-TMPL-0422",
            $"Пакет посилається на {kind} «{code}», якого немає: нічого не записано.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.templateImportReferenceMissing",
                ["kind"] = kind,
                ["code"] = code,
            });

    // ⛔ Лише властивості з `TemplatePackageFieldMap.ReflectionSet`: решта — методами домену.
    private static void Set(object entity, string property, object? value)
    {
        var name = entity.GetType().Name + "." + property;
        if (!TemplatePackageFieldMap.ReflectionSet.Contains(name))
        {
            throw new InvalidOperationException($"{name} is not in the TemplatePackageFieldMap.ReflectionSet list.");
        }

        (entity.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{entity.GetType().Name} has no property {property}."))
            .SetValue(entity, value);
    }
}
