// tests/Ecr.Calculations.Tests/Scripting/FlertCompositionTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology §7 B2, рішення людини 09.12): у ПОСТІЙНОМУ факелі паливного
/// газу (FLERT_CONT_FG) склад береться з таблиці HSE400 типу палива рядка (стара система завжди читала FG_Internal); у
/// разових (INT_FG) дефект D1 лишається. Невідомий тип палива чи місяць без HSE400 — рядок відхилено, прогін іде далі.
/// </summary>
/// <remarks>
/// Скрипти — вигаданий каталог <c>tools/flert/example</c>, згенерований тим самим генератором, що й реальний (вибір таблиці HSE400
/// за типом палива пише генератор, не формули); входи вигадані (рішення людини 10.12). Кожна таблиця HSE400 має свою загальну сірку (1…6) і ту саму
/// густину, тож SO2 рядка пропорційний сірці саме тієї таблиці, яку вибрав тип палива. FuelType 7/8 (LPG) — припущення
/// генератора (7 → LPG_HMB, 8 → LPG_Internal): доказів у старій системі немає (у legacy Fuel_Type завжди 1), див. картку.
/// </remarks>
public sealed class FlertCompositionTests
{
    private const string Month = "2026-03";

    /// <summary>Таблиця HSE400 → загальна сірка (різна для кожної таблиці).</summary>
    private static readonly Dictionary<string, decimal> Sulphur = new(StringComparer.Ordinal)
    {
        ["FG_Internal"] = 1m,
        ["FG_Makat"] = 2m,
        ["FG_HMB"] = 3m,
        ["FG_Export"] = 4m,
        ["LPG_HMB"] = 5m,
        ["LPG_Internal"] = 6m,
    };

    private static readonly string[] Indicators =
    [
        "F_MolecularWeight", "F_Density20", "F_H2S_mass", "F_EMercaptan_mass", "F_nPMercaptan_mass", "F_nBMercaptan_mass",
        "F_MMercaptan_mass", "F_TotalSulphurContent",
    ];

    /// <summary>
    /// ✎ fx-shadow-stream-binding (live b64): FG-методології читали <c>DOCVALUE("HSE400", t, "F_Density20")</c> — ключ рядка шаблону,
    /// а читач HSE400 (і перевірка виразу) знає лише імена показників (Hse400CompositionMapping: <c>Density20</c>), тож кожен
    /// FG-рядок відхилявся hse400_composition_missing. Кожне DOCVALUE згенерованих скриптів — ім'я, яке справжнє відображення дає
    /// для рядка <c>F_&lt;X&gt;</c> шаблону.
    /// </summary>
    /// <remarks>Мутація: генератор без hse400_indicator (ключ F_…) — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public void Генератор_читає_DOCVALUE_іменами_показників_читача_HSE400()
    {
        var scripts = Path.Combine(FlertCatalogs.Example.Directory, FlertCatalog.ScriptsFolder);
        var references = Directory.GetFiles(scripts, "*.ecrs")
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(
                File.ReadAllText(f), "DOCVALUE\\(\"HSE400\", \"([^\"]+)\", \"([^\"]+)\"\\)"))
            .Select(m => (Table: m.Groups[1].Value, Row: m.Groups[2].Value))
            .Distinct()
            .ToList();
        Assert.NotEmpty(references);
        var wrong = new List<string>();
        foreach (var table in references.GroupBy(r => r.Table, StringComparer.Ordinal))
        {
            // Рядки шаблону F_<X> таблиці (у FG_Makat густина — F_Density_20; HMB має ще F_EMercaptanV2_mass — з нього читач
            // дає EMercaptan_mass, як стара система) → показники, які дає справжній читач HSE400.
            var keys = table.Select(r => table.Key == "FG_Makat" && r.Row == "Density20" ? "F_Density_20" : "F_" + r.Row).ToList();
            if (table.Key.Contains("HMB", StringComparison.Ordinal))
            {
                keys.Add("F_EMercaptanV2_mass");
            }

            var given = Ecr.Application.Registries.Hse400CompositionMapping.ToCompositionRows(
                    keys.Select(k => new Ecr.Application.Registries.Hse400DocumentCell(2026, 3, table.Key, k, 1m)),
                    new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [table.Key] = Ecr.Application.Registries.Hse400CompositionMapping.RawIndicators(table.Key, keys),
                    })
                .Select(r => r.Indicator)
                .ToHashSet(StringComparer.Ordinal);
            wrong.AddRange(table.Where(r => !given.Contains(r.Row))
                .Select(r => $"DOCVALUE(\"HSE400\", \"{table.Key}\", \"{r.Row}\"): reader gives [{string.Join(", ", given)}]"));
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    /// <summary>
    /// ✎ fx-fg-density-alias (копія live b71): опубліковані версії FLERT_CONT_FG / FLERT_INT_FG / FLERT_INT_FG_N2 (199/196/197) читають
    /// <c>DOCVALUE("HSE400", t, "F_Density20")</c> — ключі рядків шаблону старого генератора; версії незмінні. Той самий скрипт із
    /// ключами <c>F_…</c> рахує рівно те саме, що з іменами показників, і жоден рядок не відхилено (hse400_composition_missing).
    /// </summary>
    /// <remarks>Мутація: <c>PreparedSourceDocuments.Read</c> без псевдоніма <c>F_X → X</c> — червоне (кожен рядок відхилено).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task FG__опубліковані_версії_з_ключами_F__рахують_так_само_як_з_іменами_показників()
    {
        var legacy = LegacyCatalog();
        try
        {
            var parts = new[] { ContFgPart(1, 2, 3, 4, 7, 8), IntFgPart("Fuel gas"), IntFgPart("Nitrogen") };
            foreach (var part in parts)
            {
                var data = Data(Hse400(), part);
                var (canonical, canonicalRejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject(part.Code), part, data);
                var (aliased, aliasedRejected) = await FlertParityTests.RunAsync(legacy, legacy.Subjects.Single(s => s.Code == part.Code), part, data);

                Assert.Equal(0, canonicalRejected);
                Assert.True(aliasedRejected == 0, $"{part.Code}: {aliasedRejected} рядків відхилено зі скриптом на ключах F_");
                Assert.Equal(Snapshot(canonical), Snapshot(aliased));
                Assert.Contains(canonical, o => o.Values.Any(v => v.Value > 0));
            }
        }
        finally
        {
            Directory.Delete(legacy.Directory, recursive: true);
        }
    }

    /// <summary>
    /// ✎ fx-fg-density-alias: псевдонім <c>F_X</c> — лише для обчислення вже опублікованих версій. Публікація нової версії й далі
    /// знає лише імена показників (перелік читача HSE400): скрипт на ключах <c>F_…</c> відмовлено (expr.sourceRowUnknown).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public void FG__нова_версія_з_ключами_F__не_публікується()
    {
        var legacy = LegacyCatalog();
        try
        {
            var sources = new Ecr.Expressions.Binding.SourceTemplateCatalog(
            [
                new Ecr.Expressions.Binding.SourceTemplateShape(
                    "HSE400",
                    [.. Sulphur.Keys.Select(t => new Ecr.Expressions.Binding.SourceTableShape(t, ReaderIndicators(t)))]),
            ]);

            var canonical = Ecr.Application.Calculations.MethodologySourceChecks.Find(SourceCalls(FlertCatalogs.Example, "FLERT_INT_FG"), sources);
            var aliased = Ecr.Application.Calculations.MethodologySourceChecks.Find(SourceCalls(legacy, "FLERT_INT_FG"), sources);

            Assert.Empty(canonical);
            Assert.NotEmpty(aliased);
            Assert.All(aliased, f => Assert.Equal("expr.sourceRowUnknown", f.Diagnostic.MessageKey));
        }
        finally
        {
            Directory.Delete(legacy.Directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(2, "FG_Makat")]
    [InlineData(3, "FG_HMB")]
    [InlineData(4, "FG_Export")]
    [InlineData(7, "LPG_HMB")]
    [InlineData(8, "LPG_Internal")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task CONT_FG__тип_палива_читає_склад_своєї_таблиці_HSE400(int fuelType, string table)
    {
        var data = Data(Hse400());

        var internalGas = await ContFgAsync(data, fuelType: 1);
        var typed = await ContFgAsync(data, fuelType);

        // Густина однакова — SO2 відноситься рівно як сірка таблиць: тип палива читає СВОЮ таблицю, не FG_Internal.
        Assert.True(internalGas["EC_SO2_tonn"] > 0);
        Assert.Equal(Sulphur[table] / Sulphur["FG_Internal"], Math.Round(typed["EC_SO2_tonn"] / internalGas["EC_SO2_tonn"], 9));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task CONT_FG__FG_Makat_і_FG_Export_без_меркаптанів_у_HSE400__меркаптани_нуль(int fuelType)
    {
        var typed = await ContFgAsync(Data(Hse400()), fuelType);

        Assert.Equal(0m, typed["EC_C5H8S_tonn"]);
        Assert.Equal(0m, typed["EC_C4H10S_tonn"]);
        Assert.Equal(0m, typed["EC_CH4S_tonn"]);
        Assert.True(typed["EC_C2H6S_tonn"] > 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task INT_FG__склад_завжди_FG_Internal__дефект_D1_лишається()
    {
        var baseline = await IntFgAsync(Data(Hse400()));
        var otherTablesChanged = await IntFgAsync(Data(Hse400(scale: t => t == "FG_Internal" ? 1m : 10m)));
        var internalChanged = await IntFgAsync(Data(Hse400(scale: t => t == "FG_Internal" ? 2m : 1m)));

        Assert.Equal(baseline["EC_SO2_tonn"], otherTablesChanged["EC_SO2_tonn"]);
        Assert.Equal(2m, Math.Round(internalChanged["EC_SO2_tonn"] / baseline["EC_SO2_tonn"], 9));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task CONT_FG__невідомий_тип_палива_відхиляє_лише_свій_рядок()
    {
        var part = ContFgPart(1, 5, 2);

        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_CONT_FG"), part, Data(Hse400(), part));

        Assert.Equal(1, rejected);
        Assert.Equal(["SYN-1;NorthHpPurge", "SYN-3;NorthHpPurge"], outputs.Where(o => o.Values.Count > 0).Select(o => o.SourceRowKey).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// ✎ integ-flert-tox-fg-agr (AC-3): рядок TOX_FG колонки 1…6 читає склад СВОЄЇ таблиці HSE400, а не завжди FG_Internal. Густина
    /// кожної таблиці своя (1…6): розрахунок = об'єм × Density0 саме цієї таблиці, а Density20 рядка — та сама Density0 (навхрест).
    /// </summary>
    /// <remarks>Мутація: генератор читає FG_Internal для будь-якої колонки — червоне на п'яти таблицях.</remarks>
    [Theory]
    [InlineData("FG_Makat")]
    [InlineData("FG_HMB")]
    [InlineData("FG_Export")]
    [InlineData("FG_Internal")]
    [InlineData("LPG_HMB")]
    [InlineData("LPG_Internal")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public async Task TOX_FG__колонка_читає_склад_своєї_таблиці_HSE400(string table)
    {
        // HSE400 FG-тестів (густина 0.7 за 20 °C) + рядки TOX; Density0 кожної таблиці = її «сірка» 1…6.
        var hse400 = Hse400();
        hse400.AddRange(FlertSyntheticFixture.ToxHse400Rows.SelectMany(t => t.Value.Select(r => new SourceDocumentValue(
            3, t.Key, r, r == "Density0" ? Sulphur[t.Key] : 1m))));
        var part = ToxFgPart(table);

        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_TOX_FG"), part, Data(hse400, part));

        Assert.Equal(0, rejected);
        var values = Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
        Assert.Equal(1000m * Sulphur[table], values["CalculateMethodResult"]);
        Assert.Equal(Sulphur[table], values["Density20"]);   // навхрест: колонка Density20 = показник Density0
        Assert.Equal(0.7m, values["Density0"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task FG__місяць_без_HSE400_відхиляє_рядки__не_нулі()
    {
        foreach (var part in new[] { ContFgPart(1, 2), IntFgPart("Fuel gas"), IntFgPart("Nitrogen"), ToxFgPart("FG_Internal", "LPG_HMB"), ToxAgrPart() })
        {
            var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject(part.Code), part, Data(null, part));

            Assert.Equal(part.Rows.Count, rejected);
            Assert.All(outputs, o => Assert.Empty(o.Values));
        }
    }

    /// <summary>
    /// ✎ огляд C: рядок AVG читає всі шість таблиць HSE400 — без будь-якої з них (тут LPG_HMB) рядок відхилено, а не нулі/null.
    /// </summary>
    /// <remarks>Мутація: перевірка лише FG_Internal (як було) — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-4")]
    public async Task TOX_AGR__без_однієї_таблиці_HSE400_відхиляє_рядок()
    {
        // Синтетичний місяць (довідники потоків є): з повним HSE400 рядки AVG рахуються (паритет), без LPG_HMB — відхилено всі.
        var full = FlertSyntheticFixture.Build(FlertCatalogs.Example, "2025-07");
        var part = full.Subjects.Single(s => s.Code == "FLERT_TOX_AGR");
        var data = full with { Subjects = [part], Hse400 = [.. full.Hse400!.Where(v => v.Table != "LPG_HMB")] };

        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_TOX_AGR"), part, data);

        Assert.Equal(part.Rows.Count, rejected);
        Assert.All(outputs, o => Assert.Empty(o.Values));
    }

    // ─── Синтетичні входи ─────────────────────────────────────────────────────

    private static async Task<IReadOnlyDictionary<string, decimal>> ContFgAsync(FlertParityTests.FixtureData data, int fuelType)
    {
        var part = ContFgPart(fuelType);
        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_CONT_FG"), part, data with { Subjects = [part] });

        Assert.Equal(0, rejected);
        return Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyDictionary<string, decimal>> IntFgAsync(FlertParityTests.FixtureData data)
    {
        var part = IntFgPart("Fuel gas");
        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_INT_FG"), part, data with { Subjects = [part] });

        Assert.Equal(0, rejected);
        return Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
    }

    private static FlertSubject Subject(string code) => FlertCatalogs.Example.Subjects.Single(s => s.Code == code);

    /// <summary>Рядки CONT_FG: один на тип палива, ключі SYN-1…; об'єм 1000 за добу, вигаданий факел, продування.</summary>
    private static FlertParityTests.FixtureSubject ContFgPart(params int[] fuelTypes)
        => Part(
            "FLERT_CONT_FG",
            [.. fuelTypes.Select((t, i) => new Dictionary<string, string?>
            {
                ["EFID"] = $"SYN-{i + 1}",
                ["StartTime"] = "2026-03-09T00:00:00",
                ["DataForJoin"] = "NorthHpPurge",
                ["Category"] = "North - HP Flare",
                ["FlareUnitMode"] = "1",
                ["IsPilot"] = "0",
                ["FuelType"] = t.ToString(CultureInfo.InvariantCulture),
                ["Duration"] = "86400",
                ["Total"] = "1000",
            })]);

    /// <summary>Подія INT_FG (паливний газ або азот): доба, 500 одиниць об'єму, вигаданий LP-факел.</summary>
    private static FlertParityTests.FixtureSubject IntFgPart(string fluid)
        => Part(
            fluid == "Nitrogen" ? "FLERT_INT_FG_N2" : "FLERT_INT_FG",
            [new Dictionary<string, string?>
            {
                ["EFID"] = "SYN-1",
                ["StartTime"] = "2026-03-14T00:00:00",
                ["EndTime"] = "2026-03-15T00:00:00",
                ["Category"] = "South - LP Flare",
                ["CategoryFlare"] = "X2",
                ["Duration"] = "86400",
                ["Total"] = "500",
                ["Fluid"] = fluid,
                ["Stream"] = fluid == "Nitrogen" ? "Nitrogen" : "Line 1",
                ["FlareUnitMode"] = "2",
                ["IsPilot"] = "0",
            }]);

    /// <summary>Рядки TOX_FG: доба 2026-03-09, поїзд 1, Normal, SOR; одна колонка на таблицю, об'єм 1000.</summary>
    private static FlertParityTests.FixtureSubject ToxFgPart(params string[] tables)
        => Part(
            "FLERT_TOX_FG",
            [.. tables.Select((t, i) => new Dictionary<string, string?>
            {
                ["EFID"] = "SYN-TOX", ["Day"] = "2026-03-09T00:00:00", ["DayKey"] = "2026-03-09", ["Train"] = "Train 1", ["Mode"] = "Normal",
                ["Type"] = "SOR", ["Category"] = "TO1_Normal", ["Table"] = t, ["NumCol"] = (i + 1).ToString(CultureInfo.InvariantCulture),
                ["Volume"] = "1000", ["OperTime"] = "24", ["DataForJoin"] = $"Train 1;Normal;{t};",
            })]);

    /// <summary>Рядок AVG TOX_AGR (Normal, SOR): об'єми потоків — 1000, час — 24.</summary>
    private static FlertParityTests.FixtureSubject ToxAgrPart()
    {
        var row = new Dictionary<string, string?>
        {
            ["EFID"] = "SYN-TOX", ["Day"] = "2026-03-09T00:00:00", ["DayKey"] = "2026-03-09", ["Train"] = "Train 1", ["Mode"] = "Normal",
            ["Type"] = "SOR", ["Category"] = "TO1_Normal", ["NumCol"] = "11", ["DataForJoin"] = "Train 1;Normal;AVG;",
        };
        foreach (var column in Subject("FLERT_TOX_AGR").Columns.Where(c => !row.ContainsKey(c)))
        {
            row[column] = column.StartsWith("Sid_", StringComparison.Ordinal) ? "9301" : column.StartsWith("V_", StringComparison.Ordinal) ? "1000" : "24";
        }

        return Part("FLERT_TOX_AGR", [row]);
    }

    private static FlertParityTests.FixtureSubject Part(string code, IReadOnlyList<Dictionary<string, string?>> rows)
    {
        var columns = Subject(code).Columns;
        var types = columns
            .Select(c => c is "StartTime" or "EndTime" or "Day"
                ? "d"
                : decimal.TryParse(rows[0][c], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? "n" : "s")
            .ToList();
        return new FlertParityTests.FixtureSubject(
            code, columns, types, [.. rows.Select(r => (IReadOnlyList<string?>)[.. columns.Select(c => r[c])])],
            new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal));
    }

    /// <summary>
    /// HSE400 місяця: кожна таблиця — молекулярна маса 18, густина 0.7, меркаптани 0.01, H2S і загальна сірка = сірка таблиці
    /// (× <paramref name="scale"/>). FG_Makat і FG_Export — без рядків меркаптанів n-P/n-B/M, як шаблон HSE400 (генератор пише 0).
    /// </summary>
    private static List<SourceDocumentValue> Hse400(Func<string, decimal>? scale = null)
    {
        var values = new List<SourceDocumentValue>();
        foreach (var (table, sulphur) in Sulphur)
        {
            var k = scale?.Invoke(table) ?? 1m;
            foreach (var row in Indicators)
            {
                if (table is "FG_Makat" or "FG_Export" && row is "F_nPMercaptan_mass" or "F_nBMercaptan_mass" or "F_MMercaptan_mass")
                {
                    continue;
                }

                var value = row switch
                {
                    "F_MolecularWeight" => 18m,
                    "F_Density20" => 0.7m,
                    "F_H2S_mass" or "F_TotalSulphurContent" => sulphur * k,
                    _ => 0.01m,
                };
                // ✎ fx-shadow-stream-binding: під іменем показника, як віддає справжній читач HSE400 (Density20, H2S_mass).
                values.Add(new SourceDocumentValue(3, table, FlertSyntheticFixture.Indicator(table, row), value));
            }
        }

        return values;
    }

    private static FlertParityTests.FixtureData Data(IReadOnlyList<SourceDocumentValue>? hse400, params FlertParityTests.FixtureSubject[] parts)
        => new(Month, parts, hse400, []);

    /// <summary>
    /// Каталог-копія прикладу, скрипти якого читають HSE400 ключами рядків шаблону, як опубліковані на live версії 196/197/199
    /// (старий генератор до 3d3e159c9): <c>F_&lt;показник&gt;</c>, у FG_Makat густина — <c>F_Density_20</c>.
    /// </summary>
    private static FlertCatalog LegacyCatalog()
    {
        var dir = Directory.CreateTempSubdirectory("flert-legacy-").FullName;
        File.Copy(Path.Combine(FlertCatalogs.Example.Directory, FlertCatalog.SubjectsFile), Path.Combine(dir, FlertCatalog.SubjectsFile));
        Directory.CreateDirectory(Path.Combine(dir, FlertCatalog.ScriptsFolder));
        foreach (var script in Directory.GetFiles(Path.Combine(FlertCatalogs.Example.Directory, FlertCatalog.ScriptsFolder), "*.ecrs"))
        {
            var text = System.Text.RegularExpressions.Regex.Replace(
                File.ReadAllText(script),
                "DOCVALUE\\(\"HSE400\", \"([^\"]+)\", \"([^\"]+)\"\\)",
                m => $"DOCVALUE(\"HSE400\", \"{m.Groups[1].Value}\", \"F_{(m.Groups[1].Value == "FG_Makat" && m.Groups[2].Value == "Density20" ? "Density_20" : m.Groups[2].Value)}\")");
            File.WriteAllText(Path.Combine(dir, FlertCatalog.ScriptsFolder, Path.GetFileName(script)), text);
        }

        Assert.Contains("\"F_Density20\"", File.ReadAllText(Directory.GetFiles(Path.Combine(dir, FlertCatalog.ScriptsFolder), "FLERT_INT_FG@*.ecrs")[0]), StringComparison.Ordinal);
        return FlertCatalog.Load(dir);
    }

    /// <summary>Виходи прогону рядок за рядком (для порівняння двох версій скрипта).</summary>
    private static List<string> Snapshot(IEnumerable<CalculationOutput> outputs)
        => [.. outputs
            .OrderBy(o => o.SourceRowKey, StringComparer.Ordinal)
            .SelectMany(o => o.Values
                .OrderBy(v => v.OutputCode, StringComparer.Ordinal)
                .Select(v => string.Create(CultureInfo.InvariantCulture, $"{o.SourceRowKey}|{v.OutputCode}|{v.Value}")))];

    /// <summary>Показники таблиці, як їх дає перелік читача HSE400 (редактор і публікація) для рядків <c>F_…</c> шаблону.</summary>
    private static List<string> ReaderIndicators(string table)
    {
        var keys = Indicators.Select(r => table == "FG_Makat" && r == "F_Density20" ? "F_Density_20" : r).ToList();
        return [.. Ecr.Application.Registries.Hse400CompositionMapping.ToCompositionRows(
                keys.Select(k => new Ecr.Application.Registries.Hse400DocumentCell(2026, 3, table, k, 1m)),
                new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                {
                    [table] = Ecr.Application.Registries.Hse400CompositionMapping.RawIndicators(table, keys),
                })
            .Select(r => r.Indicator)];
    }

    /// <summary>Виклики DOCVALUE скрипта суб'єкта — так само, як їх бере перевірка публікації методології.</summary>
    private static List<(string Where, Ecr.Expressions.Ast.AstNode Root)> SourceCalls(FlertCatalog catalog, string code)
    {
        var text = File.ReadAllText(Directory.GetFiles(Path.Combine(catalog.Directory, FlertCatalog.ScriptsFolder), code + "@*.ecrs")[0]);
        var compiled = Ecr.Scripting.ScriptCompiler.Compile(text, new Ecr.Scripting.ScriptCompileOptions(Ecr.Domain.Enums.NumericMode.Legacy, false)).Script;
        Assert.NotNull(compiled);
        return [.. compiled!.SourceCalls.Select(c => ("script", c))];
    }
}
