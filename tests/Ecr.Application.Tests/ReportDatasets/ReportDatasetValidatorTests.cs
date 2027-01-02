using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Правила публікації редакції звітного набору (docs/design/report-datasets/PLAN.md, розд. 6.1).
/// </summary>
/// <remarks>
/// Опорний сценарій — той, заради якого набори зроблено: таблиця шаблону змінилась посеред року, стара діє до червня,
/// нова — з липня, а звіт має читати 12 місяців одним запитом.
/// </remarks>
public sealed partial class ReportDatasetValidatorTests
{
    private static readonly ReportDatasetLimits Limits = new();

    private static readonly DatasetSourceSchema OldTable = new(
        "v_Land_Water_WaterOld",
        Exists: true,
        [
            new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, IsService: true, IsCompanion: false),
            new DatasetSourceColumn("Vol", "decimal", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("Note", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            new DatasetSourceColumn("Unit_Id", "int", ReportDatasetColumnKind.Key, false, true),
        ]);

    private static readonly DatasetSourceSchema NewTable = new(
        "v_Land_Water_WaterNew_m",
        Exists: true,
        [
            new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("Volume", "decimal", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("Comment", "nvarchar", ReportDatasetColumnKind.Text, false, false),
        ]);

    private static Dictionary<int, DatasetSourceSchema> Schemas => new() { [1] = OldTable, [2] = NewTable };

    private static ReportDatasetSpec TwoTables(
        int? oldTo = 202606,
        int? newFrom = 202607,
        ReportDatasetColumnKind volumeKind = ReportDatasetColumnKind.Number,
        string newVolumeColumn = "Volume")
        => new(
            ReportDatasetSpec.CurrentSchema,
            "WaterIntake",
            new Dictionary<string, string> { ["en"] = "Water intake" },
            null,
            "SSRS: Water report",
            [
                new DatasetColumnSpec("Volume", volumeKind),
                new DatasetColumnSpec("Note", ReportDatasetColumnKind.Text),
            ],
            [
                new DatasetSourceSpec(
                    "old", "Land", "Water", "WaterOld", ReportDatasetSourceShape.Wide, null, oldTo, null, null, null,
                    new Dictionary<string, DatasetMapSpec>
                    {
                        ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                        ["Note"] = new(ReportDatasetMapKind.Column, Column: "Note"),
                    }),
                new DatasetSourceSpec(
                    "new", "Land", "Water", "WaterNew", ReportDatasetSourceShape.MonthRows, newFrom, null, null, Succeeds: 1, null,
                    new Dictionary<string, DatasetMapSpec>
                    {
                        ["Volume"] = new(ReportDatasetMapKind.Column, Column: newVolumeColumn),
                        ["Note"] = new(ReportDatasetMapKind.Column, Column: "Comment"),
                    }),
            ]);

    private static List<string> Errors(IReadOnlyList<DatasetDiagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Level == DatasetDiagnosticLevel.Error).Select(d => d.MessageKey)];

    // ─────────────────────────────── приєднання (PLAN.md, розд. 14) ───────────────────────────────

    private static readonly DatasetSourceSchema PermitView = new(
        "pt_AIR",
        Exists: true,
        [
            new DatasetSourceColumn("_EntryId", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("Permit_Number", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            new DatasetSourceColumn("Volume", "decimal", ReportDatasetColumnKind.Number, false, false),
        ]);

    private static readonly DatasetSourceSchema HeaderView = new(
        "hdr_Land",
        Exists: true,
        [
            new DatasetSourceColumn("_DocumentId", "bigint", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("Permit", "int", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("Operator", "nvarchar", ReportDatasetColumnKind.Text, false, false),
        ]);

    private static readonly DatasetJoinSpec PermitJoin = new(
        "permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"), [new("Unit_Id", "_EntryId")]);

    /// <summary>Одне джерело (стара таблиця) з приєднаннями; колонка Note береться з приєднання <paramref name="noteJoin"/>.</summary>
    private static IReadOnlyList<DatasetDiagnostic> ValidateJoins(
        IReadOnlyList<DatasetJoinSpec> joins,
        string? noteJoin = "permit",
        string noteColumn = "Permit_Number",
        DatasetSourceSchema? permitView = null,
        bool describeJoins = true)
    {
        var spec = TwoTables();
        var source = spec.Sources[0] with
        {
            ToYearMonth = null,
            Joins = joins,
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["Note"] = new(ReportDatasetMapKind.Column, Column: noteColumn, Join: noteJoin),
            },
        };
        var joinSchemas = new Dictionary<(int Ordinal, string Alias), DatasetSourceSchema>
        {
            [(1, "permit")] = permitView ?? PermitView,
            [(1, DatasetJoinSpec.HeaderAlias)] = HeaderView,
        };
        return ReportDatasetValidator.Validate(
            spec with { Sources = [source] }, null, new Dictionary<int, DatasetSourceSchema> { [1] = OldTable }, Limits,
            describeJoins ? joinSchemas : null);
    }

    [Fact]
    public void Приєднання_з_ключем_рядка_і_колонкою_з_нього_проходить()
        => Assert.Empty(Errors(ValidateJoins([PermitJoin])));

    [Fact]
    public void Шапка_документа_доступна_без_опису_і_дає_ключ_дозволу()
    {
        var fromHeader = PermitJoin with { Keys = [new("Permit", "_EntryId", DatasetJoinSpec.HeaderAlias)] };

        Assert.Empty(Errors(ValidateJoins([fromHeader])));
        Assert.Empty(Errors(ValidateJoins([], noteJoin: DatasetJoinSpec.HeaderAlias, noteColumn: "Operator")));
        Assert.Equal(
            ["rds.check.sourceColumnMissing"], Errors(ValidateJoins([], noteJoin: DatasetJoinSpec.HeaderAlias, noteColumn: "Nope")));
    }

    [Fact]
    public void Відповідність_на_невідоме_приєднання_помилка()
        => Assert.Equal(["rds.check.joinUnknown"], Errors(ValidateJoins([PermitJoin], noteJoin: "ghost")));

    [Fact]
    public void Колонки_приєднання_звіряються_з_його_вʼюхою_а_не_з_джерелом()
    {
        // Note є в джерелі, але не у вʼюсі дозволу; тип колонки приєднання теж звіряється з типом колонки набору.
        Assert.Equal(["rds.check.sourceColumnMissing"], Errors(ValidateJoins([PermitJoin], noteColumn: "Note")));
        Assert.Empty(Errors(ValidateJoins([PermitJoin], noteColumn: "Volume")));   // число читається як текст
    }

    [Fact]
    public void Псевдонім_ціль_і_ключі_приєднання_обовʼязкові_й_коректні()
    {
        Assert.Contains("rds.check.joinAlias", Errors(ValidateJoins([PermitJoin with { Alias = "header" }])));
        Assert.Contains("rds.check.joinAlias", Errors(ValidateJoins([PermitJoin with { Alias = "bad alias" }])));
        Assert.Contains("rds.check.joinAliasDuplicate", Errors(ValidateJoins([PermitJoin, PermitJoin])));
        Assert.Equal(["rds.check.joinTarget"], Errors(ValidateJoins([PermitJoin with { Target = new DatasetJoinTarget(Registry: "SITES") }])));
        Assert.Equal(
            ["rds.check.joinTarget"],
            Errors(ValidateJoins([PermitJoin with { Kind = ReportDatasetJoinKind.PermitTable }])));   // таблиці типу не названо
        // «Інша таблиця документа» названа аркушем і таблицею; лише таблиці чи лише аркуша мало.
        var sibling = PermitJoin with { Kind = ReportDatasetJoinKind.TemplateTable, Target = new DatasetJoinTarget(Sheet: "S", Table: "Aux") };
        Assert.DoesNotContain("rds.check.joinTarget", Errors(ValidateJoins([sibling])));
        Assert.Equal(["rds.check.joinTarget"], Errors(ValidateJoins([sibling with { Target = new DatasetJoinTarget(Table: "Aux") }])));
        Assert.Equal(["rds.check.joinTarget"], Errors(ValidateJoins([sibling with { Target = new DatasetJoinTarget(Sheet: "S") }])));
        Assert.Equal(["rds.check.joinKeys"], Errors(ValidateJoins([PermitJoin with { Keys = [] }])));
        // «Дозвіл на кінець періоду» — лише для приєднань дозволу й лише відомим значенням.
        var atEnd = PermitJoin with { Keys = [.. PermitJoin.Keys.Select(k => k with { AsOf = DatasetJoinKey.AsOfPeriodEnd })] };
        Assert.DoesNotContain("rds.check.joinKeyAsOf", Errors(ValidateJoins([atEnd])));
        Assert.Contains("rds.check.joinKeyAsOf", Errors(ValidateJoins([atEnd with { Keys = [.. atEnd.Keys.Select(k => k with { AsOf = "yearEnd" })] }])));
        Assert.Contains("rds.check.joinKeyAsOf", Errors(ValidateJoins([sibling with { Keys = [.. sibling.Keys.Select(k => k with { AsOf = DatasetJoinKey.AsOfPeriodEnd })] }])));
        // …і лише на ключі самого дозволу: ключ іншої колонки таблиці дозволу історії не має.
        var limits = PermitJoin with
        {
            Kind = ReportDatasetJoinKind.PermitTable,
            Target = new DatasetJoinTarget(PermitType: "AIR", Table: "LIMITS"),
            Keys = [new("Unit_Id", "_PermitId", null, DatasetJoinKey.AsOfPeriodEnd), new("Substance", "Substance", null, DatasetJoinKey.AsOfPeriodEnd)],
        };
        Assert.Contains("rds.check.joinKeyAsOf", Errors(ValidateJoins([limits])));
        Assert.Equal(["rds.check.joinKey"], Errors(ValidateJoins([PermitJoin with { Keys = [new("Unit_Id", "_EntryId", "permit")] }])));
    }

    [Fact]
    public void Ключі_мають_існувати_й_бути_одного_роду()
    {
        Assert.Equal(["rds.check.joinKeySourceMissing"], Errors(ValidateJoins([PermitJoin with { Keys = [new("Nope", "_EntryId")] }])));
        Assert.Equal(["rds.check.joinKeyTargetMissing"], Errors(ValidateJoins([PermitJoin with { Keys = [new("Unit_Id", "Nope")] }])));
        Assert.Equal(["rds.check.joinKeyType"], Errors(ValidateJoins([PermitJoin with { Keys = [new("Note", "_EntryId")] }])));   // текст проти цілого
        Assert.Equal(
            ["rds.check.joinKeySourceMissing"],
            Errors(ValidateJoins([PermitJoin with { Keys = [new("Unit_Id", "_EntryId", DatasetJoinSpec.HeaderAlias)] }])));   // у шапці такої немає
    }

    [Fact]
    public void Немає_вʼюхи_приєднання_помилка_а_невжите_приєднання_довідка()
    {
        var missing = new DatasetSourceSchema("pt_AIR", Exists: false, []);
        Assert.Equal(["rds.check.joinViewMissing"], Errors(ValidateJoins([PermitJoin], permitView: missing)));

        var spare = PermitJoin with { Alias = "spare" };
        var diagnostics = ValidateJoins([PermitJoin, spare]);
        Assert.Empty(Errors(diagnostics));
        Assert.Contains(diagnostics, d => d is { Level: DatasetDiagnosticLevel.Info, MessageKey: "rds.check.joinUnused" });
    }

    /// <summary>
    /// D06: a copy of a sheet has the row keys of the original, so a join of another table of the document without the copy among its keys gives
    /// every row once for each copy: the report counts double, and nobody says so.
    /// </summary>
    [Fact]
    [Trait("Finding", "D06")]
    public void A_join_of_another_table_of_the_document_without_the_sheet_copy_among_its_keys_is_a_warning()
    {
        var table = new DatasetSourceSchema(
            "v_Land_Water_Aux",
            Exists: true,
            [
                new DatasetSourceColumn("_RowKey", "nvarchar", ReportDatasetColumnKind.Text, true, false),
                new DatasetSourceColumn("_SheetCopyOrdinal", "smallint", ReportDatasetColumnKind.Number, true, false),
                new DatasetSourceColumn("Permit_Number", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            ]);
        var byRow = PermitJoin with
        {
            Kind = ReportDatasetJoinKind.TemplateTable,
            Target = new DatasetJoinTarget(Sheet: "Water", Table: "Aux"),
            Keys = [new("Note", "_RowKey")],
        };
        var byRowAndCopy = byRow with { Keys = [.. byRow.Keys, new("Unit_Id", "_SheetCopyOrdinal")] };

        var warning = Assert.Single(ValidateJoins([byRow], permitView: table), d => d.MessageKey == "rds.check.joinSheetCopy");
        Assert.Equal(DatasetDiagnosticLevel.Warning, warning.Level);
        Assert.Equal(1, warning.SourceOrdinal);
        Assert.Equal("permit", warning.MessageParams!["join"]);
        Assert.Empty(Errors(ValidateJoins([byRow], permitView: table)));   // a sheet may have no copies: the data set can be saved

        Assert.DoesNotContain(ValidateJoins([byRowAndCopy], permitView: table), d => d.MessageKey == "rds.check.joinSheetCopy");
        Assert.DoesNotContain(ValidateJoins([PermitJoin]), d => d.MessageKey == "rds.check.joinSheetCopy");
        Assert.DoesNotContain(
            ValidateJoins([PermitJoin, byRow with { Alias = "spare" }]), d => d.MessageKey == "rds.check.joinSheetCopy");   // not in the view
    }

    [Fact]
    public void Стеля_приєднань_на_джерело()
    {
        var many = Enumerable.Range(1, DatasetJoinSpec.MaxPerSource + 1).Select(i => PermitJoin with { Alias = i == 1 ? "permit" : $"p{i}" }).ToList();
        Assert.Contains("rds.check.tooManyJoins", Errors(ValidateJoins(many)));
    }

    [Fact]
    public void Без_звірки_з_базою_перевіряється_лише_форма_приєднань()
    {
        Assert.Empty(Errors(ValidateJoins([PermitJoin with { Keys = [new("Unit_Id", "Nope")] }], noteColumn: "Whatever", describeJoins: false)));
        Assert.Equal(["rds.check.joinUnknown"], Errors(ValidateJoins([PermitJoin], noteJoin: "ghost", describeJoins: false)));
    }

    [Fact]
    public void Відповідність_зберігає_псевдонім_приєднання_в_аргументах()
    {
        var map = new DatasetMapSpec(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit");
        Assert.Equal("""{"column":"Permit_Number","join":"permit"}""", map.ToArgsJson());
        Assert.Equal(map, DatasetMapSpec.FromArgsJson(ReportDatasetMapKind.Column, map.ToArgsJson()));

        // Без приєднання форма аргументів та сама, що й до приєднань: вʼюхи наявних наборів не «змінюються».
        Assert.Equal("""{"column":"Vol"}""", new DatasetMapSpec(ReportDatasetMapKind.Column, Column: "Vol").ToArgsJson());
        Assert.Equal(
            "permit", DatasetMapSpec.FromArgsJson(ReportDatasetMapKind.FirstNonEmpty, """{"columns":["A","B"],"join":"permit"}""").Join);
    }

    [Fact]
    public void Дві_таблиці_з_межею_в_липні_проходять_без_помилок_і_попереджень()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), null, Schemas, Limits);

        Assert.DoesNotContain(diagnostics, d => d.Level != DatasetDiagnosticLevel.Info);
    }

    [Fact]
    public void Перетин_меж_наступниці_є_помилкою_бо_рядок_потрапив_би_у_звіт_двічі()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202607, newFrom: 202607), null, Schemas, Limits);

        Assert.Contains("rds.check.boundOverlap", Errors(diagnostics));
    }

    [Fact]
    public void Дірка_між_межами_є_попередженням_а_не_помилкою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202605, newFrom: 202607), null, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
        Assert.Contains(diagnostics, d => d is { Level: DatasetDiagnosticLevel.Warning, MessageKey: "rds.check.boundGap", SourceOrdinal: 2 });
    }

    [Fact]
    public void Межа_грудень_січень_не_є_діркою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202512, newFrom: 202601), null, Schemas, Limits);

        Assert.DoesNotContain(diagnostics, d => d.MessageKey is "rds.check.boundGap" or "rds.check.boundOverlap");
    }

    [Fact]
    public void Наступниця_без_меж_є_помилкою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: null), null, Schemas, Limits);

        Assert.Contains("rds.check.boundOpen", Errors(diagnostics));
    }

    [Fact]
    public void Колонки_якої_немає_в_джерелі_названо_з_номером_джерела_і_колонкою_набору()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(newVolumeColumn: "Gone"), null, Schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.sourceColumnMissing");
        Assert.Equal(2, error.SourceOrdinal);
        Assert.Equal("Volume", error.ColumnCode);
    }

    [Fact]
    public void Текст_джерела_в_числову_колонку_набору_заборонено()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(newVolumeColumn: "Comment"), null, Schemas, Limits);

        Assert.Contains("rds.check.sourceColumnType", Errors(diagnostics));
    }

    [Fact]
    public void Число_джерела_в_текстову_колонку_набору_дозволено()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(volumeKind: ReportDatasetColumnKind.Text), null, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
    }

    [Fact]
    public void Вʼюхи_джерела_немає_помилка_називає_вʼюху()
    {
        var schemas = Schemas;
        schemas[2] = new DatasetSourceSchema("v_Land_Water_WaterNew_m", Exists: false, []);

        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), null, schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.sourceViewMissing");
        Assert.Equal("v_Land_Water_WaterNew_m", error.MessageParams!["view"]);
    }

    [Fact]
    public void Колонку_діючої_редакції_не_можна_прибрати()
    {
        var published = TwoTables();
        var draft = published with { Columns = [published.Columns[0]] };

        var diagnostics = ReportDatasetValidator.Validate(draft, published, Schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.columnRemoved");
        Assert.Equal("Note", error.ColumnCode);
    }

    [Fact]
    public void Колонку_діючої_редакції_не_можна_звузити_з_тексту_до_числа()
    {
        var published = TwoTables(volumeKind: ReportDatasetColumnKind.Text);

        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), published, Schemas, Limits);

        Assert.Contains("rds.check.columnNarrowed", Errors(diagnostics));
    }

    [Fact]
    public void Колонку_діючої_редакції_можна_розширити_з_числа_до_тексту_і_додати_нову()
    {
        var published = TwoTables();
        var draft = TwoTables(volumeKind: ReportDatasetColumnKind.Text);
        draft = draft with { Columns = [.. draft.Columns, new DatasetColumnSpec("Extra", ReportDatasetColumnKind.Date)] };

        var diagnostics = ReportDatasetValidator.Validate(draft, published, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
    }

    [Theory]
    [InlineData("_Volume", "rds.check.columnCodeReserved")]
    [InlineData("Vol ume", "rds.check.columnCode")]
    [InlineData("Vol]; DROP VIEW x; --", "rds.check.columnCode")]
    public void Код_колонки_що_зламав_би_текст_вʼюхи_або_зіткнувся_зі_службовою_відхилено(string code, string expected)
    {
        var spec = TwoTables();
        spec = spec with { Columns = [.. spec.Columns, new DatasetColumnSpec(code, ReportDatasetColumnKind.Text)] };

        var diagnostics = ReportDatasetValidator.Validate(spec, null, Schemas, Limits);

        Assert.Contains(expected, Errors(diagnostics));
    }

    [Fact]
    public void Дубль_колонки_без_огляду_на_регістр_відхилено()
    {
        var spec = TwoTables();
        spec = spec with { Columns = [.. spec.Columns, new DatasetColumnSpec("volume", ReportDatasetColumnKind.Number)] };

        Assert.Contains("rds.check.columnDuplicate", Errors(ReportDatasetValidator.Validate(spec, null, Schemas, Limits)));
    }

    [Theory]
    [InlineData(ReportDatasetColumnKind.Number, "12.5", true)]
    [InlineData(ReportDatasetColumnKind.Number, "abc", false)]
    [InlineData(ReportDatasetColumnKind.Date, "2026-07-01", true)]
    [InlineData(ReportDatasetColumnKind.Date, "01.07.2026", false)]
    [InlineData(ReportDatasetColumnKind.Bool, "1", true)]
    [InlineData(ReportDatasetColumnKind.Bool, "yes", false)]
    [InlineData(ReportDatasetColumnKind.Text, "o'ld", true)]
    public void Константа_має_читатись_як_тип_колонки(ReportDatasetColumnKind kind, string value, bool fits)
    {
        var spec = TwoTables();
        var source = spec.Sources[0];
        spec = spec with
        {
            Columns = [.. spec.Columns, new DatasetColumnSpec("Const", kind)],
            Sources =
            [
                source with
                {
                    Map = new Dictionary<string, DatasetMapSpec>(source.Map) { ["Const"] = new(ReportDatasetMapKind.Constant, Value: value) },
                },
                spec.Sources[1],
            ],
        };

        var errors = Errors(ReportDatasetValidator.Validate(spec, null, Schemas, Limits));

        Assert.Equal(!fits, errors.Contains("rds.check.mapValueType"));
    }

    [Fact]
    public void Стеля_джерел_відмова_а_поріг_попередження()
    {
        var spec = TwoTables();
        var many = Enumerable.Repeat(spec.Sources[0] with { Succeeds = null }, 13).ToList();
        var schemas = Enumerable.Range(1, 13).ToDictionary(i => i, _ => OldTable);

        Assert.Contains(
            "rds.check.tooManySources",
            Errors(ReportDatasetValidator.Validate(spec with { Sources = many }, null, schemas, Limits)));
        Assert.Contains(
            ReportDatasetValidator.Validate(spec with { Sources = [.. many.Take(6)] }, null, schemas, Limits),
            d => d is { Level: DatasetDiagnosticLevel.Warning, MessageKey: "rds.check.manySources" });
    }

    [Fact]
    public void Аргументи_мапінгу_переживають_запис_і_читання()
    {
        DatasetMapSpec[] maps =
        [
            new(ReportDatasetMapKind.Column, Column: "Vol"),
            new(ReportDatasetMapKind.Constant, Value: "o'ld \"x\""),
            new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["A", "B"]),
            new(ReportDatasetMapKind.Service, Service: "year"),
            new(ReportDatasetMapKind.Empty),
        ];

        foreach (var map in maps)
        {
            var back = DatasetMapSpec.FromArgsJson(map.Kind, map.ToArgsJson());

            Assert.Equal(map.Kind, back.Kind);
            Assert.Equal(map.Column, back.Column);
            Assert.Equal(map.Value, back.Value);
            Assert.Equal(map.Columns, back.Columns);
            Assert.Equal(map.Service, back.Service);
        }
    }
}
