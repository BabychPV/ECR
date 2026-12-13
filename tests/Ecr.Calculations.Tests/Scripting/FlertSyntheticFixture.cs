// tests/Ecr.Calculations.Tests/Scripting/FlertSyntheticFixture.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.MethodologyScriptMigration.Flaring;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// Синтетичний витяг паритету для CI (рішення людини 10.12): ЖОДНОГО походження від даних замовника — вигадані факели, потоки,
/// кейси, склади й HSE400, випадкові (з фіксованим зерном) об'єми; очікування рахуються ТУТ, незалежно від генератора, за
/// формулами вигаданого каталогу <c>tools/flert/example</c> (af_formulas.txt / af_constants.txt). Розбіжність = генератор переклав
/// формулу не так (вибір кейсу, частка аналізатора, таблиця HSE400 за типом палива, версія на дату, відхилення рядка).
/// </summary>
internal static class FlertSyntheticFixture
{
    /// <summary>Місяці синтетичного витягу: версія 2024 (зима) і версія 2025 (літо).</summary>
    public static readonly string[] Months = ["2024-11", "2025-07"];

    private static readonly string[] SgFlares = ["North - HP Flare", "North - LP Flare", "South - LP Flare"];

    /// <summary>Ex_SO2Factor вигаданого каталогу: факел → (до 2025, з 2025).</summary>
    private static readonly Dictionary<string, (double V2024, double V2025)> So2Factor = new(StringComparer.Ordinal)
    {
        ["North - HP Flare"] = (1.5, 1.75),
        ["North - LP Flare"] = (1.25, 1.5),
        ["South - LP Flare"] = (2, 2.25),
    };

    /// <summary>sourSplit вигаданого каталогу: потік → (до 2025, з 2025).</summary>
    private static readonly Dictionary<int, (double V2024, double V2025)> SourShare = new()
    {
        [9001] = (1, 1),
        [9101] = (0.5, 0.6),
        [9102] = (0.3, 0.25),
        [9103] = (0.2, 0.15),
    };

    /// <summary>Тип палива → таблиця HSE400 і слот густини (той самий розподіл, що <c>FUEL_TYPES</c> генератора).</summary>
    private static readonly Dictionary<int, (string Table, string Slot)> FuelTypes = new()
    {
        [1] = ("FG_Internal", "Internal"),
        [2] = ("FG_Makat", "Makat"),
        [3] = ("FG_HMB", "HMB"),
        [4] = ("FG_Export", "Export"),
        [7] = ("LPG_HMB", "HMB"),
        [8] = ("LPG_Internal", "Internal"),
    };

    private static readonly string[] Hse400Rows =
    [
        "F_MolecularWeight", "F_Density20", "F_H2S_mass", "F_EMercaptan_mass", "F_nPMercaptan_mass", "F_nBMercaptan_mass",
        "F_MMercaptan_mass", "F_TotalSulphurContent",
    ];

    /// <summary>Виходи FG старої таблиці (<c>FG_RESULT</c> генератора): азот дає всі, ненульові лише FG_Internal_tonn і FG_Total_tonn.</summary>
    private static readonly string[] FgResult =
    [
        "EC_NO2_tonn", "EC_NO_tonn", "EC_Soot_tonn", "EC_SO2_tonn", "EC_H2S_tonn", "EC_CO_tonn", "EC_CH4_tonn", "EC_C4H10S_tonn",
        "EC_CH4S_tonn", "EC_C5H8S_tonn", "EC_C2H6S_tonn", "EC_Wist_Wzv", "EC_Wist", "EC_Wzv", "EC_NO2_gsec", "EC_NO_gsec", "EC_Soot_gsec",
        "EC_SO2_gsec", "EC_H2S_gsec", "EC_CO_gsec", "EC_CH4_gsec", "EC_C4H10S_gsec", "EC_CH4S_gsec", "EC_C5H8S_gsec", "EC_C2H6S_gsec",
        "FG_Makat_tonn", "FG_HMB_tonn", "FG_Export_tonn", "FG_Internal_tonn", "FG_Total_tonn",
    ];

    /// <summary>Будує витяг місяця для суб'єктів каталогу.</summary>
    /// <param name="catalog">Вигаданий каталог (колонки суб'єктів).</param>
    /// <param name="month">Місяць <c>рррр-мм</c>.</param>
    public static FlertParityTests.FixtureData Build(FlertCatalog catalog, string month)
    {
        var first = DateOnly.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var random = new Random(first.DayNumber);
        var v2025 = first >= new DateOnly(2025, 1, 1);
        var registry = new Registry(random);
        var hse400 = Hse400(random, first.Month);
        var parts = new List<FlertParityTests.FixtureSubject>
        {
            IntSg(catalog, random, first, v2025, registry),
            IntFg(catalog, random, first, v2025, hse400, nitrogen: false),
            IntFg(catalog, random, first, v2025, hse400, nitrogen: true),
            ContSg(catalog, random, first, v2025, registry),
            ContFg(catalog, random, first, v2025, hse400),
            ToxSg(catalog, random, first, registry, monthly: false),
            ToxSg(catalog, random, first, registry, monthly: true),
        };
        ToxHse400(hse400, first);
        parts.Add(ToxFg(catalog, first, hse400, monthly: false));
        parts.Add(ToxFg(catalog, first, hse400, monthly: true));
        parts.Add(ToxAgr(catalog, first, hse400, registry, monthly: false));
        parts.Add(ToxAgr(catalog, first, hse400, registry, monthly: true));
        return new FlertParityTests.FixtureData(month, parts, hse400, registry.Entries);
    }

    // ─── SG: склад із довідників ─────────────────────────────────────────────

    private static FlertParityTests.FixtureSubject IntSg(FlertCatalog catalog, Random random, DateOnly first, bool v2025, Registry registry)
    {
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        (int Stream, string Case, int Onshore, bool Valid)[] kinds =
        [
            (9201, "Case A", 1, true), (9201, "Case B", 1, true), (9202, "Case A", 0, true),
            (9999, "Case A", 1, false),    // потоку немає — відхилено
            (9202, "Case Dry", 0, false),  // кейс без складу — відхилено
            (9201, "Case A", 0, false),    // потік є, але не офшорний — відхилено
        ];
        for (var i = 0; i < 18; i++)
        {
            var kind = i < kinds.Length ? kinds[i] : kinds[random.Next(3)];
            var end = first.ToDateTime(TimeOnly.MinValue).AddDays(random.Next(1, 27)).AddMinutes(random.Next(0, 1440));
            var duration = random.Next(600, 20000);
            var total = Amount(random, 50, 8000);
            var flare = SgFlares[random.Next(SgFlares.Length)];
            var mode = random.Next(1, 3);
            var key = $"EX-INT-SG-{i + 1:000}";
            rows.Add(new()
            {
                ["EFID"] = key, ["StartTime"] = end.AddSeconds(-duration), ["EndTime"] = end, ["Category"] = flare, ["CategoryFlare"] = "X1",
                ["Duration"] = duration, ["Total"] = total, ["StreamId"] = kind.Stream, ["CaseName"] = kind.Case,
                ["IsOnshore"] = kind.Onshore, ["FlareUnitMode"] = mode,
            });
            if (kind.Valid)
            {
                expected[key] = Sg(registry.Case(kind.Stream, kind.Case), kind.Onshore == 1, (double)total, flare, mode, v2025);
            }
        }

        return Part(catalog, "FLERT_INT_SG", rows, expected);
    }

    private static FlertParityTests.FixtureSubject ContSg(FlertCatalog catalog, Random random, DateOnly first, bool v2025, Registry registry)
    {
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        var season = first.Month is >= 4 and <= 9 ? "Summer Example" : "Winter Example";
        for (var day = 1; day <= 6; day++)
        {
            var start = first.ToDateTime(TimeOnly.MinValue).AddDays(day - 1);
            foreach (var (prop, flare, onshore, streams) in new[]
                     {
                         ("NorthLpSour", "North - LP Flare", 1, new[] { 9001 }),
                         ("SouthLpSour", "South - LP Flare", 0, new[] { 9101, 9102, 9103 }),
                     })
            {
                var total = Amount(random, 100, 20000);
                foreach (var stream in streams)
                {
                    var join = string.Create(CultureInfo.InvariantCulture, $"{prop} {stream}");
                    var efid = string.Create(CultureInfo.InvariantCulture, $"EX-DAY-{day:00}");
                    rows.Add(new()
                    {
                        ["EFID"] = efid, ["StartTime"] = start, ["DataForJoin"] = join, ["Prop"] = prop, ["Category"] = flare,
                        ["FlareUnitMode"] = 2, ["IsPilot"] = 0, ["IsOnshore"] = onshore, ["StreamId"] = stream, ["Duration"] = 86400,
                        ["Total"] = total,
                    });
                    var share = v2025 ? SourShare[stream].V2025 : SourShare[stream].V2024;
                    var gasCase = registry.Case(stream, onshore == 1 ? "SOR Example" : season);
                    expected[efid + ";" + join] = Sg(gasCase, onshore == 1, (double)total * share, flare, 2, v2025);
                }
            }
        }

        return Part(catalog, "FLERT_CONT_SG", rows, expected);
    }

    /// <summary>Формули SG вигаданого каталогу, переписані незалежно.</summary>
    private static Dictionary<string, decimal> Sg(Registry.GasCase gas, bool onshore, double total, string flare, int mode, bool v2025)
    {
        var molar = ((gas.Methane * 16) + (gas.Ethane * 30) + (gas.Co * 28) + (gas.H2S * 34)) / 100;
        var h2s = gas.H2S * 34 / 100 / molar;
        var density = onshore ? molar / 24.0 : molar / 24.0 * 293.15 / (gas.Temperature + 273.15);
        var so2 = v2025 ? So2Factor[flare].V2025 : So2Factor[flare].V2024;
        var co = onshore && mode == 1 ? 0.5 : 0.25;
        return Values(
            ("FCID", gas.LegacyId),
            ("Density", density),
            ("MolecularWeight", molar),
            ("H2S_mass", h2s * 100),
            ("EC_SO2_tonn", total * density * h2s * so2 / 1000),
            ("EC_CO_tonn", co * total * density / 1000));
    }

    // ─── TOX: термоокислювач, кислі потоки ───────────────────────────────────

    /// <summary>Ex_ToCO2Factor вигаданого каталогу за категорією TO&lt;цифра поїзда&gt;_&lt;режим&gt;.</summary>
    private static readonly Dictionary<string, double> ToCo2Factor = new(StringComparer.Ordinal)
    {
        ["TO1_Normal"] = 2.5, ["TO1_Bypass"] = 2.75, ["TO2_Normal"] = 3, ["TO2_Bypass"] = 3.25,
    };

    /// <summary>
    /// TOX_SG (день або місяць): потоки 9301 (звичайний), 9302 («481B»: H2S = 100 − решта; у Train 1 — 9304 «481A», D-601), 9303 (лише
    /// SOR-кейс — рядок EOR відхилено), 9999 (немає — відхилено). Склад з SOR-кейсу (L1), крім 481 — кейс свого типу (D-601);
    /// FCID_SG — кейс типу рядка.
    /// </summary>
    private static FlertParityTests.FixtureSubject ToxSg(FlertCatalog catalog, Random random, DateOnly first, Registry registry, bool monthly)
    {
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        (string Stream, int Id, int Train1Id)[] streams = [("S1", 9301, 9301), ("481X", 9302, 9304), ("S3", 9303, 9303), ("S9", 9999, 9999)];
        for (var day = 1; day <= (monthly ? 1 : 3); day++)
        {
            var date = first.AddDays(day - 1).ToDateTime(TimeOnly.MinValue);
            foreach (var (train, mode, type) in new[] { ("Train 1", "Normal", "SOR"), ("Train 2", "Bypass", "EOR"), ("Train 2", "Normal", "SOR") })
            {
                for (var n = 0; n < streams.Length; n++)
                {
                    var (label, sourceId, train1Id) = streams[n];
                    var id = train == "Train 1" ? train1Id : sourceId;   // D-601: колонка 481 у Train 1 — потік 481A
                    var is481 = label == "481X";
                    var stream = is481 && train == "Train 1" ? "481A" : label;
                    var volume = n == 0 && day == 1 ? 0m : Amount(random, 100, 90000);
                    var operTime = volume == 0 ? 0m : (monthly ? 600 : 24);
                    var join = $"{train};{mode};{stream};";
                    var category = $"TO{train[^1]}_{mode}";
                    var dayKey = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    rows.Add(new()
                    {
                        ["EFID"] = "EX-TOX-01", ["Day"] = date, ["DayKey"] = dayKey, ["Train"] = train, ["Mode"] = mode, ["Type"] = type,
                        ["Category"] = category, ["Stream"] = stream, ["StreamId"] = sourceId, ["StreamIdTrain1"] = train1Id, ["Is481"] = is481 ? 1 : 0,
                        ["NumCol"] = n + 7, ["Volume"] = volume, ["OperTime"] = operTime, ["DataForJoin"] = join,
                    });
                    if (id == 9999 || (id == 9303 && type == "EOR"))
                    {
                        continue;
                    }

                    var sor = registry.Case(id, is481 ? $"Unit {type} Example" : "Unit SOR Example");   // D-601: 481 — склад свого типу
                    var h2s = is481 ? 100 - (sor.Methane + sor.Ethane + sor.Co) : sor.H2S;
                    var molar = ((sor.Methane * 16) + (sor.Ethane * 30) + (sor.Co * 28) + (h2s * 34)) / 100;
                    var density = molar / 22.4;
                    var values = Values(
                        ("IsSour", 1), ("NumCol", n + 7), ("Volume", (double)volume), ("OperTime", (double)operTime),
                        ("FCID_SG", registry.Case(id, $"Unit {type} Example").LegacyId), ("MolecularWeight", molar), ("Density0", density),
                        ("H2S_mass", h2s * 34 / molar), ("CalculateMethodResult", (double)volume * density),
                        ("CO2_tonne", (double)volume * density * ToCo2Factor[category] / (type == "SOR" ? 1000 : 500)));
                    foreach (var component in ToxComponents)
                    {
                        values[component] = (decimal)(component switch
                        {
                            "Methane" => sor.Methane, "Ethane" => sor.Ethane, "CO" => sor.Co, "H2S" => h2s, _ => 0,
                        });
                    }

                    foreach (var zero in ToxZero)
                    {
                        values[zero] = 0;
                    }

                    expected[$"EX-TOX-01;{dayKey};{type};{join}"] = values;
                }
            }
        }

        return Part(catalog, monthly ? "FLERT_TOX_SG_M" : "FLERT_TOX_SG", rows, expected);
    }

    /// <summary>Склад рядка TOX_SG старої таблиці (<c>TOX_COMPONENTS</c> генератора) — усі колонки, ненульові лише вигадані 4.</summary>
    private static readonly string[] ToxComponents =
    [
        "Nitrogen", "CO2", "H2S", "Methane", "Ethane", "Propane", "IC4_1", "NC4_1", "IC5_1", "NC5_1", "C6_1", "Benzene", "C7_1", "Toluene",
        "C8_1", "pXylene", "EBenzene", "C9_1", "C10_1", "C11_1", "C12_1", "C13_1", "C14_1", "CN1_2", "CN2_2", "CN3_1", "MMercaptan",
        "EMercaptan", "nPMercaptan", "nBMercaptan", "CS2", "COS", "H2O", "SO2", "O2", "NH3", "H2", "Helium", "CO", "C2H7NO", "Sulfur",
        "C2H6S", "C2H6S2", "C3H8S2", "C4H10S2", "Methanol",
    ];

    /// <summary>Колонки, які CLR пише 0 у кислих рядках TOX (<c>TOX_SG_ZERO</c> генератора).</summary>
    private static readonly string[] ToxZero =
    [
        "MonthlyAvgNitrogen", "MonthlyAvgSO2", "TotalFlowStack", "EC_NO2_tonn", "EC_NO_tonn", "EC_SO2_tonn", "EC_CO_tonn", "EC_CH4_tonn",
        "EC_NO2_gsec", "EC_NO_gsec", "EC_SO2_gsec", "EC_CO_gsec", "EC_CH4_gsec",
    ];

    // ─── TOX: термоокислювач, паливний газ ────────────────────────────────────

    /// <summary>Таблиці HSE400 колонок 1…6 рядка TOX_FG (<c>TOX_FG_TABLES</c> генератора).</summary>
    internal static readonly string[] ToxFgTables = ["FG_Makat", "FG_HMB", "FG_Export", "FG_Internal", "LPG_HMB", "LPG_Internal"];

    /// <summary>Ex_ToNox вигаданого каталогу за категорією.</summary>
    private static readonly Dictionary<string, double> ToNox = new(StringComparer.Ordinal)
    {
        ["TO1_Normal"] = 80, ["TO1_Bypass"] = 200, ["TO2_Normal"] = 90, ["TO2_Bypass"] = 210,
    };

    /// <summary>Рядки HSE400, яких немає в FG-витягу, а TOX_FG копіює (той самий перелік, що hse400Tables вигаданого каталогу).</summary>
    internal static readonly Dictionary<string, string[]> ToxHse400Rows = new(StringComparer.Ordinal)
    {
        ["FG_Makat"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "NitrogenV2", "Methane", "CO2_mass", "TotalSumComposition"],
        ["FG_HMB"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "Methane", "CO2_mass", "TotalSumGasComposition"],
        ["FG_Export"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "NitrogenV2", "Methane", "TotalSumGasComposition"],
        ["FG_Internal"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "Nitrogen_V2", "H2S", "H2S_V2", "DimethilSulfide_V2", "Methane", "NC5_1", "C5_1", "CO2_mass", "TotalSumComposition"],
        ["LPG_HMB"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "Propane", "CO2_mass", "TotalSumGasComposition"],
        ["LPG_Internal"] = ["Density0", "GHGEmissionFactor", "Nitrogen", "Nitrogen_V2", "Propane", "DimethilSulfide_V2", "CO2_mass", "TotalSumComposition"],
    };

    /// <summary>Склад HSE400, який TOX_FG копіює в рядок: компоненти, суми, MW, густини, V*, маси, GHG (без Conc*, Sr і розрахунку).</summary>
    private static readonly string[] ToxFgCopied =
    [
        .. ToxComponents, "TotalSumComposition", "SumMCmHn", "SumNCmHn", "Summn4CmHn", "MolecularWeight", "Density0", "Density20", "Vwdg", "Vog",
        "VoH2O", "Vo", .. ToxComponents.Select(c => c + "_mass"), "TotalSumComposition_mass", "GHGEmissionFactor",
    ];

    /// <summary>Додає до HSE400 місяця рядки TOX (своє зерно: решта витягу не зсувається).</summary>
    private static void ToxHse400(List<SourceDocumentValue> hse400, DateOnly first)
    {
        var random = new Random(first.DayNumber + 400);
        foreach (var (table, rows) in ToxHse400Rows)
        {
            foreach (var row in rows)
            {
                var value = row switch
                {
                    "Density0" => Amount(random, 0.7m, 2m),
                    "GHGEmissionFactor" => Amount(random, 2.6m, 3m),
                    "TotalSumComposition" or "TotalSumGasComposition" => 100m,
                    _ => Amount(random, 0.001m, 90m),
                };
                hse400.Add(new SourceDocumentValue(first.Month, table, row, value));
            }
        }
    }

    /// <summary>
    /// TOX_FG (день або місяць): шість колонок паливного газу (кожна читає свою таблицю HSE400) і невідома «FG_Other» — відхилено.
    /// Перейменування CLR: *_Internal X_V2 → X, FG_Makat/FG_Export NitrogenV2 → Nitrogen, TotalSumGasComposition → TotalSumComposition,
    /// DimethilSulfide → C2H6S; Density0/Density20 у виході навхрест (рішення 31.07); формули читають незмінену Density0.
    /// </summary>
    private static FlertParityTests.FixtureSubject ToxFg(FlertCatalog catalog, DateOnly first, List<SourceDocumentValue> hse400, bool monthly)
    {
        var random = new Random(first.DayNumber + (monthly ? 2 : 1));
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        for (var day = 1; day <= (monthly ? 1 : 3); day++)
        {
            var date = first.AddDays(day - 1).ToDateTime(TimeOnly.MinValue);
            var dayKey = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var (train, mode, type) in new[] { ("Train 1", "Normal", "SOR"), ("Train 2", "Bypass", "EOR") })
            {
                var category = $"TO{train[^1]}_{mode}";
                foreach (var (table, n) in ToxFgTables.Append("FG_Other").Select((t, i) => (t, i + 1)))
                {
                    var volume = n % 2 == 0 && day == 1 ? 0m : Amount(random, 100, 30000);
                    var operTime = volume == 0 ? 0m : (monthly ? 600 : 24);
                    var join = $"{train};{mode};{table};";
                    rows.Add(new()
                    {
                        ["EFID"] = "EX-TOX-01", ["Day"] = date, ["DayKey"] = dayKey, ["Train"] = train, ["Mode"] = mode, ["Type"] = type,
                        ["Category"] = category, ["Table"] = table, ["NumCol"] = n, ["Volume"] = volume, ["OperTime"] = operTime, ["DataForJoin"] = join,
                    });
                    if (table == "FG_Other")
                    {
                        continue;
                    }

                    var density0 = (double)ToxFgRow(hse400, first.Month, table, "Density20");   // ім'я колонки навхрест → показник Density0
                    var mass = (double)volume * density0;
                    var values = Values(
                        ("IsSour", 0), ("NumCol", n), ("Volume", (double)volume), ("OperTime", (double)operTime), ("FCID_SG", 0), ("Sr", 0),
                        ("ConcNitrogenOxides", ToNox[category]), ("ConcCarbonMonoxide", 300), ("CalculateMethodResult", mass),
                        ("CO2_tonne", type == "SOR"
                            ? (mass / 1000 * Ghg()) + (mass / 1000 * (double)ToxFgRow(hse400, first.Month, table, "CO2_mass") / 100)
                            : mass / 500 * Ghg()));
                    foreach (var column in ToxFgCopied)
                    {
                        values[column] = ToxFgRow(hse400, first.Month, table, column);
                    }

                    foreach (var zero in ToxZero)
                    {
                        values[zero] = 0;
                    }

                    expected[$"EX-TOX-01;{dayKey};{type};{join}"] = values;

                    double Ghg() => (double)ToxFgRow(hse400, first.Month, table, "GHGEmissionFactor");
                }
            }
        }

        return Part(catalog, monthly ? "FLERT_TOX_FG_M" : "FLERT_TOX_FG", rows, expected);
    }

    // ─── TOX: термоокислювач, середньозважений рядок AVG ───────────────────────

    /// <summary>Потоки рядка AVG за режимом (<c>TOX_AGR_STREAMS</c> генератора) і вигаданий FLERT-потік кожного кислого.</summary>
    private static readonly Dictionary<string, string[]> ToxAgrStreams = new(StringComparer.Ordinal)
    {
        ["Normal"] = [.. ToxFgTables, "417", "453", "481", "14"],
        ["Bypass"] = [.. ToxFgTables, "453", "481", "14", "412", "415", "416"],
    };

    private static readonly Dictionary<string, int> ToxAgrStreamIds = new(StringComparer.Ordinal)
    {
        ["417"] = 9301, ["453"] = 9303, ["481"] = 9302, ["14"] = 9301, ["412"] = 9301, ["415"] = 9303, ["416"] = 9301,
    };

    /// <summary>
    /// TOX_AGR (день або місяць): рядок групи (EFID, день, поїзд, режим, тип) з об'ємами всіх потоків. Вигадані формули: Volume = Σ V,
    /// OperTime_Max = Max(OT), H2S/Methane = Σ склад·V / Volume (FG — своя таблиця HSE400, SG — SOR-кейс потоку, 481 — H2S = 100 − решта),
    /// ConcNitrogenOxides = Σ_FG Ex_ToNox·V / Volume, EC_SO2_gsec = H2S·Volume·Density20_FG_Internal / OperTime_Max / (1000 SOR, 500 EOR).
    /// Решта колонок — 0, як вихід без формули. Без HSE400 місяця — відхилено (FlertCompositionTests).
    /// </summary>
    private static FlertParityTests.FixtureSubject ToxAgr(
        FlertCatalog catalog, DateOnly first, List<SourceDocumentValue> hse400, Registry registry, bool monthly)
    {
        var random = new Random(first.DayNumber + (monthly ? 4 : 3));
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        string[] allColumns =
        [
            .. ToxFgCopied, "ConcNitrogenOxides", "ConcCarbonMonoxide", "Sr", "CalculateMethodResult", "CO2_tonne", .. ToxZero, "OperTime", "FCID_SG",
        ];
        var streams = ToxAgrStreams.Values.SelectMany(s => s).Distinct().ToList();
        for (var day = 1; day <= (monthly ? 1 : 3); day++)
        {
            var date = first.AddDays(day - 1).ToDateTime(TimeOnly.MinValue);
            var dayKey = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // Група Train 2 / Normal має і SOR, і EOR: CLR (General, !ContainsKey) кладе рядки SOR першими, тож AVG EOR читає об'єми SOR.
            foreach (var (train, mode, types) in new[] { ("Train 1", "Normal", new[] { "SOR" }), ("Train 2", "Bypass", ["EOR"]), ("Train 2", "Normal", ["SOR", "EOR"]) })
            {
                var category = $"TO{train[^1]}_{mode}";
                var join = $"{train};{mode};AVG;";
                var own = types.ToDictionary(t => t, _ => streams.ToDictionary(
                    s => s,
                    s => ToxAgrStreams[mode].Contains(s)
                        ? ((double)(s != "416" ? Amount(random, 100, 30000) : 0m), (double)random.Next(1, monthly ? 600 : 24))
                        : (0.0, 0.0)));
                foreach (var type in types)
                {
                    var hasSor = own.ContainsKey("SOR");
                    var row = new Dictionary<string, object?>
                    {
                        ["EFID"] = "EX-TOX-01", ["Day"] = date, ["DayKey"] = dayKey, ["Train"] = train, ["Mode"] = mode, ["Type"] = type,
                        ["Category"] = category, ["NumCol"] = mode == "Normal" ? 11 : 13, ["DataForJoin"] = join, ["HasSor"] = hasSor ? 1 : 0,
                    };
                    foreach (var (stream, id) in ToxAgrStreamIds)
                    {
                        row[$"Sid_{stream}"] = id;
                        if (stream == "481")
                        {
                            row["SidTrain1_481"] = 9304;   // D-601: 481A — потік колонки 481 у Train 1
                        }
                    }

                    foreach (var stream in streams)
                    {
                        row[$"V_{stream}"] = (decimal)own[type][stream].Item1;
                        row[$"OT_{stream}"] = (decimal)own[type][stream].Item2;
                        row[$"SV_{stream}"] = hasSor ? (decimal)own["SOR"][stream].Item1 : 0m;
                        row[$"SOT_{stream}"] = hasSor ? (decimal)own["SOR"][stream].Item2 : 0m;
                    }

                    rows.Add(row);
                    var win = own[hasSor ? "SOR" : type];   // перший ключ виграє: значення SOR, формули свого типу
                    double volume = 0, operTimeMax = 0, h2s = 0, methane = 0, nox = 0;
                    foreach (var stream in ToxAgrStreams[mode])
                    {
                        var (v, ot) = win[stream];
                        var (h, m) = ToxFgTables.Contains(stream)
                            ? ((double)ToxFgRow(hse400, first.Month, stream, "H2S"), (double)ToxFgRow(hse400, first.Month, stream, "Methane"))
                            : stream == "481"
                                // D-601: Train 1 — потік 481A; кейс — тип рядка, що виграв (SOR, якщо він є в групі)
                                ? StreamComposition(registry.Case(train == "Train 1" ? 9304 : 9302, $"Unit {(hasSor ? "SOR" : type)} Example"), true)
                                : StreamComposition(registry.Case(ToxAgrStreamIds[stream], "Unit SOR Example"), false);
                        volume += v;
                        operTimeMax = Math.Max(operTimeMax, ot);
                        h2s += h * v;
                        methane += m * v;
                        nox += ToxFgTables.Contains(stream) ? ToNox[category] * v : 0;
                    }

                    var values = allColumns.ToDictionary(c => c, _ => 0m, StringComparer.Ordinal);
                    values["IsSour"] = 2;
                    values["NumCol"] = mode == "Normal" ? 11 : 13;
                    values["Volume"] = (decimal)volume;
                    values["H2S"] = (decimal)(h2s / volume);
                    values["Methane"] = (decimal)(methane / volume);
                    values["ConcNitrogenOxides"] = (decimal)(nox / volume);
                    values["EC_SO2_gsec"] = (decimal)(h2s / volume * volume * (double)ToxFgRow(hse400, first.Month, "FG_Internal", "Density20")
                        / operTimeMax / (type == "SOR" ? 1000 : 500));
                    expected[$"EX-TOX-01;{dayKey};{type};{join}"] = values;
                }
            }
        }

        return Part(catalog, monthly ? "FLERT_TOX_AGR_M" : "FLERT_TOX_AGR", rows, expected);

        static (double H2S, double Methane) StreamComposition(Registry.GasCase sor, bool is481)
            => (is481 ? 100 - (sor.Methane + sor.Ethane + sor.Co) : sor.H2S, sor.Methane);
    }

    /// <summary>
    /// Звідки береться колонка рядка TOX_FG — ЯВНА таблиця, виписана з витягу legacy (рядки <c>CalcResult_FlaringThermaloxidizerDaily</c>
    /// IsSour = 0 проти <c>CalcResult_AirGasCompositions_HSE400</c>, 2026-03), а не правило генератора: помилка перейменування в
    /// генераторі дає тут червоне. Колонка поза таблицею — рядок HSE400 з тим самим іменем; немає рядка — 0, як стара система.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string[]>> ToxFgSource = new(StringComparer.Ordinal)
    {
        ["FG_Makat"] = new(StringComparer.Ordinal) { ["Nitrogen"] = ["NitrogenV2"] },
        ["FG_HMB"] = new(StringComparer.Ordinal) { ["TotalSumComposition"] = ["TotalSumGasComposition"] },
        ["FG_Export"] = new(StringComparer.Ordinal)
        {
            ["Nitrogen"] = ["NitrogenV2"], ["TotalSumComposition"] = ["TotalSumGasComposition"], ["NC5_1"] = ["NC5_1", "C5_1"],
            ["NC5_1_mass"] = ["NC5_1_mass", "C5_1_mass"],
        },
        ["FG_Internal"] = new(StringComparer.Ordinal)
        {
            ["Nitrogen"] = ["Nitrogen_V2"], ["H2S"] = ["H2S_V2"], ["COS"] = ["COS_V2"], ["MMercaptan"] = ["MMercaptan_V2"],
            ["EMercaptan"] = ["EMercaptan_V2"], ["nPMercaptan"] = ["nPMercaptan_V2"], ["nBMercaptan"] = ["nBMercaptan_V2"],
            ["C2H6S"] = ["DimethilSulfide_V2"], ["NC5_1"] = ["NC5_1", "C5_1"], ["NC5_1_mass"] = ["NC5_1_mass", "C5_1_mass"],
        },
        ["LPG_HMB"] = new(StringComparer.Ordinal) { ["TotalSumComposition"] = ["TotalSumGasComposition"] },
        ["LPG_Internal"] = new(StringComparer.Ordinal)
        {
            ["Nitrogen"] = ["Nitrogen_V2"], ["H2S"] = ["H2S_V2"], ["COS"] = ["COS_V2"], ["MMercaptan"] = ["MMercaptan_V2"],
            ["EMercaptan"] = ["EMercaptan_V2"], ["nPMercaptan"] = ["nPMercaptan_V2"], ["nBMercaptan"] = ["nBMercaptan_V2"],
            ["C2H6S"] = ["DimethilSulfide_V2"], ["NC5_1"] = ["NC5_1", "C5_1"], ["NC5_1_mass"] = ["NC5_1_mass", "C5_1_mass"],
        },
    };

    /// <summary>Спільне для всіх шести таблиць (той самий витяг): густини навхрест (рішення 31.07), DimethilSulfide → C2H6S, SumMNCmHn.</summary>
    private static readonly Dictionary<string, string[]> ToxFgSourceAll = new(StringComparer.Ordinal)
    {
        ["Density0"] = ["Density20"], ["Density20"] = ["Density0"], ["Summn4CmHn"] = ["SumMNCmHn"], ["C2H6S_mass"] = ["DimethilSulfide_mass"],
    };

    /// <summary>Значення колонки рядка TOX_FG зі своєї таблиці HSE400 за <see cref="ToxFgSource"/>.</summary>
    internal static decimal ToxFgRow(IReadOnlyList<SourceDocumentValue> hse400, int month, string table, string column)
    {
        var rows = ToxFgSource[table].GetValueOrDefault(column) ?? ToxFgSourceAll.GetValueOrDefault(column) ?? [column];
        return rows.Sum(r => hse400.FirstOrDefault(v => v.Month == month && v.Table == table && v.Row == r)?.Value ?? 0m);
    }

    // ─── FG: склад із HSE400 ─────────────────────────────────────────────────

    private static FlertParityTests.FixtureSubject IntFg(
        FlertCatalog catalog, Random random, DateOnly first, bool v2025, List<SourceDocumentValue> hse400, bool nitrogen)
    {
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        for (var i = 0; i < 8; i++)
        {
            var start = first.ToDateTime(TimeOnly.MinValue).AddDays(random.Next(0, 27)).AddMinutes(random.Next(0, 1440));
            var duration = random.Next(600, 20000);
            var total = Amount(random, 10, 3000);
            var key = $"EX-INT-{(nitrogen ? "N2" : "FG")}-{i + 1:000}";
            rows.Add(new()
            {
                ["EFID"] = key, ["StartTime"] = start, ["EndTime"] = start.AddSeconds(duration), ["Category"] = SgFlares[random.Next(SgFlares.Length)],
                ["CategoryFlare"] = "X2", ["Duration"] = duration, ["Total"] = total, ["Fluid"] = nitrogen ? "Nitrogen" : "Fuel gas",
                ["Stream"] = nitrogen ? "Nitrogen" : "Line 1", ["FlareUnitMode"] = random.Next(1, 3), ["IsPilot"] = 0,
            });

            // D1 відтворено навмисно: разові FG завжди читають FG_Internal.
            expected[key] = nitrogen
                ? Values([.. FgResult.Select(c => (c, c is "FG_Internal_tonn" or "FG_Total_tonn" ? (double)total * 1.25 / 1000 : 0.0))])
                : Fg(hse400, 1, (double)total, isPilot: false, v2025);
        }

        return Part(catalog, nitrogen ? "FLERT_INT_FG_N2" : "FLERT_INT_FG", rows, expected);
    }

    private static FlertParityTests.FixtureSubject ContFg(FlertCatalog catalog, Random random, DateOnly first, bool v2025, List<SourceDocumentValue> hse400)
    {
        var rows = new List<Dictionary<string, object?>>();
        var expected = new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal);
        var types = FuelTypes.Keys.ToArray();
        for (var day = 1; day <= 5; day++)
        {
            var start = first.ToDateTime(TimeOnly.MinValue).AddDays(day - 1);
            var efid = string.Create(CultureInfo.InvariantCulture, $"EX-FG-DAY-{day:00}");
            foreach (var (meter, flare, mode, pilot) in new[]
                     {
                         ("NorthHpPurge", "North - HP Flare", 1, 0), ("NorthHpPilot", "North - HP Flare", 1, 1),
                         ("SouthLpPurge", "South - LP Flare", 2, 0), ("SouthLpPilot", "South - LP Flare", 2, 1),
                     })
            {
                // День 1, лічильник 1 — невідомий тип палива 5: рядок відхилено, решта рахується.
                var fuelType = day == 1 && meter == "NorthHpPurge" ? 5 : types[random.Next(types.Length)];
                var total = Amount(random, 10, 900);
                rows.Add(new()
                {
                    ["EFID"] = efid, ["StartTime"] = start, ["DataForJoin"] = meter, ["Category"] = flare, ["FlareUnitMode"] = mode,
                    ["IsPilot"] = pilot, ["FuelType"] = fuelType, ["Duration"] = 86400, ["Total"] = total,
                });
                if (FuelTypes.ContainsKey(fuelType))
                {
                    expected[efid + ";" + meter] = Fg(hse400, fuelType, (double)total, pilot == 1, v2025);
                }
            }
        }

        return Part(catalog, "FLERT_CONT_FG", rows, expected);
    }

    /// <summary>Формули FG вигаданого каталогу, переписані незалежно; склад — таблиця HSE400 типу палива.</summary>
    private static Dictionary<string, decimal> Fg(List<SourceDocumentValue> hse400, int fuelType, double total, bool isPilot, bool v2025)
    {
        var (table, slot) = FuelTypes[fuelType];
        double Gas(string row)
            => (double)(hse400.SingleOrDefault(v => v.Table == table && v.Row == Indicator(table, row))?.Value ?? 0m);

        var density = Gas("F_Density20");
        double Ec(string row) => total * density * Gas(row) / 100000;
        double Tonn(string s) => s == slot ? total * density / 1000 : 0;
        var co = isPilot ? 0.75 : v2025 ? 0.625 : 0.5;
        return Values(
            ("EC_SO2_tonn", total * density * Gas("F_TotalSulphurContent") * 2 / 100000),
            ("EC_H2S_tonn", Ec("F_H2S_mass")),
            ("EC_C2H6S_tonn", Ec("F_EMercaptan_mass")),
            ("EC_C4H10S_tonn", Ec("F_nPMercaptan_mass")),
            ("EC_C5H8S_tonn", Ec("F_nBMercaptan_mass")),
            ("EC_CH4S_tonn", Ec("F_MMercaptan_mass")),
            ("EC_CO_tonn", co * total / 1000),
            ("FG_Makat_tonn", Tonn("Makat")),
            ("FG_HMB_tonn", Tonn("HMB")),
            ("FG_Export_tonn", Tonn("Export")),
            ("FG_Internal_tonn", Tonn("Internal")),
            ("FG_Total_tonn", total * density / 1000));
    }

    /// <summary>HSE400 місяця: шість вигаданих складів; FG_Makat і FG_Export — без меркаптанів n-P/n-B/M, як шаблон HSE400.</summary>
    private static List<SourceDocumentValue> Hse400(Random random, int month)
    {
        var values = new List<SourceDocumentValue>();
        foreach (var table in FuelTypes.Values.Select(t => t.Table))
        {
            foreach (var row in Hse400Rows)
            {
                if (table is "FG_Makat" or "FG_Export" && row is "F_nPMercaptan_mass" or "F_nBMercaptan_mass" or "F_MMercaptan_mass")
                {
                    continue;
                }

                var value = row switch
                {
                    "F_MolecularWeight" => Amount(random, 16, 25),
                    "F_Density20" => Amount(random, 0.6m, 0.9m),
                    "F_TotalSulphurContent" => Amount(random, 0.001m, 0.02m),
                    _ => Amount(random, 0.0001m, 0.005m),
                };
                values.Add(new SourceDocumentValue(month, table, Indicator(table, row), value));
            }
        }

        return values;
    }

    /// <summary>
    /// ✎ fx-shadow-stream-binding: ім'я, під яким читач HSE400 віддає DOCVALUE рядок шаблону <c>F_&lt;X&gt;</c> (без <c>F_</c>,
    /// <c>_20</c> → <c>20</c>; суфікса <c>_V2</c> FG-показники не мають — поруч немає рядка вводу з тим самим ім'ям). Фікстура з
    /// ключами <c>F_…</c> давала зелений паритет, а на live кожен FG-рядок відхилявся hse400_composition_missing; відповідність
    /// справжньому відображенню тримає FlertCompositionTests.Генератор_читає_DOCVALUE_іменами_показників_читача_HSE400.
    /// </summary>
    /// <param name="table">Таблиця HSE400 (не використовується: ім'я однакове для всіх FG-таблиць).</param>
    /// <param name="rowKey">Ключ рядка шаблону.</param>
    internal static string Indicator(string table, string rowKey)
    {
        _ = table;
        var name = rowKey.StartsWith("F_", StringComparison.Ordinal) ? rowKey[2..] : rowKey;
        return System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(name, "_20(?=$|_)", "20"), "_0(?=$|_)", "0");
    }

    // ─── Спільне ─────────────────────────────────────────────────────────────

    private static decimal Amount(Random random, decimal min, decimal max)
        => Math.Round(min + ((max - min) * (decimal)random.NextDouble()), 4);

    private static Dictionary<string, decimal> Values(params (string Code, double Value)[] values)
        => values.ToDictionary(v => v.Code, v => (decimal)v.Value, StringComparer.Ordinal);

    private static FlertParityTests.FixtureSubject Part(
        FlertCatalog catalog,
        string code,
        List<Dictionary<string, object?>> rows,
        Dictionary<string, IReadOnlyDictionary<string, decimal>> expected)
    {
        var columns = catalog.Subjects.Single(s => s.Code == code).Columns;
        var types = columns.Select(c => rows[0][c] switch
        {
            DateTime => "d",
            string => "s",
            _ => "n",
        }).ToList();
        return new FlertParityTests.FixtureSubject(
            code,
            columns,
            types,
            [.. rows.Select(r => (IReadOnlyList<string?>)[.. columns.Select(c => Text(r[c]))])],
            expected);
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    /// <summary>Вигадані довідники складу: потоки 9001…9202, кейси, склади; кейс «Case Dry» — без складу.</summary>
    private sealed class Registry
    {
        private readonly Dictionary<(int Stream, string Case), GasCase> cases = new();

        public Registry(Random random)
        {
            var from = new DateOnly(2024, 1, 1);
            string[] components = ["Methane", "Ethane", "CO", "H2S"];
            for (var i = 0; i < components.Length; i++)
            {
                Entries.Add(new(i + 1, "COMPONENT", components[i], null, null, new Dictionary<string, object?>()));
            }

            // TOX_SG читає весь склад (46 колонок): решта компонентів ECR є в довіднику, але без мольних часток — 0 (Id 5000+: не перетинаються з потоками 11…).
            foreach (var other in Ecr.Application.Registries.Flert.FlertCompositionSchema.Components.Except(components, StringComparer.Ordinal))
            {
                Entries.Add(new(5000 + Entries.Count, "COMPONENT", other, null, null, new Dictionary<string, object?>()));
            }

            var streams = new (int Legacy, bool Onshore, (string Name, double T)[] Cases)[]
            {
                (9001, true, [("SOR Example", 20)]),
                (9101, false, [("Summer Example", 28), ("Winter Example", 5)]),
                (9102, false, [("Summer Example", 27), ("Winter Example", 6)]),
                (9103, false, [("Summer Example", 29), ("Winter Example", 4)]),
                (9201, true, [("Case A", 15), ("Case B", 18)]),
                (9202, false, [("Case A", 25), ("Case Dry", 10)]),
                (9301, true, [("Unit SOR Example", 30), ("Unit EOR Example", 31)]),
                (9302, true, [("Unit SOR Example", 32), ("Unit EOR Example", 33)]),
                (9303, true, [("Unit SOR Example", 34)]),
                (9304, true, [("Unit SOR Example", 35), ("Unit EOR Example", 36)]),
            };
            long streamId = 10, caseId = 100, compositionId = 1000, legacyComposition = 500;
            foreach (var (legacy, onshore, list) in streams)
            {
                streamId++;
                Entries.Add(new(streamId, "STREAM", $"EX_S{legacy}", null, null, new Dictionary<string, object?>
                {
                    ["LEGACY_ID"] = (long)legacy, ["IS_ONSHORE"] = onshore,
                }));
                foreach (var (name, temperature) in list)
                {
                    caseId++;
                    legacyComposition++;
                    var dry = name == "Case Dry";
                    Entries.Add(new(caseId, "STREAM_CASE", $"EX_C{caseId}", from, null, new Dictionary<string, object?>
                    {
                        ["STREAM"] = streamId, ["CASE_NAME"] = name, ["T_C"] = temperature.ToString(CultureInfo.InvariantCulture),
                        ["NO_COMPOSITION"] = dry, ["LEGACY_COMPOSITION_ID"] = legacyComposition,
                    }));
                    var mol = new[] { Amount(random, 70, 90), Amount(random, 3, 15), Amount(random, 0, 2), Amount(random, 0.5m, 6) };
                    if (!dry)
                    {
                        for (var c = 0; c < mol.Length; c++)
                        {
                            compositionId++;
                            Entries.Add(new(compositionId, "GAS_COMPOSITION", $"EX_G{compositionId}", null, null, new Dictionary<string, object?>
                            {
                                ["CASE"] = caseId, ["COMPONENT"] = (long)(c + 1), ["MOL_PCT"] = mol[c].ToString(CultureInfo.InvariantCulture),
                            }));
                        }
                    }

                    cases[(legacy, name)] = new GasCase(legacyComposition, temperature, (double)mol[0], (double)mol[1], (double)mol[2], (double)mol[3]);
                }
            }
        }

        public List<FlertParityTests.FixtureEntry> Entries { get; } = [];

        public GasCase Case(int stream, string name) => cases[(stream, name)];

        public sealed record GasCase(double LegacyId, double Temperature, double Methane, double Ethane, double Co, double H2S);
    }
}
