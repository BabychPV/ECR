using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Scripting;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>
/// Перевірки скрипта, яким потрібна база (MS T3.1): одиниці, речовини, таблиці, колонки, записи довідників,
/// читання результатів інших методологій, цикл між методологіями, одиниці виразів.
/// </summary>
public sealed class ScriptEnvironmentCheckerTests
{
    private static async Task<ScriptEnvironment> CheckAsync(
        string text, ScriptEnvironmentChecker checker, int methodologyId = 1, bool isLibrary = false)
    {
        var compilation = ScriptTestKit.Compile(text, isLibrary);
        Assert.NotNull(compilation.Script);
        Assert.Empty(compilation.Diagnostics);
        return await checker.CheckAsync(compilation.Script, text, methodologyId, CancellationToken.None);
    }

    private static string[] Codes(ScriptEnvironment environment) => [.. environment.Diagnostics.Select(d => d.Code)];

    private static ScriptEnvironmentChecker Checker(params LiveTable[] tables)
        => ScriptTestKit.Checker(ScriptTestKit.Store(tables));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Чистий_скрипт_без_зауважень_віддає_розв_язані_таблиці()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "Status")]);

        var environment = await CheckAsync(
            "rows from T1 where row.Status == \"A\";\nvar h = row.Hours;\noutput OUT_A : t = h;",
            Checker(table));

        Assert.Empty(environment.Diagnostics);
        Assert.Equal(table.TableDefId, Assert.Single(environment.RowTables).TableDefId);
    }

    /// <summary>F333: every place of the script that reads the document header, once each, with the way round.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F333")]
    public async Task A_script_that_reads_the_document_header_is_refused_with_the_way_round()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync(
            "rows from T1;\nfunction f(a) = a * header.Factor;\nvar h = row.Hours > 0 ? header.Region : 0;\noutput OUT_A : t = f(h);",
            Checker(table));

        Assert.Equal(
            [(ScriptEnvironmentCodes.HeaderNotAvailable, 2, "Factor"), (ScriptEnvironmentCodes.HeaderNotAvailable, 3, "Region")],
            environment.Diagnostics.Select(d => (d.Code, d.Line, d.Params["field"])));
        Assert.Contains("a column to the template with the formula HDR.Factor", environment.Diagnostics[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Невідома_одиниця_дає_unknownUnit_з_позицією()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync("rows from T1;\noutput OUT_A : no_such_unit = 1;", Checker(table));

        var diagnostic = Assert.Single(environment.Diagnostics, d => d.Code == ScriptDiagnosticCodes.UnknownUnit);
        Assert.Equal(2, diagnostic.Line);
        Assert.Equal("no_such_unit", diagnostic.Params["unit"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Невідома_і_неоднозначна_таблиці()
    {
        var a = ScriptTestKit.Table("DUP", [ScriptTestKit.Column(1, "X")], tableId: 1, template: "TA", templateId: 1);
        var b = ScriptTestKit.Table("DUP", [ScriptTestKit.Column(2, "X")], tableId: 2, template: "TB", templateId: 2);

        var unknown = await CheckAsync("rows from MISSING;\noutput O : t = 1;", Checker(a, b));
        Assert.Equal([ScriptDiagnosticCodes.UnknownTable], Codes(unknown));

        var ambiguous = await CheckAsync("rows from DUP;\noutput O : t = 1;", Checker(a, b));
        Assert.Equal([ScriptDiagnosticCodes.AmbiguousTable], Codes(ambiguous));
        Assert.Equal("TA, TB", ambiguous.Diagnostics[0].Params["templates"]);

        // З кодом шаблону таблиця однозначна.
        var qualified = await CheckAsync("rows from TB.DUP;\noutput O : t = 1;", Checker(a, b));
        Assert.Empty(qualified.Diagnostics);
        Assert.Equal(2, Assert.Single(qualified.RowTables).TableDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Невідома_колонка_в_where_і_в_обовязковому_полі_але_не_в_необовязковому_і_не_в_похідному()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync(
            """
            rows from T1 where row.NoSuchColumn == "A";
            var a = row.Hours;
            var b = row.Missing;
            var c = row.OptionalMissing?;
            var d = row.Total;
            output O : t = a;
            """,
            Checker(table));

        Assert.Equal(
            [ScriptDiagnosticCodes.UnknownColumn, ScriptDiagnosticCodes.UnknownColumn],
            Codes(environment));
        Assert.Equal(["NoSuchColumn", "Missing"], environment.Diagnostics.Select(d => d.Params["column"]));
        Assert.Equal(1, environment.Diagnostics[0].Line);
        Assert.Equal(3, environment.Diagnostics[1].Line);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Місячні_входи_розв_язуються_за_псевдонімом_або_колонкою_X_Mmm()
    {
        var table = ScriptTestKit.Table(
            "T1",
            [
                ScriptTestKit.Column(1, "Base"),
                ScriptTestKit.Column(2, "Fuel_M01", month: 1),
                ScriptTestKit.Column(3, "Fuel_M02", month: 2),
            ],
            aliases: "Hours");

        var good = await CheckAsync(
            "rows from T1;\nvar a = row.Hours[period.Month];\nvar b = row.Fuel[period.Month];\noutput O : t = a + b;",
            Checker(table));
        Assert.Empty(good.Diagnostics);

        var bad = await CheckAsync(
            "rows from T1;\nvar a = row.Nothing[period.Month];\noutput O : t = a;",
            Checker(table));
        Assert.Equal([ScriptDiagnosticCodes.UnknownColumn], Codes(bad));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Колонки_таблиці_за_псевдонімом_перевіряються_у_своїй_таблиці()
    {
        var rows = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Unit")], tableId: 1);
        var other = ScriptTestKit.Table("T2", [ScriptTestKit.Column(2, "Amount"), ScriptTestKit.Column(3, "Land_Unit")], tableId: 2);

        var good = await CheckAsync(
            "rows from T1;\ntable Src = T2;\nvar s = Sum(Src.Amount where Src.Land_Unit == row.Unit);\noutput O : t = s;",
            Checker(rows, other));
        Assert.Empty(good.Diagnostics);

        var bad = await CheckAsync(
            "rows from T1;\ntable Src = T2;\nvar s = Sum(Src.NoColumn);\noutput O : t = s;",
            Checker(rows, other));
        var diagnostic = Assert.Single(bad.Diagnostics);
        Assert.Equal(ScriptDiagnosticCodes.UnknownColumn, diagnostic.Code);
        Assert.Equal("NoColumn", diagnostic.Params["column"]);

        var missingTable = await CheckAsync(
            "rows from T1;\ntable Src = NOPE;\nvar s = Sum(Src.Amount);\noutput O : t = s;",
            Checker(rows));
        Assert.Contains(ScriptDiagnosticCodes.UnknownTable, Codes(missingTable));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Невідомі_речовина_і_запис_довідника()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "Fuel")]);
        var store = ScriptTestKit.Store(table);
        store.FindSubstanceCandidatesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SubstanceCandidate>>([new SubstanceCandidate("301", 5, "E301", "SUBST", false)]));

        var registries = Substitute.For<IRegistryStore>();
        var definition = ScriptTestKit.WithId(
            new RegistryDef(Domain.ValueObjects.EcrCode.Create("REG_A"), new Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "a" }), false), 7);
        registries.FindDefinitionAsync("REG_A", Arg.Any<CancellationToken>()).Returns(definition);
        registries.FindDefinitionAsync("REG_NONE", Arg.Any<CancellationToken>()).Returns(Task.FromResult<RegistryDef?>(null));
        registries.FindEntryByCodeAsync(7, "GOOD", Arg.Any<CancellationToken>())
            .Returns(new Domain.Entities.Dictionaries.RegistryEntry(7, Domain.ValueObjects.EcrCode.Create("GOOD"), definition.NameL10n));
        registries.FindEntryByCodeAsync(7, "BAD", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Domain.Entities.Dictionaries.RegistryEntry?>(null));

        var checker = ScriptTestKit.Checker(store, registries: registries);
        var environment = await CheckAsync(
            """
            rows from T1 where row.Fuel == entry("REG_A", "GOOD") || row.Fuel == entry("REG_A", "BAD") || row.Fuel == entry("REG_NONE", "X");
            foreach substance S in ("301", "999") {
                output O per S : t = 1;
            }
            """,
            checker);

        Assert.Equal(
            [ScriptDiagnosticCodes.UnknownRegistryEntry, ScriptDiagnosticCodes.UnknownRegistryEntry, ScriptDiagnosticCodes.UnknownSubstance],
            Codes(environment).OrderBy(c => c == ScriptDiagnosticCodes.UnknownSubstance ? 1 : 0).ToArray());
        var substance = Assert.Single(environment.Diagnostics, d => d.Code == ScriptDiagnosticCodes.UnknownSubstance);
        Assert.Equal("999", substance.Params["code"]);
        Assert.Equal(2, substance.Line);
    }

    /// <summary>F446: what a script names and the system does not have is refused, whatever its code; what was created is not.</summary>
    [Theory]
    [InlineData("REGCOUNT(\"{0}\", true)", ScriptDiagnosticCodes.UnknownRegistry, "registry")]
    [InlineData("REGSUM('{0}', ROW.X > 0, ROW.X)", ScriptDiagnosticCodes.UnknownRegistry, "registry")]
    [InlineData("REGFIND(\"{0}\", \"A\", \"Value\")", ScriptDiagnosticCodes.UnknownRegistry, "registry")]
    [InlineData("STREAMVALUE(\"{0}\", \"V\", period.End)", ScriptDiagnosticCodes.UnknownStream, "stream")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F446")]
    public async Task A_registry_or_a_PI_calculation_that_does_not_exist_is_named(string call, string code, string param)
    {
        var made = $"M{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var store = ScriptTestKit.Store(ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]));
        store.FindCalcSubjectsByCodeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<CalcStreamSource>>([]));
        store.FindCalcSubjectsByCodeAsync(made, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<CalcStreamSource>>([null!]));
        var registries = ScriptTestKit.EmptyRegistries();
        var definition = new RegistryDef(
            Domain.ValueObjects.EcrCode.Create(made), new Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "a" }), false);
        registries.FindDefinitionAsync(made, Arg.Any<CancellationToken>()).Returns(definition);
        var checker = ScriptTestKit.Checker(store, registries: registries);
        string Text(string name) => $"rows from T1;\nvar a = {call.Replace("{0}", name, StringComparison.Ordinal)};\noutput O : t = a;";

        var wrong = Assert.Single((await CheckAsync(Text(made + "X"), checker)).Diagnostics);
        Assert.Equal((code, made + "X", 2), (wrong.Code, wrong.Params[param], wrong.Line));
        Assert.Equal(Text(made + "X").Split('\n')[1].IndexOf(made, StringComparison.Ordinal), wrong.Column);
        Assert.Equal(made.Length + 3, wrong.Length);

        Assert.DoesNotContain(code, Codes(await CheckAsync(Text(made), checker)));
    }

    [Theory]
    [InlineData("SRC_X", "T_A", "R_A", "expr.sourceTemplateUnknown")]
    [InlineData("SRC_A", "T_X", "R_A", "expr.sourceTableUnknown")]
    [InlineData("SRC_A", "T_A", "R_X", "expr.sourceRowUnknown")]
    [InlineData("SRC_A", "T_A", "R_A", null)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Finding", "F446")]
    public async Task A_source_of_DOCVALUE_that_does_not_exist_is_named_before_the_publication(string template, string table, string row, string? key)
    {
        var sources = Substitute.For<ISourceDocumentValues>();
        sources.ListSourceTemplatesAsync(Arg.Any<CancellationToken>()).Returns(
            [new Ecr.Expressions.Binding.SourceTemplateShape("SRC_A", [new Ecr.Expressions.Binding.SourceTableShape("T_A", ["R_A"])])]);
        var checker = new ScriptEnvironmentChecker(
            ScriptTestKit.Store(ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")])), Substitute.For<IMethodologyDraftStore>(),
            ScriptTestKit.Catalog(), ScriptTestKit.EmptyRegistries(), sourceDocuments: sources);

        var found = (await CheckAsync($"rows from T1;\nvar a = DOCVALUE(\"{template}\", \"{table}\", \"{row}\");\noutput O : t = a;", checker)).Diagnostics;

        Assert.Equal(key is null ? [] : [key], found.Select(d => d.MessageKey));
        Assert.All(found, d => Assert.Equal((ScriptDiagnosticCodes.UnknownSource, 2), (d.Code, d.Line)));
        Assert.All(found, d => Assert.Contains(d.Params.Values, v => v.EndsWith("_X", StringComparison.Ordinal)));
    }

    /// <summary>
    /// c11-10: код речовини в кількох довідниках («333» — C333 HSE400 і E333 повітря) — діагностика з кодами записів, коли методологія
    /// жодного з них не вживає; довідник, який методологія вже вживає, знімає неоднозначність без діагностики.
    /// </summary>
    /// <remarks>Мутація: у <c>ScriptSubstanceResolver</c> брати перший кандидат (менший Id) — червоніє перша частина.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Код_речовини_у_кількох_довідниках_дає_ambiguousSubstance_якщо_методологія_не_вживає_жодного()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);
        const string Text = "rows from T1;\nforeach substance S in (\"333\") {\n    output O per S : t = 1;\n}";

        var fresh = ScriptTestKit.Store(table);
        fresh.FindSubstanceCandidatesAsync(Arg.Any<IReadOnlyCollection<string>>(), 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SubstanceCandidate>>(
                [new SubstanceCandidate("333", 642, "C333", "LAND_HSE400_SUBSTANCE", false), new SubstanceCandidate("333", 6044, "E333", "LAND_AIR_SUBSTANCE", false)]));
        var ambiguous = await CheckAsync(Text, ScriptTestKit.Checker(fresh));

        var diagnostic = Assert.Single(ambiguous.Diagnostics);
        Assert.Equal(ScriptDiagnosticCodes.AmbiguousSubstance, diagnostic.Code);
        Assert.Equal("333", diagnostic.Params["code"]);
        Assert.Equal("C333 (LAND_HSE400_SUBSTANCE), E333 (LAND_AIR_SUBSTANCE)", diagnostic.Params["entries"]);

        var known = ScriptTestKit.Store(table);
        known.FindSubstanceCandidatesAsync(Arg.Any<IReadOnlyCollection<string>>(), 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SubstanceCandidate>>(
                [new SubstanceCandidate("333", 642, "C333", "LAND_HSE400_SUBSTANCE", false), new SubstanceCandidate("333", 6044, "E333", "LAND_AIR_SUBSTANCE", true)]));
        Assert.Empty((await CheckAsync(Text, ScriptTestKit.Checker(known))).Diagnostics);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Код_виходу_що_не_є_кодом_сутності_дає_invalidOutputCode()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync("rows from T1;\noutput _bad : t = 1;", Checker(table));

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptEnvironmentCodes.InvalidOutputCode, diagnostic.Code);
        Assert.Equal(2, diagnostic.Line);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Колонка_Calculated_без_активної_прив_язки_це_unknownColumn()
    {
        var table = ScriptTestKit.Table(
            "T1", [ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "Result", CellDataType.Calculated)]);

        var environment = await CheckAsync(
            "rows from T1;\nvar r = row.Result;\noutput O : t = r;", Checker(table));

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptDiagnosticCodes.UnknownColumn, diagnostic.Code);
        Assert.Equal("noActiveBinding", diagnostic.Params["reason"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Читання_власного_виходу_дає_readsOwnOutput_а_чужого_реєструє_джерело()
    {
        var table = ScriptTestKit.Table(
            "T1",
            [
                ScriptTestKit.Column(1, "Hours"),
                ScriptTestKit.Column(2, "Own", CellDataType.Calculated),
                ScriptTestKit.Column(3, "Foreign", CellDataType.Calculated),
            ]);
        var store = ScriptTestKit.Store(table);
        store.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ColumnResultBinding>>(
            [
                new ColumnResultBinding(100, 2, 1, "OWN_OUT", "{}", [11]),
                new ColumnResultBinding(100, 3, 7, "FOREIGN_OUT", "{}", [70]),
            ]));
        var checker = ScriptTestKit.Checker(store);

        var own = await CheckAsync("rows from T1;\nvar r = row.Own;\noutput O : t = r;", checker, methodologyId: 1);
        Assert.Equal([ScriptEnvironmentCodes.ReadsOwnOutput], Codes(own));

        var foreign = await CheckAsync("rows from T1;\nvar r = row.Foreign;\noutput O : t = r;", checker, methodologyId: 1);
        Assert.Empty(foreign.Diagnostics);
        Assert.Equal([7], foreign.ResultSourceMethodologyIds);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Цикл_між_методологіями_через_залежності_дає_resultCycle_з_шляхом()
    {
        var table = ScriptTestKit.Table(
            "T1", [ScriptTestKit.Column(1, "Hours"), ScriptTestKit.Column(2, "Foreign", CellDataType.Calculated)]);
        var store = ScriptTestKit.Store(table);
        store.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ColumnResultBinding>>(
                [new ColumnResultBinding(100, 2, 7, "B_OUT", "{}", [70])]));

        // B (7) залежить від C (8), а C — від A (1): A → B → C → A.
        store.GetMethodologyDependenciesAsync(
                Arg.Is<IReadOnlyCollection<int>>(x => x.Contains(7)), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(new Dictionary<int, IReadOnlyList<int>> { [7] = [8] }));
        store.GetMethodologyDependenciesAsync(
                Arg.Is<IReadOnlyCollection<int>>(x => x.Contains(8)), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(new Dictionary<int, IReadOnlyList<int>> { [8] = [1] }));

        var drafts = Substitute.For<IMethodologyDraftStore>();
        foreach (var (id, code) in new[] { (1, "ALPHA"), (7, "BETA"), (8, "GAMMA") })
        {
            drafts.FindAsync(id, Arg.Any<CancellationToken>()).Returns(ScriptTestKit.NewMethodology(code, id));
        }

        var environment = await CheckAsync(
            "rows from T1;\nvar r = row.Foreign;\noutput O : t = r;",
            ScriptTestKit.Checker(store, drafts),
            methodologyId: 1);

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptEnvironmentCodes.ResultCycle, diagnostic.Code);
        Assert.Equal("ALPHA -> BETA -> GAMMA -> ALPHA", diagnostic.Params["path"]);
    }

    /// <summary>
    /// ms-bindings-month-metadata: month columns of a result with codes of another scheme, linked to the name the script reads. The
    /// source methodology is registered (its dependency and the search for cycles start from it), as with the codes X_M01, X_M02.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("Res_M01", "Res_M02", false)]
    [InlineData("JAN_RES", "FEB_RES", true)]
    public async Task A_result_read_by_month_registers_its_source_whatever_the_codes(string january, string february, bool linked)
    {
        var table = ScriptTestKit.Table(
            "T1",
            [
                ScriptTestKit.Column(1, "Hours"),
                ScriptTestKit.Column(2, january, CellDataType.Calculated, month: 1),
                ScriptTestKit.Column(3, february, CellDataType.Calculated, month: 2),
            ],
            aliases: linked ? ["Res"] : [])
            with
            {
                MonthLinks = linked ? [new MonthLink("Res", 1, 2), new MonthLink("Res", 2, 3)] : [],
            };
        var store = ScriptTestKit.Store(table);
        store.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ColumnResultBinding>>(
                [new ColumnResultBinding(100, 2, 7, "X", "{}", [70]), new ColumnResultBinding(100, 3, 7, "X", "{}", [70])]));
        var checker = ScriptTestKit.Checker(store);

        var foreign = await CheckAsync("rows from T1;\nvar r = row.Res[2];\noutput O : t = r;", checker, methodologyId: 1);
        Assert.Empty(foreign.Diagnostics);
        Assert.Equal([7], foreign.ResultSourceMethodologyIds);

        var own = await CheckAsync("rows from T1;\nvar r = row.Res[2];\noutput O : t = r;", checker, methodologyId: 7);
        Assert.Equal([ScriptEnvironmentCodes.ReadsOwnOutput], Codes(own));
    }

    /// <summary>M4: a result by month read without a month is not an unknown column: the message says how to write it.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-bindings-month-metadata")]
    [InlineData("Res_M01", false)]
    [InlineData("JAN_RES", true)]
    public async Task A_result_by_month_read_without_a_month_says_how_to_read_it(string january, bool linked)
    {
        var table = ScriptTestKit.Table(
            "T1", [ScriptTestKit.Column(2, january, CellDataType.Calculated, month: 1)], aliases: linked ? ["Res"] : [])
            with
            {
                MonthLinks = linked ? [new MonthLink("Res", 1, 2)] : [],
            };

        var environment = await CheckAsync(
            "rows from T1;\nvar r = row.Res;\noutput O : t = r;", ScriptTestKit.Checker(ScriptTestKit.Store(table)));

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptEnvironmentCodes.ReadByMonth, diagnostic.Code);
        Assert.Equal("Res", diagnostic.Params["column"]);
    }

    /// <summary>
    /// ms-script-alias-month-result: a result by month of another table read without a month is refused, and the message says what
    /// to write; with a month it is accepted and its methodology is known as a source.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "ms-script-alias-month-result")]
    [InlineData("Res_M01", false)]
    [InlineData("JAN_RES", true)]
    public async Task A_result_by_month_of_another_table_is_read_by_month(string january, bool linked)
    {
        var other = ScriptTestKit.Table(
            "T2", [ScriptTestKit.Column(2, january, CellDataType.Calculated, month: 1)], aliases: linked ? ["Res"] : [])
            with
            {
                MonthLinks = linked ? [new MonthLink("Res", 1, 2)] : [],
            };
        var store = ScriptTestKit.Store(ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "A")], tableId: 101), other);
        store.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ColumnResultBinding>>([new ColumnResultBinding(100, 2, 7, "X", "{}", [70])]));
        var checker = ScriptTestKit.Checker(store);

        var refused = await CheckAsync("rows from T1;\ntable G = T2;\nvar r = Sum(G.Res);\noutput O : t = r;", checker);

        var diagnostic = Assert.Single(refused.Diagnostics);
        Assert.Equal(ScriptEnvironmentCodes.AliasReadByMonth, diagnostic.Code);
        Assert.Equal(3, diagnostic.Line);
        Assert.Equal("Res", diagnostic.Params["column"]);
        Assert.Equal("G", diagnostic.Params["alias"]);
        Assert.Contains("write G.Res[month]", diagnostic.Message, StringComparison.Ordinal);

        var accepted = await CheckAsync("rows from T1;\ntable G = T2;\nvar r = Sum(G.Res[1]);\noutput O : t = r;", checker);
        Assert.Empty(accepted.Diagnostics);
        Assert.Equal([7], accepted.ResultSourceMethodologyIds);
    }

    // --- одиниці виразів (13.4): дзеркало перевірки одиниць методологій ---

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    [InlineData("const a : kg = 1;\nconst b : t = 2;\nvar x = a + b;", true)]                    // додавання кг + т без CONVERT
    [InlineData("const a : kg = 1;\nconst b : m3 = 2;\nvar x = a + b;", true)]                   // різні розмірності
    [InlineData("const a : kg = 1;\nvar x : m3 = a;", true)]                                      // оголошена інша розмірність
    [InlineData("const a : kg = 1;\nvar x : t = a;", false)]                                      // та сама розмірність (т замість кг) не блокує
    [InlineData("const a : kg = 1;\nconst b : kg = 2;\nvar x = a + b;", false)]                   // однакові одиниці
    [InlineData("const a : kg = 1;\nvar x = a * 1000;", false)]                                   // літерал безрозмірний
    [InlineData("const a : kg = 1;\nconst b : m3 = 2;\nvar x = a * b;", false)]                   // добуток розмірних не блокує
    [InlineData("const a : kg = 1;\nvar x = a + row.Hours;", false)]                              // аргумент рядка — одиниця невідома
    [InlineData("const a : kg = 1;\nconst EF = { A: 1 };\nvar x = a * EF.A;\noutput O : g_per_s = x;", false)] // пошук у мапі — невідоме
    [InlineData("const a : kg = 1;\nvar x = CONVERT(a, 'kg', 't');\nvar y : t = x;", false)]       // CONVERT дає цільову одиницю
    [InlineData("const a : kg = 1;\nvar x = CONVERT(a, 'kg', 'm3');", true)]                      // CONVERT між розмірностями
    public async Task Одиниці_виразів_блокують_рівно_те_що_блокує_перевірка_формул(string body, bool blocks)
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync("rows from T1;\n" + body + "\noutput OUT : t = 1;", Checker(table));

        Assert.Equal(blocks, environment.Diagnostics.Any(d => d.Code == ScriptDiagnosticCodes.UnitMismatch));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Розбіжність_одиниць_має_позицію_оператора_і_ключ_причини()
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);

        var environment = await CheckAsync(
            "rows from T1;\nconst a : kg = 1;\nconst b : t = 2;\nvar x = a + b;\noutput OUT : t = x;", Checker(table));

        var diagnostic = Assert.Single(environment.Diagnostics, d => d.Code == ScriptDiagnosticCodes.UnitMismatch);
        Assert.Equal(4, diagnostic.Line);
        Assert.Equal("expr.unit.addNeedsConvert", diagnostic.Params["reason"]);
        Assert.Equal("x", diagnostic.Params["name"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Змінна_без_одиниці_з_невідомим_у_виразі_не_дає_хибної_відмови()
    {
        // `fuel` невідома одиниця (аргумент рядка): множення на розмірну константу не повинно вважатися
        // добутком із «безрозмірним», інакше вихід у g_per_s хибно відхилився б.
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Fuel")]);

        var environment = await CheckAsync(
            "rows from T1;\nconst k : kg = 1;\nvar fuel = row.Fuel;\noutput OUT : g_per_s = fuel * k;", Checker(table));

        Assert.DoesNotContain(environment.Diagnostics, d => d.Code == ScriptDiagnosticCodes.UnitMismatch);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Бібліотека_без_rows_перевіряється_без_таблиць()
    {
        var environment = await CheckAsync(
            "const k : kg = 1;\nfunction twice(x) = x * 2;", Checker(), isLibrary: true);

        Assert.Empty(environment.Diagnostics);
        Assert.Empty(environment.RowTables);
    }
    // ───── D-580 / огляд M5: поля ROW.<поле> у REG* — перевірка середовища при збереженні й публікації ─────

    [Theory]
    [InlineData("var x = REGSUM(\"GAS\", ROW.CASE == 1, ROW.MOL_PCT);", null)]
    [InlineData("var x = REGSUM(\"GAS\", ROW.CASE == 1, ROW.NO_SUCH);", "NO_SUCH")]
    [InlineData("var x = REGCOUNT(\"GAS\", ROW.CASE.CASE_NAME == \"A\");", null)]
    [InlineData("var x = REGCOUNT(\"GAS\", ROW.MOL_PCT.CASE_NAME == \"A\");", "MOL_PCT.CASE_NAME")]
    [InlineData("var x = REGCOUNT(\"GAS\", ROW.CASE.NOPE == \"A\");", "CASE.NOPE")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "SGF-FLARING-REVIEW-M5")]
    public async Task ROW_поле_в_REG__неіснуюче_чи_не_Lookup__registryFieldUnknown(string body, string? bad)
    {
        var table = ScriptTestKit.Table("T1", [ScriptTestKit.Column(1, "Hours")]);
        var registries = Substitute.For<IRegistryStore>();
        var gas = Registry(41, "GAS");
        var gasCase = Registry(42, "CASE");
        gasCase.AddField(Field(42, 421, "CASE_NAME", CellDataType.String));
        var link = Field(41, 411, "CASE", CellDataType.Lookup);
        link.PointTo(42);
        gas.AddField(link);
        gas.AddField(Field(41, 412, "MOL_PCT", CellDataType.Decimal));
        registries.FindDefinitionAsync("GAS", Arg.Any<CancellationToken>()).Returns(gas);
        registries.FindDefinitionByIdAsync(42, Arg.Any<CancellationToken>()).Returns(gasCase);
        var text = "rows from T1;\n" + body + "\noutput OUT_A : t = 1;";

        var environment = await CheckAsync(text, ScriptTestKit.Checker(ScriptTestKit.Store(table), registries: registries));

        var found = environment.Diagnostics.Where(d => d.Code == ScriptDiagnosticCodes.RegistryFieldUnknown).ToList();
        if (bad is null)
        {
            Assert.Empty(found);
        }
        else
        {
            var d = Assert.Single(found);
            Assert.Equal(bad, d.Params["field"]);
            Assert.Equal("GAS", d.Params["registry"]);
            Assert.Equal(2, d.Line);
        }
    }

    private static RegistryDef Registry(int id, string code)
    {
        var def = new RegistryDef(Ecr.Domain.ValueObjects.EcrCode.Create(code), Text(code), false);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(def, id);
        return def;
    }

    private static RegistryFieldDef Field(int registry, int id, string code, CellDataType type)
    {
        var field = new RegistryFieldDef(registry, Ecr.Domain.ValueObjects.EcrCode.Create(code), Text(code), type, id);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(field, id);
        return field;
    }

    private static Ecr.Domain.ValueObjects.LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    // ✎ fx-script-check-external-streams: `rows from <код>` методології, яку рахує суб'єкт зовнішнього розрахунку (потік), —
    // не таблиця шаблону. Таблиця розв'язується тим самим правилом, що й прогін (RuleMatcher.CanRun).

    private static CalcStreamSource Subject(
        string code, int? methodologyId, bool isStream = false, params CalcSubjectRuleInfo[] rules)
        => new(500 + code.Length, code, methodologyId, isStream, rules);

    private static CalcSubjectRuleInfo MethodologyRule(short ordinal, int? methodologyId)
        => new(ordinal, "Kind", CalcSubjectRuleOp.Equals, "A", methodologyId);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Суб_єкт_із_запитом_що_рахує_цю_методологію_розв_язує_rows_from_без_unknownTable()
    {
        // Випадок людини 16.12 (FLERT_CONT_FG 2.0): суб'єкт без сутності джерела, методологія — його власна; поля рядка
        // дає запит джерела, статичної схеми немає — і unknownColumn теж немає.
        var store = ScriptTestKit.Store([Subject("EXT_FLOW_Q", methodologyId: 41)]);

        var environment = await CheckAsync(
            "rows from EXT_FLOW_Q where row.Kind == \"A\";\nvar x = row.Total * row.Duration;\noutput O : t = x;",
            ScriptTestKit.Checker(store),
            methodologyId: 41);

        Assert.Empty(environment.Diagnostics);
        Assert.Empty(environment.RowTables);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    [InlineData(77, true)] // правило потоку веде на методологію
    [InlineData(76, true)] // правило без своєї методології — методологія потоку
    [InlineData(78, false)] // потік цієї методології не рахує
    public async Task Потік_розв_язується_за_правилами_методології_як_у_прогоні(int methodologyId, bool resolves)
    {
        var store = ScriptTestKit.Store(
            [Subject("EXT_STREAM_R", methodologyId: 76, isStream: true, MethodologyRule(1, 77), MethodologyRule(2, null))]);

        var environment = await CheckAsync(
            "rows from EXT_STREAM_R;\nvar x = row.Anything;\noutput O : t = x;", ScriptTestKit.Checker(store), methodologyId);

        Assert.Equal(resolves ? [] : [ScriptDiagnosticCodes.UnknownTable], Codes(environment));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Суб_єкт_із_запитом_правил_методології_не_читає_і_чужий_код_лишається_unknownTable()
    {
        // Прогін суб'єкта без сутності джерела рахує лише його методологію: правило в БД для нього нічого не значить.
        var store = ScriptTestKit.Store([Subject("EXT_FLOW_X", methodologyId: 51, isStream: false, MethodologyRule(1, 52))]);

        var other = await CheckAsync("rows from EXT_FLOW_X;\noutput O : t = 1;", ScriptTestKit.Checker(store), methodologyId: 52);
        Assert.Equal([ScriptDiagnosticCodes.UnknownTable], Codes(other));

        // Код із шаблоном — завжди таблиця шаблону, не потік.
        var qualified = await CheckAsync("rows from TPL.EXT_FLOW_X;\noutput O : t = 1;", ScriptTestKit.Checker(store), methodologyId: 51);
        Assert.Equal([ScriptDiagnosticCodes.UnknownTable], Codes(qualified));

        var missing = await CheckAsync("rows from NO_SUCH_FLOW;\noutput O : t = 1;", ScriptTestKit.Checker(store), methodologyId: 51);
        Assert.Equal([ScriptDiagnosticCodes.UnknownTable], Codes(missing));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Таблиця_шаблону_з_кодом_потоку_лишається_таблицею_шаблону_а_змішане_rows_from_не_дає_хибних_колонок()
    {
        var template = ScriptTestKit.Table("SHARED_T", [ScriptTestKit.Column(1, "Hours")], tableId: 7);
        var store = ScriptTestKit.Store([Subject("SHARED_T", methodologyId: 61), Subject("EXT_FLOW_M", methodologyId: 61)], template);

        // Документний прогін читає таблицю шаблону: як і раніше, її колонки перевіряються.
        var same = await CheckAsync("rows from SHARED_T;\nvar x = row.Missing;\noutput O : t = x;", ScriptTestKit.Checker(store), methodologyId: 61);
        Assert.Equal([ScriptDiagnosticCodes.UnknownColumn], Codes(same));
        Assert.Equal(7, Assert.Single(same.RowTables).TableDefId);

        // Таблиця шаблону + потік: поле рядка може прийти з потоку — unknownColumn не дається; колонка в where речення, де є
        // потік, — теж.
        var mixed = await CheckAsync(
            "rows from SHARED_T, EXT_FLOW_M where row.Kind == \"A\";\nvar x = row.Hours + row.FromStream;\noutput O : t = x;",
            ScriptTestKit.Checker(store),
            methodologyId: 61);
        Assert.Empty(mixed.Diagnostics);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    [InlineData(false, false)] // лише вимкнений — діагностика
    [InlineData(true, true)] // є увімкнений із тим самим кодом — розв'язується
    public async Task Вимкнений_суб_єкт_не_розв_язує_rows_from(bool withActive, bool resolves)
    {
        // ✎ debts-1216 (огляд #1273): вимкнений суб'єкт прогін не рахує (відмова «вимкнено») — рядків скрипту він не дасть.
        IReadOnlyList<CalcStreamSource> subjects = withActive
            ? [Subject("EXT_FLOW_OFF", methodologyId: 41) with { IsActive = false }, Subject("EXT_FLOW_OFF", methodologyId: 41)]
            : [Subject("EXT_FLOW_OFF", methodologyId: 41) with { IsActive = false }];
        var store = ScriptTestKit.Store(subjects);

        var environment = await CheckAsync(
            "rows from EXT_FLOW_OFF;\nvar x = row.Total;\noutput O : t = x;", ScriptTestKit.Checker(store), methodologyId: 41);

        if (resolves)
        {
            Assert.Empty(environment.Diagnostics);
            return;
        }

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptDiagnosticCodes.UnknownTable, diagnostic.Code);
        Assert.Contains("inactive", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "MS-T3.1")]
    public async Task Окреме_речення_з_таблицею_шаблону_поруч_із_потоком_дає_unknownColumn()
    {
        // ✎ debts-1216 (огляд #1273): потік в ІНШОМУ реченні не знімає перевірку полів для речення з таблицею шаблону —
        // документний прогін читає рядки цієї таблиці, і поля, якого в ній немає, там не буде.
        var template = ScriptTestKit.Table("SHARED_T", [ScriptTestKit.Column(1, "Hours")], tableId: 7);
        var store = ScriptTestKit.Store([Subject("EXT_FLOW_M", methodologyId: 61)], template);

        var environment = await CheckAsync(
            "rows from SHARED_T;\nrows from EXT_FLOW_M;\nvar x = row.Hours + row.Missing;\noutput O : t = x;",
            ScriptTestKit.Checker(store),
            methodologyId: 61);

        var diagnostic = Assert.Single(environment.Diagnostics);
        Assert.Equal(ScriptDiagnosticCodes.UnknownColumn, diagnostic.Code);
        Assert.DoesNotContain("EXT_FLOW_M", diagnostic.Message, StringComparison.Ordinal);
    }
}
