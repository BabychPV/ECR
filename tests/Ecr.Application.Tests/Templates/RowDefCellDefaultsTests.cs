// tests/Ecr.Application.Tests/Templates/RowDefCellDefaultsTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// ✎ B175: дефолти комірок рядка в <see cref="SaveRowDefHandler"/> (запис, «не чіпати» при <c>null</c>, перевірки
/// <c>ECR-TMPL-0422</c>).
/// </summary>
/// <remarks>
/// Мутації: прибрати перевірку «колонка є» — червоніє «невідома колонка»; прибрати IsComputed/Unit — «обчислювана» і
/// «Unit»; прибрати пошук коду в довіднику — «невідомий код»; прибрати розбір значення — «непридатне значення».
/// </remarks>
public sealed class RowDefCellDefaultsTests
{
    private const int Registry = 900;
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly ITemplateVersionStore _store = Substitute.For<ITemplateVersionStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    private readonly TemplateBuilder _builder = new() { TemplateVersionId = 1 };
    private readonly TemplateVersion _draft = new(templateId: 1, version: "1.0.0.0", createdByUserId: 7, utcNow: Now);
    private readonly TableDef _table;
    private readonly ColumnDef _qty;

    public RowDefCellDefaultsTests()
    {
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        var sheet = _builder.Sheet("Land");
        _table = _builder.Table(sheet, "T7b", rowMode: TableRowMode.Fixed);
        var status = _builder.Column(_table, "Land_Status", CellDataType.Lookup);
        status.SetLookup(Registry);
        _qty = _builder.Column(_table, "Qty");
        _builder.Column(_table, "Qty_M01", isMonthColumn: true);
        _builder.Column(_table, "Out", CellDataType.Formula);
        _builder.Column(_table, "Uom", CellDataType.Unit);
        _draft.AddSheet(sheet);

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission("Template.Edit").Build());
        _store.GetWithStructureAsync(1, Arg.Any<CancellationToken>()).Returns(_draft);
        _store.HasDocumentsAsync(1, Arg.Any<CancellationToken>()).Returns(false);

        _registries.FindEntriesByCodesAsync(Registry, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<RegistryEntry>)
            [
                .. new[] { ("RUNNING", 77L) }
                    .Where(e => call.ArgAt<IReadOnlyCollection<string>>(1).Contains(e.Item1))
                    .Select(e => RegistryEntry.ForSnapshot(
                        e.Item2, Registry, EcrCode.Create(e.Item1),
                        new LocalizedText(new Dictionary<string, string> { ["en"] = e.Item1 }), 1)),
            ]);
    }

    private SaveRowDefHandler Save()
        => new(
            _store, new ChangeClassifier(), Substitute.For<IMetadataCache>(), Substitute.For<IAuditWriter>(), _uow,
            _clock, _access, _user, styles: null, registries: _registries);

    private static SaveRowDefCommand Command(IReadOnlyDictionary<string, string>? defaults)
        => new(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Unit 1" }, null, RowKind.Item,
            null, false, CellDefaults: defaults);

    private static Dictionary<string, string> D(params (string Code, string Value)[] pairs)
        => pairs.ToDictionary(p => p.Code, p => p.Value, StringComparer.Ordinal);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "B175")]
    public async Task Дефолти_зберігаються_null_не_чіпає_а_порожня_мапа_прибирає()
    {
        var saved = await Save().HandleAsync(
            1, _table.Id, "R1", Command(D(("Land_Status", "RUNNING"), ("Qty", "1,5"), ("Qty_M01", ""))), CancellationToken.None);

        Assert.Equal("RUNNING", saved.CellDefaults!["Land_Status"]);
        Assert.Equal("", saved.CellDefaults["Qty_M01"]);

        var kept = await Save().HandleAsync(1, _table.Id, "R1", Command(null), CancellationToken.None);
        Assert.Equal(3, kept.CellDefaults!.Count);

        var cleared = await Save().HandleAsync(1, _table.Id, "R1", Command(D()), CancellationToken.None);
        Assert.Null(cleared.CellDefaults);
        Assert.Null(Assert.Single(_table.Rows).CellDefaultsJson);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "B175")]
    [InlineData("Nope", "x", "err.ECR-TMPL-0422.rowDefaultUnknownColumn")]
    [InlineData("Out", "1", "err.ECR-TMPL-0422.rowDefaultColumnNotInput")]
    [InlineData("Uom", "1", "err.ECR-TMPL-0422.rowDefaultColumnNotInput")]
    [InlineData("Land_Status", "REMOVED", "err.ECR-TMPL-0422.rowDefaultLookupCodeUnknown")]
    [InlineData("Qty", "abc", "err.ECR-TMPL-0422.rowDefaultValueInvalid")]
    public async Task Непридатний_дефолт_рядка_відхиляється_окремим_messageKey(string column, string value, string messageKey)
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Save().HandleAsync(1, _table.Id, "R1", Command(D((column, value))), CancellationToken.None));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal(messageKey, error.Details!["messageKey"]);
        Assert.Equal(column, error.Details["columnCode"]);
        Assert.Empty(_table.Rows);   // нічого не записано
    }

    /// <summary>✎ no-hardcode-templates PR2b: назва для розрахунків і запасні імена — як дефолти: null не чіпає.</summary>
    /// <remarks>Мутація: прибрати <c>ApplyExport</c> з оновлення — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Назва_для_розрахунків_і_запасні_імена_зберігаються_null_не_чіпає_ключ_дає_null()
    {
        var aliases = new Dictionary<string, int>(StringComparer.Ordinal) { ["C6_C10_mass"] = 1 };
        var saved = await Save().HandleAsync(
            1, _table.Id, "R1", Command(null) with { ExportName = "Density20", ExportAliases = aliases }, CancellationToken.None);
        Assert.Equal("Density20", saved.ExportName);
        Assert.Equal(1, saved.ExportAliases!["C6_C10_mass"]);

        var kept = await Save().HandleAsync(1, _table.Id, "R1", Command(null), CancellationToken.None);
        Assert.Equal("Density20", kept.ExportName);
        Assert.NotNull(kept.ExportAliases);

        var renamed = await Save().HandleAsync(
            1, _table.Id, "R1", Command(null) with { ExportName = "R1", ExportAliases = new Dictionary<string, int>() },
            CancellationToken.None);
        Assert.Null(renamed.ExportName);
        Assert.Null(renamed.ExportAliases);

        var hidden = await Save().HandleAsync(1, _table.Id, "R1", Command(null) with { ExportName = "" }, CancellationToken.None);
        Assert.Equal("", hidden.ExportName);
    }

    /// <summary>
    /// ✎ L-огляд #1208: задовга назва для розрахунків і порожнє запасне ім'я — 422 ECR-TMPL-0422 з ключем каталогу (не 500 від
    /// винятку домену), нічого не записано.
    /// </summary>
    /// <remarks>Мутація: прибрати <c>RowExportRules.Validate</c> з обробника — червоне.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "no-hardcode-templates")]
    [InlineData(true, "err.ECR-TMPL-0422.exportNameTooLong")]
    [InlineData(false, "err.ECR-TMPL-0422.exportAliasBlank")]
    public async Task Задовга_назва_чи_порожнє_запасне_ім_я_відхиляються_422(bool longName, string messageKey)
    {
        var command = longName
            ? Command(null) with { ExportName = new string('x', RowExportRules.MaxExportNameLength + 1) }
            : Command(null) with { ExportAliases = new Dictionary<string, int>(StringComparer.Ordinal) { [" "] = 1 } };

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Save().HandleAsync(1, _table.Id, "R1", command, CancellationToken.None));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal(messageKey, error.Details!["messageKey"]);
        Assert.Equal("R1", error.Details["rowKey"]);
        Assert.Empty(_table.Rows);
    }

    /// <summary>integ-source-doc-reader-generic: a too long formula target is 422 with a catalogue key, not a 500.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Too_long_calculation_target_is_rejected_422()
    {
        var longest = new string('x', RowDef.MaxCalculationTargetLength);
        await Save().HandleAsync(1, _table.Id, "R1", Command(null) with { CalculationTarget = $" {longest} " }, CancellationToken.None);
        Assert.Equal(longest, _table.Rows.Single().CalculationTarget); // the limit is on the trimmed name

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Save().HandleAsync(
            1, _table.Id, "R2", Command(null) with { CalculationTarget = longest + "x" }, CancellationToken.None));

        Assert.Equal("ECR-TMPL-0422", error.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0422.calculationTargetTooLong", error.Details!["messageKey"]);
        Assert.Equal("R2", error.Details["rowKey"]);
        Assert.Single(_table.Rows);
    }
}
