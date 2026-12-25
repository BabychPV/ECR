using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>ФВ-2.6/2.7: серверне збереження правил умовного форматування версії.</summary>
public sealed class ConditionalFormatHandlersTests
{
    private static readonly DateTime Now = new(2026, 9, 30, 9, 0, 0, DateTimeKind.Utc);

    private readonly IConditionalFormatStore _rules = Substitute.For<IConditionalFormatStore>();
    private readonly ITemplateVersionStore _store = Substitute.For<ITemplateVersionStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly TemplateBuilder _builder = new() { TemplateVersionId = 1 };
    private readonly TemplateVersion _draft = new(templateId: 1, version: "1.0.0.0", createdByUserId: 7, utcNow: Now);
    private IReadOnlyList<ConditionalFormatRule>? _saved;

    /// <summary><c>ETag</c> порожнього набору — з нього починається правка версії без правил.</summary>
    private static readonly string Current = $"\"{ConditionalFormatsVersion.Of([])}\"";

    public ConditionalFormatHandlersTests()
    {
        var sheet = _builder.Sheet("Water");
        var table = _builder.Table(sheet, "Main");
        _builder.Column(table, "VOL");
        _draft.AddSheet(sheet);

        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.Edit").Permission("Template.View").Build());
        _store.GetWithStructureAsync(1, Arg.Any<CancellationToken>()).Returns(_draft);
        _store.LockVersionForUpdateAsync(1, Arg.Any<CancellationToken>())
            .Returns(_ => _draft.Status);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _rules.GetAsync(1, Arg.Any<CancellationToken>()).Returns([]);
        _rules.ReplaceAsync(1, Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _saved = call.ArgAt<IReadOnlyList<ConditionalFormatRule>>(1);
                return Task.CompletedTask;
            });
    }

    private SaveConditionalFormatsHandler Save() => new(_rules, _store, _uow, _access, _user, Clock());

    private static IClock Clock()
    {
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        return clock;
    }

    private static ConditionalFormatRuleDto Rule(
        string op = "gt", string? value = "10", string? valueTo = null, string column = "VOL",
        string? bg = "#ff0000")
        => new(column, op, value, valueTo, bg, null, false);

    [Fact]
    [Trait("Requirement", "ФВ-2.7")]
    public async Task Набір_замінюється_а_порядок_у_колонці_береться_з_порядку_запиту()
    {
        var result = await Save().HandleAsync(
            1, [Rule("gt", "10"), Rule("between", "1", "5", bg: null), Rule("empty", null)], Current, CancellationToken.None);

        Assert.Equal(3, result.Count);
        Assert.Equal([1, 2, 3], _saved!.Select(r => r.Ordinal));
        Assert.Equal("between", _saved![1].Operator);
        Assert.Null(_saved[2].Value);
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Порожній_список_прибирає_усі_правила()
    {
        var result = await Save().HandleAsync(1, [], Current, CancellationToken.None);

        Assert.Empty(result);
        Assert.Empty(_saved!);
    }

    [Theory]
    [InlineData("bogus", "10", null, "#ff0000", "condFormatOperator")]
    [InlineData("gt", "abc", null, "#ff0000", "condFormatOperand")]
    [InlineData("gt", null, null, "#ff0000", "condFormatOperand")]
    [InlineData("between", "1", null, "#ff0000", "condFormatOperand")]
    [InlineData("gt", "10", null, "red", "condFormatColor")]
    public async Task Невалідне_правило_відхиляється_з_ключем_каталогу(
        string op, string? value, string? valueTo, string? bg, string key)
    {
        var ex = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, [Rule(op, value, valueTo, bg: bg)], Current, CancellationToken.None));

        Assert.Equal("ECR-CFG-0422", ex.ErrorCode);
        Assert.Equal("err.ECR-CFG-0422." + key, ex.Details!["messageKey"]);
        await _rules.DidNotReceive().ReplaceAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("bogus", null, null)]
    [InlineData("gt", "Main", "R9")]
    public async Task A_refused_rule_names_its_column_in_the_language_of_the_name(string op, string? table, string? row)
    {
        AddColumn(_draft.Sheets.Single().Tables.Single(), "FLOW", "Flow", "Расход");

        var ex = await Refused(Rule(op, column: "FLOW") with { Scope = row is null ? null : "row", TableCode = table, RowKeys = row is null ? null : [row] });

        var name = Assert.IsType<LocalizedText>(ex.Details!["columnName"]);
        Assert.Equal(("Flow (FLOW)", "Расход (FLOW)"), (name.Get("en"), name.Get("ru")));
        Assert.Equal("FLOW", ex.Details["columnCode"]);
    }

    /// <summary>A rule applies to every column with the code: when they have different names, the code is the only common one.</summary>
    [Fact]
    public async Task A_column_named_differently_in_two_tables_stays_with_its_code()
    {
        var sheet = _draft.Sheets.Single();
        AddColumn(sheet.Tables.Single(), "FLOW", "Flow", "Расход");
        AddColumn(_builder.Table(sheet, "Second"), "FLOW", "Flow of gas", "Расход газа");

        var ex = await Refused(Rule("bogus", column: "FLOW"));

        Assert.Empty(Assert.IsType<LocalizedText>(ex.Details!["columnName"]).Values);
    }

    private Task<DomainException> Refused(ConditionalFormatRuleDto rule)
        => Assert.ThrowsAsync<DomainException>(() => Save().HandleAsync(1, [rule], Current, CancellationToken.None));

    private static void AddColumn(TableDef table, string code, string en, string ru)
        => table.AddColumn(new ColumnDef(
            table.Id, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = en, ["ru"] = ru }),
            table.Columns.Count + 1, CellDataType.Decimal));

    [Fact]
    public async Task Невідома_колонка_відхиляється()
    {
        var ex = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, [Rule(column: "NOPE")], Current, CancellationToken.None));

        Assert.Equal("err.ECR-CFG-0422.condFormatColumn", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Scenario", "Н-Е2")]
    public async Task Номер_правила_в_помилці_колонки_рахується_в_межах_колонки_як_і_в_решті_ключів()
    {
        var column = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, [Rule(), Rule(), Rule(column: "NOPE")], Current, CancellationToken.None));
        var operand = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, [Rule(column: "VOL"), Rule("gt", "abc")], Current, CancellationToken.None));

        Assert.Equal("err.ECR-CFG-0422.condFormatColumn", column.Details!["messageKey"]);
        Assert.Equal(1, column.Details!["index"]);
        Assert.Equal("NOPE", column.Details!["columnCode"]);
        Assert.Equal("err.ECR-CFG-0422.condFormatOperand", operand.Details!["messageKey"]);
        Assert.Equal(2, operand.Details!["index"]);
    }

    [Fact]
    [Trait("Finding", "L9-22")]
    public async Task Правила_видаленої_колонки_відкидаються_а_не_блокують_збереження_набору()
    {
        var table = _draft.Sheets.Single().Tables.Single();
        _builder.Column(table, "OLD").SoftDelete(7, Now);

        var result = await Save().HandleAsync(
            1, [Rule(), Rule(column: "OLD"), Rule("lt", "0")], Current, CancellationToken.None);

        Assert.Equal(["VOL", "VOL"], result.Select(r => r.ColumnCode));
        Assert.Equal([("VOL", 1), ("VOL", 2)], _saved!.Select(r => (r.ColumnCode, r.Ordinal)));
    }

    [Fact]
    public async Task Занадто_великий_набір_відхиляється()
    {
        var many = Enumerable.Range(0, SaveConditionalFormatsHandler.MaxRules + 1).Select(_ => Rule()).ToList();

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, many, Current, CancellationToken.None));

        Assert.Equal("err.ECR-CFG-0422.condFormatLimit", ex.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", "ФВ-7.1")]
    public async Task Заморожена_версія_правил_не_приймає()
    {
        _draft.Publish(1, Now);

        var ex = await Assert.ThrowsAsync<DomainException>(
            () => Save().HandleAsync(1, [Rule()], Current, CancellationToken.None));

        Assert.Equal("ECR-TMPL-0409", ex.ErrorCode);
        await _rules.DidNotReceive().ReplaceAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Без_права_Template_Edit_запис_відхиляється()
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.View").Build());

        await Assert.ThrowsAnyAsync<Exception>(() => Save().HandleAsync(1, [Rule()], Current, CancellationToken.None));
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Читання_повертає_збережені_правила()
    {
        _rules.GetAsync(1, Arg.Any<CancellationToken>()).Returns(
            [new ConditionalFormatRule(1, "VOL", 1, "ge", "5", null, "#00ff00", null, true)]);

        var list = await new GetConditionalFormatsHandler(_rules, _store, _access, _user)
            .HandleAsync(1, CancellationToken.None);

        var single = Assert.Single(list);
        Assert.Equal(("VOL", "ge", "5", true), (single.ColumnCode, single.Operator, single.Value, single.IsBold));
    }

    [Fact]
    [Trait("Requirement", "ФВ-2.7")]
    public async Task Без_If_Match_набір_не_замінюється()
    {
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Save().HandleAsync(1, [Rule()], null, CancellationToken.None));

        Assert.Equal("ECR-REQ-0422", ex.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.condFormatIfMatch", ex.Details!["messageKey"]);
        await _rules.DidNotReceive().ReplaceAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "ФВ-2.7")]
    public async Task Застаріла_версія_набору_дає_конфлікт_з_актуальною_версією()
    {
        // Хтось зберіг правило після того, як ця правка прочитала порожній набір.
        var theirs = new ConditionalFormatRule(1, "VOL", 1, "lt", "0", null, "#0000ff", null, false);
        _rules.GetAsync(1, Arg.Any<CancellationToken>()).Returns([theirs]);

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Save().HandleAsync(1, [Rule()], Current, CancellationToken.None));

        Assert.Equal("ECR-TMPL-0409", ex.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0409.condFormatChanged", ex.Details!["messageKey"]);
        Assert.Equal(
            ConditionalFormatsVersion.Of([new ConditionalFormatRuleDto("VOL", "lt", "0", null, "#0000ff", null, false)]),
            ex.Details["version"]);
        await _rules.DidNotReceive().ReplaceAsync(
            Arg.Any<int>(), Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Requirement", "ФВ-2.7")]
    public async Task Версія_звіряється_під_блокуванням_версії_шаблону()
    {
        var theirs = new ConditionalFormatRule(1, "VOL", 1, "lt", "0", null, "#0000ff", null, false);
        var read = ConditionalFormatsVersion.Of([ConditionalFormatMapperFor(theirs)]);
        _rules.GetAsync(1, Arg.Any<CancellationToken>()).Returns([theirs]);

        // ⚠ Слабкий `ETag` і регістр hex — та сама версія (`NormalizeETag`).
        await Save().HandleAsync(1, [Rule()], $"W/\"{read.ToLowerInvariant()}\"", CancellationToken.None);

        // ⚠ `Arg.Any<int>()`: блокується `version.Id` сутності, а в фікстурі вона не збережена (Id = 0).
        Received.InOrder(() =>
        {
            _store.LockVersionForUpdateAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
            _rules.GetAsync(1, Arg.Any<CancellationToken>());
            _rules.ReplaceAsync(1, Arg.Any<IReadOnlyList<ConditionalFormatRule>>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void Версія_залежить_від_порядку_в_колонці_але_не_між_колонками()
    {
        var a1 = new ConditionalFormatRuleDto("A", "gt", "1", null, "#ff0000", null, false);
        var a2 = new ConditionalFormatRuleDto("A", "lt", "0", null, "#0000ff", null, false);
        var b1 = new ConditionalFormatRuleDto("B", "empty", null, null, null, null, true);

        // Між колонками — той самий набір: GET сортує за колонкою, PUT повертає як у запиті.
        Assert.Equal(ConditionalFormatsVersion.Of([a1, b1, a2]), ConditionalFormatsVersion.Of([b1, a1, a2]));

        // Усередині колонки порядок — пріоритет правил, тобто інший набір.
        Assert.NotEqual(ConditionalFormatsVersion.Of([a1, a2]), ConditionalFormatsVersion.Of([a2, a1]));

        // Кожне поле правила — частина версії.
        Assert.NotEqual(ConditionalFormatsVersion.Of([a1]), ConditionalFormatsVersion.Of([a1 with { IsBold = true }]));
        Assert.NotEqual(ConditionalFormatsVersion.Of([a1]), ConditionalFormatsVersion.Of([a1 with { ForegroundHex = "#000000" }]));
        Assert.NotEqual(ConditionalFormatsVersion.Of([a1]), ConditionalFormatsVersion.Of([a1 with { ValueTo = "5" }]));
    }

    private static ConditionalFormatRuleDto ConditionalFormatMapperFor(ConditionalFormatRule r)
        => new(r.ColumnCode, r.Operator, r.Value, r.ValueTo, r.BackgroundHex, r.ForegroundHex, r.IsBold);
}
