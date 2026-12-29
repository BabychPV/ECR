// src/Ecr.Application/Templates/Package/Import/TemplatePackageGraph.cs
using System.Reflection;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Структура версії з пакета як сутності домену в пам'яті (аркуші, таблиці, колонки, рядки) з тимчасовими Id — для
/// перевірки виразів тим самим кодом, що й ручна правка (<see cref="PublishChecks.CheckExpression"/>).
/// </summary>
/// <remarks>
/// ⛔ Сутності будуються КОНСТРУКТОРАМИ й методами домену (<c>EcrCode.Create</c>, <c>RowKey.Create</c>, <c>SetMonth</c>…):
/// недопустимий код чи комбінація відхиляється тими самими перевірками, що й у конструкторі, і стає блокером із місцем.
/// Id тимчасові (додатні лічильником) і ніде не зберігаються.
/// </remarks>
public sealed class TemplatePackageGraph
{
    private static readonly PropertyInfo IdProperty = typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!;

    private int _nextId = 1;

    private TemplatePackageGraph()
    {
    }

    /// <summary>Версія в пам'яті.</summary>
    public TemplateVersion Version { get; private set; } = null!;

    /// <summary>Тимчасовий Id таблиці за (аркуш, таблиця).</summary>
    public Dictionary<(string Sheet, string Table), TableDef> Tables { get; } = [];

    /// <summary>Тимчасовий Id колонки за (аркуш, таблиця, колонка).</summary>
    public Dictionary<(string Sheet, string Table, string Column), ColumnDef> Columns { get; } = [];

    /// <summary>Будує граф; помилки домену — у <paramref name="problems"/> (місце, текст), елемент пропускається.</summary>
    /// <param name="version">Версія з пакета.</param>
    /// <param name="problems">Куди писати відхилення.</param>
    public static TemplatePackageGraph Build(TemplatePackageVersionDto version, List<TemplateImportIssueDto> problems)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(problems);

        var graph = new TemplatePackageGraph();
        var result = new TemplateVersion(0, version.Version, 0, DateTime.UnixEpoch);
        graph.SetId(result);
        graph.Version = result;

        foreach (var sheetDto in version.Sheets)
        {
            var sheet = graph.Try(problems, sheetDto.Code, () =>
            {
                var s = new SheetDef(result.Id, EcrCode.Create(sheetDto.Code), sheetDto.NameL10n ?? new LocalizedText(), sheetDto.Ordinal);
                s.SetGroup(sheetDto.SheetGroup);
                return s;
            });
            if (sheet is null)
            {
                continue;
            }

            graph.SetId(sheet);
            result.AddSheet(sheet);

            foreach (var tableDto in sheetDto.Tables)
            {
                var where = $"{sheetDto.Code}/{tableDto.Code}";
                var table = graph.Try(problems, where, () => new TableDef(
                    sheet.Id, EcrCode.Create(tableDto.Code), tableDto.NameL10n ?? new LocalizedText(), tableDto.Ordinal,
                    tableDto.LayoutKind, tableDto.RowMode));
                if (table is null)
                {
                    continue;
                }

                graph.SetId(table);
                sheet.AddTable(table);
                graph.Tables[(sheetDto.Code, tableDto.Code)] = table;

                foreach (var columnDto in tableDto.Columns)
                {
                    var column = graph.Try(problems, $"{where}/{columnDto.Code}", () =>
                    {
                        var c = new ColumnDef(
                            table.Id, EcrCode.Create(columnDto.Code), columnDto.HeaderL10n ?? new LocalizedText(), columnDto.Ordinal,
                            columnDto.DataType);
                        if (columnDto.IsMonthColumn || columnDto.MonthNumber is not null)
                        {
                            c.SetMonth(columnDto.IsMonthColumn, columnDto.MonthNumber);
                        }

                        return c;
                    });
                    if (column is null)
                    {
                        continue;
                    }

                    graph.SetId(column);
                    table.AddColumn(column);
                    graph.Columns[(sheetDto.Code, tableDto.Code, columnDto.Code)] = column;
                }

                foreach (var rowDto in tableDto.Rows)
                {
                    var row = graph.Try(problems, $"{where}/{rowDto.RowKey}", () =>
                    {
                        // ✎ L-огляд #1208: та сама перевірка, що в збереженні рядка — блокер сухого прогону, а не 500 у записі.
                        RowExportRules.Validate(rowDto.RowKey, rowDto.ExportName, rowDto.ExportAliases, rowDto.CalculationTarget);
                        RowExportRules.ValidateMonth(table, rowDto.RowKey, rowDto.MonthNumber);
                        var r = new RowDef(
                            table.Id, RowKey.Create(rowDto.RowKey), rowDto.Ordinal, rowDto.LabelL10n ?? new LocalizedText(), rowDto.RowKind);
                        r.SetCalculationRole(rowDto.CalculationRole ?? RowCalculationRole.None);
                        return r;
                    });
                    if (row is null)
                    {
                        continue;
                    }

                    graph.SetId(row);
                    table.AddRow(row);
                }
            }
        }

        return graph;
    }

    private void SetId(Entity<int> entity) => IdProperty.SetValue(entity, _nextId++);

    private T? Try<T>(List<TemplateImportIssueDto> problems, string location, Func<T> build)
        where T : class
    {
        try
        {
            return build();
        }
        catch (Exception ex) when (ex is DomainException or ArgumentException or Errors.EcrException)
        {
            problems.Add(TemplateImportMessages.Issue(
                "structureInvalid", "structureInvalid", location, ex.Message, ("message", ex.Message)));
            return null;
        }
    }
}
