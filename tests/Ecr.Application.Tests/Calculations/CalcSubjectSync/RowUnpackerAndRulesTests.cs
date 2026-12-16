using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-4): загальне правило розпакування (шаблон колонок, роздільник, слоти з типами, ключові слоти,
/// відкидання без роздільника) і правила потоку (методологія — перше, що збіглося; фільтр — усі разом).
/// </summary>
public sealed class RowUnpackerAndRulesTests
{
    private static CalcSubjectStreamSettings Split(bool drop = true, string? keySlots = null)
        => new(1, "EventId", "Modified", null, null, null, null, CalcSubjectUnpackKind.SplitSlots, "Slot*", "|", drop, keySlots);

    private static readonly CalcSubjectSlotInfo[] Slots =
    [
        new(0, "Form", CalcSubjectValueTypes.Text),
        new(1, "Volume", CalcSubjectValueTypes.Number),
        new(2, "Day", CalcSubjectValueTypes.Date),
    ];

    private static ExternalTable Table(params object?[][] rows)
        => new(["EventId", "StartTime", "Slot1", "Slot2", "Other"], [.. rows.Select(r => (IReadOnlyList<object?>)r)], false);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Без_розпакування_рядок_як_є_ключ_за_колонками_ключа()
    {
        var stream = Split() with { UnpackKind = CalcSubjectUnpackKind.None };
        var result = RowUnpacker.Unpack(stream, ["EventId"], [], Table(["E1", null, "x", "y", 5]));

        var row = Assert.Single(result.Rows);
        Assert.Equal("E1", row.RowKey);
        Assert.Equal(5, row.Values.Count);
        Assert.Equal(0, result.DroppedSlots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Слоти_розкладаються_за_шаблоном_з_типами_а_без_роздільника_відкидаються()
    {
        var result = RowUnpacker.Unpack(Split(), ["EventId"], Slots, Table(["E1", null, "F-30|12.5|2026-03-04", "0", "keep"]));

        var row = Assert.Single(result.Rows);
        Assert.Equal(1, result.DroppedSlots);
        Assert.Equal("E1;Slot1", row.RowKey);
        var values = RowUnpacker.Lookup(row.Values);
        Assert.Equal("F-30", values["Form"]);
        Assert.Equal(12.5m, values["Volume"]);
        Assert.Equal(new DateTime(2026, 3, 4), values["Day"]);
        Assert.Equal("keep", values["Other"]);
        Assert.Equal("Slot1", values[RowUnpacker.SourceColumnName]);
        Assert.False(values.ContainsKey("Slot1"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Без_відкидання_значення_без_роздільника_стає_першим_слотом()
    {
        var result = RowUnpacker.Unpack(Split(drop: false), ["EventId"], Slots, Table(["E1", null, "0", null, null]));

        var row = Assert.Single(result.Rows);
        Assert.Equal("0", RowUnpacker.Lookup(row.Values)["Form"]);
        Assert.Equal(0, result.DroppedSlots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Ключові_слоти_замість_колонки_і_повтор_ключа_лишає_останній()
    {
        var result = RowUnpacker.Unpack(
            Split(keySlots: "Form"), ["EventId"], Slots, Table(["E1", null, "F-30|1|", "F-30|2|", null], ["E2", null, "F-31|3|", null, null]));

        Assert.Equal(["E1;F-30", "E2;F-31"], result.Rows.Select(r => r.RowKey));
        Assert.Equal(1, result.DuplicateKeys);
        Assert.Equal(2m, RowUnpacker.Lookup(result.Rows[0].Values)["Volume"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Шаблон_колонок_маска_або_перелік_без_регістру()
    {
        var mask = RowUnpacker.Pattern("Slot*");
        var list = RowUnpacker.Pattern("A1; b2");

        Assert.True(mask("slot17"));
        Assert.False(mask("XSlot"));
        Assert.True(list("B2"));
        Assert.False(list("A"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Методологія_рядка_перше_правило_що_збіглося()
    {
        var rules = new[]
        {
            new CalcSubjectRuleInfo(1, "Form", CalcSubjectRuleOp.StartsWith, "F-30", 11),
            new CalcSubjectRuleInfo(2, "Form", CalcSubjectRuleOp.Contains, "30", 22),
            new CalcSubjectRuleInfo(3, "Kind", CalcSubjectRuleOp.IsEmpty, null, 33),
        };

        Assert.Equal(11, RuleMatcher.MethodologyFor(rules, Values(("Form", "f-301")), 99));
        Assert.Equal(22, RuleMatcher.MethodologyFor(rules, Values(("Form", "X30")), 99));
        Assert.Equal(33, RuleMatcher.MethodologyFor(rules, Values(("Form", "Q"), ("Kind", " ")), 99));
        Assert.Null(RuleMatcher.MethodologyFor(rules, Values(("Form", "Q"), ("Kind", "K")), 99));
        Assert.Equal(99, RuleMatcher.MethodologyFor([], Values(), 99));
        Assert.Equal(99, RuleMatcher.MethodologyFor([new CalcSubjectRuleInfo(1, "Form", CalcSubjectRuleOp.Any, null)], Values(), 99));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Методології_потоку_це_образ_MethodologyFor_а_суб_єкт_із_запитом_рахує_лише_свою()
    {
        // ✎ fx-script-check-external-streams: CanRun — те, що дає прогін; ним перевірка скрипта розв'язує `rows from <потік>`.
        var rules = new[]
        {
            new CalcSubjectRuleInfo(1, "Form", CalcSubjectRuleOp.StartsWith, "F-30", 11),
            new CalcSubjectRuleInfo(2, "Kind", CalcSubjectRuleOp.Any, null),
        };
        var rows = new[] { Values(("Form", "F-301")), Values(("Form", "Q")) };

        foreach (var candidate in new[] { 11, 99, 22 })
        {
            var reachable = rows.Any(r => RuleMatcher.MethodologyFor(rules, r, 99) == candidate);
            Assert.Equal(reachable, RuleMatcher.CanRun(rules, 99, isStream: true, candidate));
        }

        Assert.True(RuleMatcher.CanRun([], 99, isStream: true, 99));
        Assert.False(RuleMatcher.CanRun([], null, isStream: true, 99));
        Assert.True(RuleMatcher.CanRun(rules, 99, isStream: false, 99));
        Assert.False(RuleMatcher.CanRun(rules, 99, isStream: false, 11));
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1273): прогін (RunMethodologyFor по рядку) і перевірка скрипта (CanRun / RunMethodologies) — одне
    /// правило: множина методологій, які прогін справді дає рядкам, дорівнює образу, яким перевірка розв'язує `rows from`.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(true, 99)]
    [InlineData(true, null)]
    [InlineData(false, 99)]
    [InlineData(false, null)]
    public void Прогін_і_перевірка_скрипта_дають_ту_саму_множину_методологій(bool isStream, int? subjectMethodology)
    {
        var rules = new[]
        {
            new CalcSubjectRuleInfo(1, "Form", CalcSubjectRuleOp.StartsWith, "F-30", 11),
            new CalcSubjectRuleInfo(2, "Kind", CalcSubjectRuleOp.Equals, "K", null),
            new CalcSubjectRuleInfo(3, "Other", CalcSubjectRuleOp.Any, null, 33),
        };
        var rows = new[] { Values(("Form", "F-301")), Values(("Kind", "k")), Values() };
        foreach (var ruleSet in new[] { rules, [] })
        {
            var produced = rows
                .Select(r => RuleMatcher.RunMethodologyFor(ruleSet, r, subjectMethodology, isStream))
                .OfType<int>()
                .ToHashSet();

            Assert.Equal(produced.Order(), RuleMatcher.RunMethodologies(ruleSet, subjectMethodology, isStream).Order());
            foreach (var candidate in new[] { 11, 33, 99, 7 })
            {
                Assert.Equal(produced.Contains(candidate), RuleMatcher.CanRun(ruleSet, subjectMethodology, isStream, candidate));
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Рівність_числа_інваріантно_і_фільтр_усі_правила_разом()
    {
        Assert.True(RuleMatcher.Matches(CalcSubjectRuleOp.Equals, "12.5", 12.5m));
        Assert.False(RuleMatcher.Matches(CalcSubjectRuleOp.Equals, "12,5", 12.5m));
        Assert.True(RuleMatcher.PassesAll([], Values()));
        Assert.False(RuleMatcher.PassesAll(
            [new CalcSubjectRuleInfo(0, "A", CalcSubjectRuleOp.Any, null), new CalcSubjectRuleInfo(1, "B", CalcSubjectRuleOp.Equals, "x")],
            Values(("B", "y"))));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Значення_рядка_туди_й_назад_дата_лишається_датою_хеш_стабільний()
    {
        var values = new List<KeyValuePair<string, object?>>
        {
            new("Id", "E1"), new("V", 1.25m), new("N", 3), new("T", new DateTime(2026, 3, 4, 5, 6, 7, 890)), new("Z", null),
        };

        var json = CalcSubjectValues.ToJson(values);
        var back = RowUnpacker.Lookup(CalcSubjectValues.FromJson(json));

        Assert.Equal("E1", back["Id"]);
        Assert.Equal(1.25m, back["V"]);
        Assert.Equal(3m, back["N"]);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, 890), back["T"]);
        Assert.Null(back["Z"]);
        Assert.Equal(CalcSubjectValues.Hash(json), CalcSubjectValues.Hash(CalcSubjectValues.ToJson(values)));
        Assert.Equal(64, CalcSubjectValues.Hash(json).Length);
    }

    private static Dictionary<string, object?> Values(params (string Name, object? Value)[] values)
        => RowUnpacker.Lookup(values.Select(v => new KeyValuePair<string, object?>(v.Name, v.Value)));
}
