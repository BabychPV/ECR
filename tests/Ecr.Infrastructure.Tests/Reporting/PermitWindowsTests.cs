// tests/Ecr.Infrastructure.Tests/Reporting/PermitWindowsTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// CALC-PI PR-2a (integ-calc-pi-2 AC-2): <c>rpt.fn_PermitWindows(@PermitTypeCode, @FlagField)</c> дає ті самі вікна, що legacy
/// <c>Report_Air_Flarings_30X_Period</c>: <c>[ValidFrom, COALESCE(Actual_End_Date + 1, ValidTo))</c>, обрізання стартом наступного
/// дозволу з тим самим прапорцем, діри — «Unknown permit».
/// </summary>
/// <remarks>
/// ⚠ Власний тип дозволу на прогін (код <c>PW&lt;tag&gt;</c>) — спільна тестова база не підмішує чужі дозволи. Прапорці — довільні
/// Bool-поля шапки (<c>F_OVERLAP</c>, <c>F_OPEN</c>, <c>F_GAP</c>, <c>F_NONE</c>): функція не знає імен прапорців форм.
/// Мутації (докази, PR-2a): (1) у <c>windows</c> взяти <c>EndRaw</c> без обрізання <c>NextStart</c> — червоніє
/// «перекриття»; (2) прибрати другу гілку <c>UNION ALL</c> (діри між вікнами) — червоніє «діра»; (3) прибрати
/// <c>Actual_End_Date + 1</c> (лише <c>ValidTo</c>) — червоніє «фактичне закінчення».
/// </remarks>
[Collection("SqlServer")]
public sealed class PermitWindowsTests(SqlServerFixture sql)
{
    private static readonly DateOnly Min = new(1, 1, 1);
    private static readonly DateOnly Max = new(9999, 12, 31);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-2")]
    public async Task Перекриття_наступний_дозвіл_обрізає_попередній_а_поза_вікнами_Unknown_permit()
    {
        var kit = await ArrangeAsync();

        // Legacy: P1 видано раніше, діє весь 2026; P2 видано в червні, діє з 1 липня 2026 до кінця 2027 →
        // P1 обрізано 1 липня (LEAD(StartDate) ORDER BY Issue_Date).
        await PermitAsync(kit, "P1", new(2026, 1, 1), new(2027, 1, 1), issue: new(2025, 12, 1), flags: "F_OVERLAP");
        await PermitAsync(kit, "P2", new(2026, 7, 1), new(2028, 1, 1), issue: new(2026, 6, 1), flags: "F_OVERLAP");

        Assert.Equal(
            [
                Unknown(Min, new(2026, 1, 1)),
                Permit("P1", new(2026, 1, 1), new(2026, 7, 1)),
                Permit("P2", new(2026, 7, 1), new(2028, 1, 1)),
                Unknown(new(2028, 1, 1), Max),
            ],
            await WindowsAsync(kit, "F_OVERLAP"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-2")]
    public async Task Без_кінця_дозвіл_діє_до_кінця_осі()
    {
        var kit = await ArrangeAsync();
        await PermitAsync(kit, "P3", new(2026, 3, 1), validTo: null, issue: null, flags: "F_OPEN");

        Assert.Equal(
            [Unknown(Min, new(2026, 3, 1)), Permit("P3", new(2026, 3, 1), Max)],
            await WindowsAsync(kit, "F_OPEN"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-2")]
    public async Task Діра_між_дозволами_Unknown_permit_а_фактичне_закінчення_важить_більше_за_ValidTo()
    {
        var kit = await ArrangeAsync();

        // P4: ValidTo 2027-01-01, але фактично закінчився 31 березня (включно) → вікно до 1 квітня.
        // P5: з 1 червня. Квітень–травень — діра. P6 має інший прапорець і в це вікно не входить; P7 — прапорець = 0.
        await PermitAsync(kit, "P4", new(2026, 1, 1), new(2027, 1, 1), issue: new(2025, 11, 1), flags: "F_GAP",
            actualEnd: new(2026, 3, 31));
        await PermitAsync(kit, "P5", new(2026, 6, 1), new(2027, 1, 1), issue: new(2026, 5, 1), flags: "F_GAP");
        await PermitAsync(kit, "P6", new(2026, 4, 1), new(2026, 6, 1), issue: null, flags: "F_OPEN");
        await PermitAsync(kit, "P7", new(2026, 4, 1), new(2026, 6, 1), issue: null, flags: null);

        Assert.Equal(
            [
                Unknown(Min, new(2026, 1, 1)),
                Permit("P4", new(2026, 1, 1), new(2026, 4, 1)),
                Unknown(new(2026, 4, 1), new(2026, 6, 1)),
                Permit("P5", new(2026, 6, 1), new(2027, 1, 1)),
                Unknown(new(2027, 1, 1), Max),
            ],
            await WindowsAsync(kit, "F_GAP"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-2")]
    public async Task Без_дозволів_із_прапорцем_уся_вісь_Unknown_а_не_Bool_поле_нічого_не_дає()
    {
        var kit = await ArrangeAsync();
        await PermitAsync(kit, "P8", new(2026, 1, 1), new(2027, 1, 1), issue: null, flags: null);

        Assert.Equal([Unknown(Min, Max)], await WindowsAsync(kit, "F_NONE"));

        // Не Bool (Permit_Number — рядок) і неіснуюче поле — так само «дозволу немає» на всій осі, а не помилка.
        Assert.Equal([Unknown(Min, Max)], await WindowsAsync(kit, "Permit_Number"));
        Assert.Equal([Unknown(Min, Max)], await WindowsAsync(kit, "NO_SUCH_FIELD"));
    }

    // ── помічники ───────────────────────────────────────────────────────────────────────────────────────────────

    private sealed record Kit(string TypeCode, int HeaderDef, Dictionary<string, int> Field);

    private sealed record Window(string Label, bool IsUnknown, DateOnly From, DateOnly To);

    private Window Permit(string code, DateOnly from, DateOnly to) => new($"№ {code} {_tag}", false, from, to);

    private static Window Unknown(DateOnly from, DateOnly to) => new("Unknown permit", true, from, to);

    private async Task<Kit> ArrangeAsync()
    {
        await using var db = Context();
        var header = new RegistryDef(EcrCode.Create($"PRM_PW{_tag}"), Name("Header"), isTemporal: true);
        db.RegistryDefs.Add(header);
        await db.SaveChangesAsync();

        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordinal = 0;
        foreach (var (code, dataType) in new[]
                 {
                     ("Permit_Number", CellDataType.String), ("Issue_Date", CellDataType.Date),
                     ("Actual_End_Date", CellDataType.Date), ("F_OVERLAP", CellDataType.Bool), ("F_OPEN", CellDataType.Bool),
                     ("F_GAP", CellDataType.Bool), ("F_NONE", CellDataType.Bool),
                 })
        {
            var field = new RegistryFieldDef(header.Id, EcrCode.Create(code), Name(code), dataType, ++ordinal);
            field.AssignSystemRole(code switch
            {
                "Permit_Number" => "permit.number",
                "Issue_Date" => "permit.issueDate",
                "Actual_End_Date" => "permit.actualEnd",
                _ => null,
            });
            db.RegistryFieldDefs.Add(field);
            await db.SaveChangesAsync();
            fields[code] = field.Id;
        }

        var type = new PermitTypeDef(EcrCode.Create($"PW{_tag}"), Name("Windows"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        type.Publish(1, DateTime.UtcNow);
        await db.SaveChangesAsync();

        return new Kit(type.Code, header.Id, fields);
    }

    private async Task PermitAsync(
        Kit kit, string code, DateOnly validFrom, DateOnly? validTo, DateOnly? issue, string? flags, DateOnly? actualEnd = null)
    {
        await using var db = Context();
        var entry = new RegistryEntry(kit.HeaderDef, EcrCode.Create($"{code}_{_tag}"), Name(code), 1, DateTime.UtcNow);
        entry.SetValidity(validFrom, validTo);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();

        Set(db, entry, kit.Field["Permit_Number"], CellDataType.String, $"№ {code} {_tag}");
        if (issue is { } i)
        {
            Set(db, entry, kit.Field["Issue_Date"], CellDataType.Date, i);
        }

        if (actualEnd is { } a)
        {
            Set(db, entry, kit.Field["Actual_End_Date"], CellDataType.Date, a);
        }

        // Кожен Bool-прапорець явно: названий — 1, решта — 0 (як у дозволах із джерела: 0, а не «немає значення»).
        foreach (var flag in new[] { "F_OVERLAP", "F_OPEN", "F_GAP", "F_NONE" })
        {
            Set(db, entry, kit.Field[flag], CellDataType.Bool, flag == flags);
        }

        await db.SaveChangesAsync();
    }

    private static void Set(EcrDbContext db, RegistryEntry entry, int fieldId, CellDataType type, object? value)
    {
        var v = new RegistryValue(entry, fieldId);
        v.Set(type, value, null);
        db.RegistryValues.Add(v);
    }

    private async Task<List<Window>> WindowsAsync(Kit kit, string flag)
    {
        var list = new List<Window>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT PermitLabel, IsUnknown, ValidFrom, ValidTo, PermitId FROM rpt.fn_PermitWindows(@type, @flag) ORDER BY ValidFrom";
        command.Parameters.AddWithValue("@type", kit.TypeCode);
        command.Parameters.AddWithValue("@flag", flag);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var unknown = reader.GetBoolean(1);

            // Unknown — без дозволу; дозвіл — з Id запису.
            Assert.Equal(unknown, reader.IsDBNull(4));
            list.Add(new Window(
                reader.GetString(0), unknown, DateOnly.FromDateTime(reader.GetDateTime(2)), DateOnly.FromDateTime(reader.GetDateTime(3))));
        }

        return list;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
