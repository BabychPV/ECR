using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Відбиток записів довідників (<see cref="CalcSubjectStore.EntryFactsSql"/>, зовнішній фільтр — як у сховищі) — та сама семантика, що й до переходу
/// з <c>OUTER APPLY</c> на запис до агрегатів групуванням із фільтром довідників усередині (D1 п. 3; огляд L #1312).
/// </summary>
/// <remarks>
/// Еталон — дослівно старий запит (<see cref="ReferenceSql"/>). Дані покривають: <c>NULL</c>-вікна (запис, батько, запис ключа),
/// запис без жодного значення, значення з <c>NULL</c>, кілька значень ключа (перетин вікон), неактивний і непервинний ключі
/// (не враховуються), видалений запис, кілька довідників і незапитаний довідник (не повертається).
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectEntryFactsQueryTests(SqlServerFixture sql)
{
    /// <summary>Запит до lane/all1217-recalc-coalesce 10313d651 (OUTER APPLY на запис; фільтр довідників — зовні).</summary>
    private const string ReferenceSql = """
        SELECT CAST(e.Id AS bigint) AS EntryId, CAST(e.RegistryDefId AS int) AS RegistryDefId, e.Code, e.IsActive, e.IsDeleted, CAST(e.ParentEntryId AS bigint) AS ParentEntryId,
               e.ValidFrom, e.ValidTo, p.ValidFrom AS ParentFrom, p.ValidTo AS ParentTo, k.KeyFrom, k.KeyTo,
               CAST(ISNULL(v.Cnt, 0) AS bigint) AS ValueCount, CAST(ISNULL(v.Ticks, 0) AS bigint) AS ValueTicks,
               e.PeriodStart AS EntryChanged, p.PeriodStart AS ParentChanged, v.Changed AS ValueChanged, k.KeyChanged
          FROM dic.RegistryEntry e
          LEFT JOIN dic.RegistryEntry p ON p.Id = e.ParentEntryId
          OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt,
                              SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), x.PeriodStart)) AS Ticks,
                              MAX(x.PeriodStart) AS Changed
                         FROM dic.RegistryValue x
                        WHERE x.RegistryEntryId = e.Id) v
          OUTER APPLY (SELECT MAX(r.ValidFrom) AS KeyFrom, MIN(r.ValidTo) AS KeyTo, MAX(r.PeriodStart) AS KeyChanged
                         FROM dic.RegistryValue kv
                         JOIN cfg.RegistryKeyField kf ON kf.RegistryFieldDefId = kv.RegistryFieldDefId
                         JOIN cfg.RegistryKeyDef kd ON kd.Id = kf.RegistryKeyDefId
                                                   AND kd.RegistryDefId = e.RegistryDefId
                                                   AND kd.IsPrimary = 1 AND kd.IsActive = 1
                         JOIN dic.RegistryEntry r ON r.Id = kv.ValueRefEntryId
                        WHERE kv.RegistryEntryId = e.Id) k
         WHERE e.RegistryDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@ids) AS j)
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відбиток_записів_збігається_зі_старим_запитом_і_не_бере_незапитаних_довідників()
    {
        var seed = await SeedAsync();
        await using var db = sql.CreateContext();

        foreach (int[] ids in new[] { new[] { seed.A, seed.C }, new[] { seed.A, seed.B, seed.C, seed.D }, new[] { seed.C } })
        {
            var actual = (await QueryAsync(db, ids)).OrderBy(r => r.EntryId).ToList();
            var expected = (await db.Database
                    .SqlQueryRaw<CalcSubjectStore.EntryFactRow>(ReferenceSql, new SqlParameter("@ids", System.Text.Json.JsonSerializer.Serialize(ids)))
                    .ToListAsync())
                .OrderBy(r => r.EntryId).ToList();

            Assert.NotEmpty(expected);
            Assert.Equal(expected, actual);
            Assert.All(actual, r => Assert.Contains(r.RegistryDefId, ids));
        }

        // Явні очікування — щоб рівність еталону не була рівністю двох однаково хибних відповідей.
        var rows = (await QueryAsync(db, [seed.A, seed.C])).ToDictionary(r => r.Code);
        Assert.DoesNotContain(rows.Values, r => r.RegistryDefId == seed.D);

        var a1 = rows[seed.Tag + "a1"];
        Assert.Equal(3, a1.ValueCount);                       // ключ, неактивний ключ, число
        Assert.Equal(new DateOnly(2025, 1, 1), a1.KeyFrom);   // b3 — лише через неактивний/непервинний ключ: не звужує
        Assert.Equal(new DateOnly(2027, 1, 1), a1.KeyTo);
        Assert.Equal(new DateOnly(2026, 2, 1), a1.ParentFrom);
        Assert.Null(a1.ParentTo);

        var a2 = rows[seed.Tag + "a2"];                       // запис без значень
        Assert.Equal(0, a2.ValueCount);
        Assert.Equal(0, a2.ValueTicks);
        Assert.Null(a2.ValueChanged);
        Assert.Null(a2.KeyFrom);
        Assert.Null(a2.KeyChanged);

        var a3 = rows[seed.Tag + "a3"];                       // ключ на запис без меж; числове значення NULL теж рахується
        Assert.Equal(2, a3.ValueCount);
        Assert.Null(a3.KeyFrom);
        Assert.Null(a3.KeyTo);
        Assert.NotNull(a3.KeyChanged);

        var a4 = rows[seed.Tag + "a4"];                       // два поля складеного ключа — перетин вікон; видалений запис лишається
        Assert.True(a4.IsDeleted);
        Assert.Equal(new DateOnly(2026, 3, 1), a4.KeyFrom);
        Assert.Equal(new DateOnly(2026, 6, 1), a4.KeyTo);

        var c1 = rows[seed.Tag + "c1"];                       // інший довідник — свій первинний ключ
        Assert.Equal(new DateOnly(2026, 3, 1), c1.KeyFrom);
        Assert.Equal(1, c1.ValueCount);
    }

    /// <summary>Та сама композиція, що в <c>CalcSubjectStore.LoadEntryFactsAsync</c>.</summary>
    private static Task<List<CalcSubjectStore.EntryFactRow>> QueryAsync(EcrDbContext db, int[] ids) =>
        db.Database.SqlQuery<CalcSubjectStore.EntryFactRow>(CalcSubjectStore.EntryFactsSql(ids))
            .Where(r => ids.Contains(r.RegistryDefId))
            .ToListAsync();

    private sealed record Seed(string Tag, int A, int B, int C, int D);

    private async Task<Seed> SeedAsync()
    {
        var tag = "EF" + Guid.NewGuid().ToString("N")[..8] + "_";
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("@t", tag);
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @now datetime2(3) = SYSUTCDATETIME(), @n nvarchar(40) = N'{"uk":"t"}';
            DECLARE @A int, @B int, @C int, @D int, @fKey int, @fKey2 int, @fKey3 int, @fNum int, @cKey int, @dNum int, @kA int, @kA2 int, @kA3 int, @kC int;
            DECLARE @b1 int, @b2 int, @b3 int, @pa int, @a1 int, @a2 int, @a3 int, @a4 int, @c1 int, @d1 int;

            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (@t + N'A', @n); SET @A = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (@t + N'B', @n); SET @B = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (@t + N'C', @n); SET @C = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (@t + N'D', @n); SET @D = SCOPE_IDENTITY();

            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@A, N'KEY', @n, 5, 1); SET @fKey = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@A, N'KEY2', @n, 5, 2); SET @fKey2 = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@A, N'KEY3', @n, 5, 4); SET @fKey3 = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@A, N'NUM', @n, 1, 3); SET @fNum = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@C, N'KEY', @n, 5, 1); SET @cKey = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES (@D, N'NUM', @n, 1, 1); SET @dNum = SCOPE_IDENTITY();

            INSERT INTO cfg.RegistryKeyDef (RegistryDefId, Code, NameL10n, IsPrimary, IsActive, CreatedAt, CreatedByUserId) VALUES (@A, N'PK', @n, 1, 1, @now, 1); SET @kA = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryKeyDef (RegistryDefId, Code, NameL10n, IsPrimary, IsActive, CreatedAt, CreatedByUserId) VALUES (@A, N'OLD', @n, 1, 0, @now, 1); SET @kA2 = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryKeyDef (RegistryDefId, Code, NameL10n, IsPrimary, IsActive, CreatedAt, CreatedByUserId) VALUES (@A, N'ALT', @n, 0, 1, @now, 1); SET @kA3 = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryKeyDef (RegistryDefId, Code, NameL10n, IsPrimary, IsActive, CreatedAt, CreatedByUserId) VALUES (@C, N'PK', @n, 1, 1, @now, 1); SET @kC = SCOPE_IDENTITY();
            INSERT INTO cfg.RegistryKeyField (RegistryKeyDefId, Ordinal, RegistryFieldDefId) VALUES (@kA, 1, @fKey), (@kA, 2, @fKey3), (@kA2, 1, @fKey2), (@kA3, 1, @fKey2), (@kC, 1, @cKey);

            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@B, @t + N'b1', @n, '2025-01-01', '2027-01-01', @now, 1); SET @b1 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@B, @t + N'b2', @n, NULL, NULL, @now, 1); SET @b2 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@B, @t + N'b3', @n, '2026-03-01', '2026-06-01', @now, 1); SET @b3 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@A, @t + N'pa', @n, '2026-02-01', NULL, @now, 1); SET @pa = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, ParentEntryId, CreatedAt, CreatedByUserId) VALUES (@A, @t + N'a1', @n, '2025-06-01', '2026-12-01', @pa, @now, 1); SET @a1 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@A, @t + N'a2', @n, NULL, NULL, @now, 1); SET @a2 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, ValidFrom, ValidTo, CreatedAt, CreatedByUserId) VALUES (@A, @t + N'a3', @n, NULL, '2026-09-01', @now, 1); SET @a3 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsDeleted, CreatedAt, CreatedByUserId) VALUES (@A, @t + N'a4', @n, 1, @now, 1); SET @a4 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@C, @t + N'c1', @n, @now, 1); SET @c1 = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@C, @t + N'c2', @n, @now, 1);
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@D, @t + N'd1', @n, @now, 1); SET @d1 = SCOPE_IDENTITY();

            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueRefEntryId, ValueNumeric) VALUES
                (@a1, @fKey, @b1, NULL), (@a1, @fKey2, @b3, NULL), (@a1, @fNum, NULL, 1.5),
                (@a3, @fKey, @b2, NULL), (@a3, @fNum, NULL, NULL),
                (@a4, @fKey, @b1, NULL), (@a4, @fKey3, @b3, NULL),
                (@c1, @cKey, @b3, NULL),
                (@d1, @dNum, NULL, 7);

            SELECT @A, @B, @C, @D;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new Seed(tag, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }
}
