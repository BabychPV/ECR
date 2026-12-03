// tests/Ecr.Application.Tests/Templates/TemplatePackageBindingTests.cs
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// Прив'язки розрахунку в пакеті шаблону (D-588): мапер (числові ключі предиката → шляхи, fail-closed), перетворення
/// предиката в обидва боки і план імпорту (кожен блокер, старий пакет без прив'язок, хеш плану).
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати <c>continue</c> після нерозв'язаного ключа в мапері → червоний
/// <see cref="Нерозвязане_не_вивантажується_а_попередження_називає_місце"/>; прибрати перевірку виходу для активної в плані →
/// червоний <see cref="Кожне_порушення_блокер_з_місцем"/>.
/// </remarks>
public sealed class TemplatePackageBindingTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    private static readonly RealFormulaEngine Engine = new();

    // ── Мапер ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Числові_ключі_предиката_стають_шляхами_вимкнена_лишається_вимкненою()
    {
        var source = TemplatePackageMapperTests.Source();
        var status = ColumnId(source, "STATUS");
        var source2 = source with
        {
            CalculationBindings =
            [
                Bind(source, "QTY", "M3", "OUT1", $"{{\"{Id(status)}\":\"ACT\",\"note\":\"x\"}}"),
                Bind(source, "CITY", "M1", "OUT2", "{}", isActive: false),
            ],
        };

        var package = TemplatePackageMapper.Map(source2, Now, null);

        var bindings = package.TemplateVersion.CalculationBindings!;
        Assert.Equal(2, bindings.Count);
        Assert.Equal(new TemplatePackageCalculationBindingDto(new("S1", "T1", "CITY"), "M1", "OUT2", false, "{}"), bindings[0]);
        var qty = bindings[1];
        Assert.Equal(new TemplatePackageColumnRefDto("S1", "T1", "QTY"), qty.Column);
        Assert.Equal(("M3", "OUT1", true), (qty.Methodology, qty.Output, qty.IsActive));
        Assert.Equal("{\"S1/T1/STATUS\":\"ACT\",\"note\":\"x\"}", qty.Match);

        // Методологія лише з прив'язки — у залежностях; жодного Id бази в тексті пакета.
        Assert.Contains(package.Dependencies.Methodologies, m => m.Code == "M3");
        var json = JsonSerializer.Serialize(package, ExportTemplatePackageHandler.SerializerOptions);
        Assert.DoesNotMatch(new Regex(@"9[1-9]\d{5}", RegexOptions.None, TimeSpan.FromSeconds(1)), json);
        Assert.DoesNotContain(package.Warnings, w => w.Contains("Прив'язка", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Нерозвязане_не_вивантажується_а_попередження_називає_місце()
    {
        var source = TemplatePackageMapperTests.Source();
        var deleted = ColumnId(source, "DEL");
        var source2 = source with
        {
            CalculationBindings =
            [
                Bind(source, "DEL", "M1", "OUT1", "{}"),
                Bind(source, "QTY", "M1", "OUT2", $"{{\"{Id(deleted)}\":\"ACT\"}}"),
                Bind(source, "QTY", "M1", "OUT3", "{\"a/b\":\"ACT\"}"),
                Bind(source, "QTY", "M1", "OUT4", "not json"),
                Bind(source, "QTY", "M1", "OUT5", "{}"),
            ],
        };

        var package = TemplatePackageMapper.Map(source2, Now, null);

        var kept = Assert.Single(package.TemplateVersion.CalculationBindings!);
        Assert.Equal("OUT5", kept.Output);
        Assert.Contains(package.Warnings, w => w.Contains("M1.OUT1", StringComparison.Ordinal) && w.Contains("колонки", StringComparison.Ordinal));
        Assert.Contains(package.Warnings, w => w.Contains("S1/T1/QTY ← M1.OUT2", StringComparison.Ordinal) && w.Contains(Id(deleted), StringComparison.Ordinal));
        Assert.Contains(package.Warnings, w => w.Contains("S1/T1/QTY ← M1.OUT3", StringComparison.Ordinal) && w.Contains("a/b", StringComparison.Ordinal));
        Assert.Contains(package.Warnings, w => w.Contains("S1/T1/QTY ← M1.OUT4", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Граф_без_прочитаних_привязок_дає_порожній_перелік()
    {
        Assert.Empty(TemplatePackageMapper.Map(TemplatePackageMapperTests.Source(), Now, null).TemplateVersion.CalculationBindings!);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Предикат_туди_й_назад_дає_Id_нової_версії()
    {
        var paths = new Dictionary<int, string> { [11] = "S/T/A", [12] = "S/T/B" };
        var ids = new Dictionary<string, int> { ["S/T/A"] = 501, ["S/T/B"] = 502 };

        var package = TemplatePackageBindingMatch.ToPackage("{\"11\":\"x\",\"k\":1,\"12\":true}", id => paths.GetValueOrDefault(id), out _);
        Assert.Equal("{\"S/T/A\":\"x\",\"k\":1,\"S/T/B\":true}", package);

        var back = TemplatePackageBindingMatch.FromPackage(package!, c => ids.TryGetValue(TemplatePackageBindingMatch.Path(c), out var id) ? id : null, out _);
        Assert.Equal("{\"501\":\"x\",\"k\":1,\"502\":true}", back);

        // Без числових ключів — текст без змін; число в пакеті — Id чужої бази, не розв'язується.
        Assert.Equal("{ \"k\": 1 }", TemplatePackageBindingMatch.ToPackage("{ \"k\": 1 }", _ => null, out _));
        Assert.Null(TemplatePackageBindingMatch.FromPackage("{\"77\":1}", _ => 1, out var unresolved));
        Assert.Equal("77", unresolved);
        Assert.Null(TemplatePackageBindingMatch.FromPackage("{\"S/T/Z\":1}", _ => null, out unresolved));
        Assert.Equal("S/T/Z", unresolved);
    }

    // ── План ──────────────────────────────────────────────────────────────

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Валідні_привязки_без_блокерів_і_з_лічильниками()
    {
        var package = WithBindings(
            new(new("S1", "T1", "QTY"), "M1", "OUT1", true, "{\"S1/T1/STATUS\":\"ACT\"}"),
            new(new("S1", "T1", "QTY"), "M2", "GONE", false, "{}"));

        var report = TemplateImportPlanner.Plan(package, State(package), accept: null, Engine);

        Assert.True(report.Blockers.Count == 0, string.Join("; ", report.Blockers.Select(b => $"{b.Kind} {b.Location}")));
        Assert.Equal(2, report.Template.CalculationBindings);
        Assert.Equal(
            new[] { new TemplateImportBindingCountDto("M1", 1, 0), new TemplateImportBindingCountDto("M2", 1, 1) },
            report.Template.CalculationBindingsByMethodology);
        Assert.DoesNotContain(report.Warnings, w => w.Kind == "bindingsNotInPackage");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Кожне_порушення_блокер_з_місцем()
    {
        var package = WithBindings(
            new(new("S1", "T1", "NOPE"), "M1", "OUT1", true, "{}"),
            new(new("S1", "T1", "STATUS"), "M1", "OUT1", true, "{}"),
            new(new("S1", "T1", "QTY"), "M1", "OUT1", true, "[1]"),
            new(new("S1", "T1", "QTY"), "M1", "OUT2", false, ""),
            new(new("S1", "T1", "QTY"), "M1", "OUT3", false, "{\"123\":\"x\"}"),
            new(new("S1", "T1", "QTY"), "M1", "OUT4", false, "{\"S1/T1/NOPE\":\"x\"}"),
            new(new("S1", "T1", "QTY"), "M1", "OUT9", true, "{}"),
            new(new("S1", "T1", "QTY"), "M1", "OUT9", false, "{}"),
            new(new("S1", "T1", "QTY"), "M9", "OUT1", true, "{}"));

        var report = TemplateImportPlanner.Plan(package, State(package), accept: null, Engine);

        Assert.Equal("blocked", report.Outcome);
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingColumnMissing", Location: "S1/T1/NOPE ← M1.OUT1" });
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingOnManualColumn", Location: "S1/T1/STATUS ← M1.OUT1" });
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingMatchInvalid", Location: "S1/T1/QTY ← M1.OUT1" });
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingMatchInvalid", Location: "S1/T1/QTY ← M1.OUT2" });
        Assert.Contains(report.Blockers, b => b.Kind == "bindingMatchKeyUnresolved" && b.Params!["key"] == "123");
        Assert.Contains(report.Blockers, b => b.Kind == "bindingMatchKeyUnresolved" && b.Params!["key"] == "S1/T1/NOPE");
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingUnknownOutput", Location: "S1/T1/QTY ← M1.OUT9" });
        Assert.Contains(report.Blockers, b => b is { Kind: "bindingDuplicate", Location: "S1/T1/QTY ← M1.OUT9" });
        Assert.Contains(report.Blockers, b => b is { Kind: "missingMethodology", Location: "M9" });

        // Вимкнена прив'язка вихід не перевіряє (як ручний запис), а відсутня методологія — лише `missingMethodology`.
        Assert.DoesNotContain(report.Blockers, b => b.Kind == "bindingUnknownOutput" && b.Location.Contains("M9", StringComparison.Ordinal));
        Assert.All(report.Blockers.Where(b => b.Kind.StartsWith("binding", StringComparison.Ordinal)), b =>
        {
            Assert.StartsWith(TemplateImportMessages.IssuePrefix, b.MessageKey, StringComparison.Ordinal);
            Assert.Contains(b.MessageKey![TemplateImportMessages.IssuePrefix.Length..], TemplateImportMessages.IssueNames);
        });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Старий_пакет_без_поля_привязок_попередження_а_не_блокер()
    {
        var package = TemplateImportPlannerTests.Package();
        var old = package with { TemplateVersion = package.TemplateVersion with { CalculationBindings = null } };

        var report = TemplateImportPlanner.Plan(old, TemplateImportPlannerTests.SameState(old), accept: null, Engine);

        var warning = Assert.Single(report.Warnings, w => w.Kind == "bindingsNotInPackage");
        Assert.Equal("2", warning.Params!["count"]);
        Assert.Equal(0, report.Template.CalculationBindings);
        Assert.Equal("planned", report.Outcome);

        var noMethodologies = old with { Dependencies = old.Dependencies with { Methodologies = [] } };
        Assert.DoesNotContain(
            TemplateImportPlanner.Plan(noMethodologies, TemplateImportPlannerTests.SameState(noMethodologies), null, Engine).Warnings,
            w => w.Kind == "bindingsNotInPackage");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Хеш_плану_залежить_від_привязок_і_виходів_методологій()
    {
        var package = WithBindings(new TemplatePackageCalculationBindingDto(new("S1", "T1", "QTY"), "M1", "OUT1", true, "{}"));
        var state = State(package);
        var hash = TemplateImportPlanner.Plan(package, state, null, Engine).PlanHash;

        var inactive = package with
        {
            TemplateVersion = package.TemplateVersion with
            {
                CalculationBindings = [package.TemplateVersion.CalculationBindings![0] with { IsActive = false }],
            },
        };
        Assert.NotEqual(hash, TemplateImportPlanner.Plan(inactive, State(inactive), null, Engine).PlanHash);
        Assert.NotEqual(
            hash,
            TemplateImportPlanner.Plan(package, state with { MethodologyOutputs = [new("M1", ["OUT1", "OUT7"]), new("M2", ["OUT2"])] }, null, Engine).PlanHash);
        Assert.Equal(hash, TemplateImportPlanner.Plan(package, State(package), null, Engine).PlanHash);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Межа_кількості_привязок()
    {
        var binding = new TemplatePackageCalculationBindingDto(new("S1", "T1", "QTY"), "M1", "OUT1", true, "{}");
        var package = WithBindings([.. Enumerable.Repeat(binding, TemplatePackageLimits.MaxCalculationBindings + 1)]);

        var error = Assert.Throws<Ecr.Application.Errors.BusinessRuleException>(() => TemplatePackageLimits.Validate(package));
        Assert.Equal("calculationBindings", error.Details!["limit"]);
    }

    // ── Опора ─────────────────────────────────────────────────────────────

    /// <summary>Пакет плану з колонкою QTY як обчислюваною і заданими прив'язками.</summary>
    private static TemplatePackageDto WithBindings(params TemplatePackageCalculationBindingDto[] bindings)
    {
        var package = TemplateImportPlannerTests.Package();
        var sheet = package.TemplateVersion.Sheets.Single();
        return package with
        {
            TemplateVersion = package.TemplateVersion with
            {
                Sheets = [sheet with
                {
                    Tables = [.. sheet.Tables.Select(t => t with
                    {
                        Columns = [.. t.Columns.Select(c => c.Code == "QTY" ? c with { DataType = CellDataType.Calculated } : c)],
                    })],
                }],
                CalculationBindings = bindings,
            },
        };
    }

    private static TemplateImportState State(TemplatePackageDto package)
        => TemplateImportPlannerTests.SameState(package) with
        {
            MethodologyOutputs = [new("M1", ["OUT1", "OUT2"]), new("M2", ["OUT2"])],
        };

    private static int ColumnId(TemplatePackageSource source, string code)
        => source.Version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Single(c => c.Code == code).Id;

    private static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);

    private static TemplatePackageBindingSource Bind(
        TemplatePackageSource source, string column, string methodology, string output, string match, bool isActive = true)
    {
        var columnDef = source.Version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Single(c => c.Code == column);
        var binding = new CalculationBinding(columnDef.TableDefId, columnDef.Id, 1, output, "{}");
        binding.Update(match, isActive);
        return new TemplatePackageBindingSource(binding, methodology);
    }
}
