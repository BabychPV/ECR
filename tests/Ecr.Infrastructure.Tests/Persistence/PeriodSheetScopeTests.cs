// tests/Ecr.Infrastructure.Tests/Persistence/PeriodSheetScopeTests.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ B2 L0 (B-1): правило «під яким <c>SheetDefId</c> живе стан рядка складу в періоді» (<see cref="PeriodSheetScope"/>) на
/// справжньому SQL Server — обидва вигляди (LINQ і текст SQL) дають той самий результат на кожному рядку й періоді.
/// </summary>
/// <remarks>
/// Світ: шаблон T — v1 (аркуші A, B, D), v2 (A, C, D видалений логічно); шкала T: v1 з 202601, v2 з 202603 (перенос
/// «з 03»); склад документа після переносу — A(v2), B(v1, зник у v2), C(v2, новий), D(v1). Другий документ — власного
/// шаблону T2 (гілка <c>doc.fn_TemplateVersionOf</c>), шкала T2: w1 з 202601, w2 з 202604.
/// Мутаційні докази: у <see cref="PeriodSheetScope.StateSheetDefIdExpression"/> прибрати <c>!sp.IsDeleted</c> — червоніє D за
/// 03; замінити гілку <c>TemplateVersionOf</c> на <c>VersionOf</c> — червоніє документ T2; у SQL-вигляді прибрати
/// <c>IsDeleted = 0</c> — червоніє паритет.
/// </remarks>
[Collection("SqlServer")]
public sealed class PeriodSheetScopeTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    private static readonly int[] Periods = [202512, 202601, 202602, 202603, 202604, 202612];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task LINQ_вигляд_дає_аркуш_версії_періоду_за_кодом_або_null_коли_аркуша_в_періоді_немає()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();

        var expected = new Dictionary<(long Row, int Period), int?>();
        foreach (var period in Periods)
        {
            var old = period < 202603;
            expected[(w.RowA, period)] = old ? w.A1 : w.A2;          // той самий код: версія періоду
            expected[(w.RowB, period)] = old ? w.B1 : null;          // прибраний у v2: у періодах ≥ X не рахується
            expected[(w.RowC, period)] = old ? null : w.C2;          // доданий у v2: у періодах < X не рахується
            expected[(w.RowD, period)] = old ? w.D1 : null;          // у v2 видалений логічно — теж «немає»
            expected[(w.RowT2, period)] = period < 202604 ? w.WA1 : w.WA2;   // власний шаблон документа — його шкала
        }

        foreach (var period in Periods)
        {
            var rows = await PeriodSheetScope.InPeriod(db, db.DocumentSheets.Where(s => w.DocumentIds.Contains(s.DocumentId)), period)
                .Select(r => new { r.Sheet.Id, r.PeriodKey, r.StateSheetDefId })
                .ToListAsync();
            Assert.Equal(5, rows.Count);
            foreach (var row in rows)
            {
                Assert.Equal(period, row.PeriodKey);
                Assert.True(
                    expected[(row.Id, period)] == row.StateSheetDefId,
                    $"рядок {row.Id}, період {period}: {row.StateSheetDefId}, очікувалось {expected[(row.Id, period)]}");
            }
        }

        // Версія періоду = версія рядка (без переносу): результат - сам SheetDefId рядка.
        var current = await PeriodSheetScope.InPeriod(db, db.DocumentSheets.Where(s => s.Id == w.RowA), 202612)
            .Select(r => new { r.Sheet.SheetDefId, r.StateSheetDefId })
            .SingleAsync();
        Assert.Equal(current.SheetDefId, current.StateSheetDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task SQL_вигляд_і_LINQ_вигляд_дають_той_самий_результат_з_параметром_і_з_колонкою_періоду()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var ids = string.Join(",", w.DocumentIds);

        // Колонка періоду (кілька періодів в одному запиті) проти InPeriods.
        var values = string.Join(",", Periods.Select(p => $"({p})"));
#pragma warning disable EF1003 // ідентифікатори документів і періоди — числа з тесту, не ввід користувача
        var viaSqlColumn = await db.Database.SqlQueryRaw<ScopeRow>(
                "SELECT s.Id AS RowId, p.PeriodKey AS PeriodKey, "
                + PeriodSheetScope.SqlStateSheetDefId("s", "d", "p.PeriodKey") + " AS StateSheetDefId "
                + "FROM doc.DocumentSheet s JOIN doc.Document d ON d.Id = s.DocumentId "
                + $"CROSS JOIN (VALUES {values}) AS p(PeriodKey) WHERE s.DocumentId IN ({ids})")
            .ToListAsync();
#pragma warning restore EF1003
        var periodKeys = Periods.ToList();
        var viaLinq = await PeriodSheetScope
            .InPeriods(db, db.DocumentSheets.Where(s => w.DocumentIds.Contains(s.DocumentId)), db.Periods
                .Where(p => p.ProjectId == w.ProjectId)
                .Select(p => p.PeriodKeyValue))
            .Select(r => new ScopeRow { RowId = r.Sheet.Id, PeriodKey = r.PeriodKey, StateSheetDefId = r.StateSheetDefId })
            .ToListAsync();

        Assert.Equal(5 * Periods.Length, viaSqlColumn.Count);
        Assert.Equal(Order(viaSqlColumn), Order(viaLinq));

        // Параметр періоду проти InPeriod.
        foreach (var period in Periods)
        {
#pragma warning disable EF1003 // див. вище
            var viaSqlParameter = await db.Database.SqlQueryRaw<ScopeRow>(
                    "SELECT s.Id AS RowId, @periodKey AS PeriodKey, "
                    + PeriodSheetScope.SqlStateSheetDefId("s", "d", "@periodKey") + " AS StateSheetDefId "
                    + $"FROM doc.DocumentSheet s JOIN doc.Document d ON d.Id = s.DocumentId WHERE s.DocumentId IN ({ids})",
                    new SqlParameter("@periodKey", period))
                .ToListAsync();
#pragma warning restore EF1003
            var viaInPeriod = await PeriodSheetScope
                .InPeriod(db, db.DocumentSheets.Where(s => w.DocumentIds.Contains(s.DocumentId)), period)
                .Select(r => new ScopeRow { RowId = r.Sheet.Id, PeriodKey = r.PeriodKey, StateSheetDefId = r.StateSheetDefId })
                .ToListAsync();
            Assert.Equal(Order(viaSqlParameter), Order(viaInPeriod));
            Assert.Equal(Order(viaSqlParameter), Order(viaSqlColumn.Where(r => r.PeriodKey == period)));
        }

        Assert.All(periodKeys, p => Assert.Contains(viaLinq, r => r.PeriodKey == p));
    }

    /// <summary>
    /// Типове використання ланки L1: з'єднання зі станом РІВНІСТЮ <c>a.SheetDefId == StateSheetDefId</c> — стан старого
    /// періоду знаходиться на аркуші СТАРОЇ версії, хоч рядок складу вже на новій.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Стан_старого_періоду_знаходиться_через_аркуш_періоду_а_рядок_без_аркуша_випадає()
    {
        var w = await ArrangeAsync();
        await using (var db0 = sql.CreateContext())
        {
            var february = new ApprovalState(w.Document1, w.A1, 202602);   // до переносу: стан на аркуші v1
            february.Submit(1, Now);
            february.Approve(1, Now.AddMinutes(1));
            var march = new ApprovalState(w.Document1, w.A2, 202603);      // після: на аркуші v2
            march.Submit(1, Now);
            db0.ApprovalStates.AddRange(february, march);
            await db0.SaveChangesAsync();
        }

        await using var db = sql.CreateContext();
        foreach (var (period, expected) in new[] { (202602, DocumentStatus.Approved), (202603, DocumentStatus.Submitted) })
        {
            var rows = await PeriodSheetScope
                .InPeriod(db, ApprovalSheetScope.InScope(db).Where(s => s.DocumentId == w.Document1), period)
                .Where(r => r.StateSheetDefId != null)
                .Select(r => new
                {
                    r.Sheet.Id,
                    Status = db.ApprovalStates
                        .Where(a => a.DocumentId == r.Sheet.DocumentId
                                    && a.SheetDefId == r.StateSheetDefId
                                    && a.PeriodKey == period
                                    && a.SheetCopyId == null)
                        .Select(a => (DocumentStatus?)a.Status)
                        .FirstOrDefault(),
                })
                .ToListAsync();

            Assert.Equal(expected, rows.Single(r => r.Id == w.RowA).Status);

            // За 02 рахуються A, B, D (C - ще немає); за 03 - A, C (B зник, D видалений у v2).
            var counted = period < 202603 ? new[] { w.RowA, w.RowB, w.RowD } : new[] { w.RowA, w.RowC };
            Assert.Equal(counted.Order().ToList(), rows.Select(r => r.Id).Order().ToList());
            Assert.All(rows.Where(r => r.Id != w.RowA), r => Assert.Null(r.Status));
        }
    }

    /// <summary>
    /// perf-doc-list-load: the set form (<see cref="PeriodSheetScope.SqlStateSheetRows"/>), used by the document list and the
    /// document card, gives the value of the rule for every composition row and period.
    /// </summary>
    /// <remarks>
    /// Guard against changing one form only: every branch of the rule has a row here and the expected values are named, so
    /// a change made in either form (or the same mistake in both) is red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Set_form_gives_the_same_sheet_as_the_rule_for_every_row_and_period()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (template, version, _) = await TemplateAsync(db, "PSX" + tag);
        var stranger = Sheet(db, version, "X" + tag);
        await db.SaveChangesAsync();

        // No row of the document is in the version of the period (it is the project's main template): own sheets stay.
        var notMoved = new Document(w.ProjectId, "NOTMOVED" + tag, 1, Now);
        notMoved.IncludeSheet(stranger.Id);

        // The only row found in the version is excluded from the document: it still counts, so the stranger is not in the period.
        var excluded = new Document(w.ProjectId, "EXCLUDED" + tag, 1, Now);
        excluded.IncludeSheet(w.A2);
        excluded.IncludeSheet(stranger.Id);

        // The template has no version in the project at all.
        var noVersion = new Document(w.ProjectId, "NOVERSION" + tag, 1, Now, template.Id);
        noVersion.IncludeSheet(stranger.Id);
        db.Documents.AddRange(notMoved, excluded, noVersion);
        await db.SaveChangesAsync();
        await db.DocumentSheets.Where(s => s.DocumentId == excluded.Id && s.SheetDefId == w.A2)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsIncluded, false));

        long[] ids = [.. w.DocumentIds, notMoved.Id, excluded.Id, noVersion.Id];
        var rows = await db.DocumentSheets.AsNoTracking().Where(s => s.DocumentId == notMoved.Id || s.DocumentId == excluded.Id
            || s.DocumentId == noVersion.Id).ToListAsync();
        long Row(Document d, int sheet) => rows.Single(r => r.DocumentId == d.Id && r.SheetDefId == sheet).Id;

        // The year form: all periods of the project at once (the strip of a year, the readiness for the archive, the campaign).
#pragma warning disable EF1003 // identifiers come from the test, not from a user
        var year = await db.Database.SqlQueryRaw<ScopeRow>(
                "SET NOCOUNT ON;\n" + PeriodSheetScope.SqlProjectVersionTable("@projectId")
                + "SELECT s.Id AS RowId, p.PeriodKey AS PeriodKey, "
                + PeriodSheetScope.SqlStateSheetDefIdYearTable("s", "d", "p.PeriodKey") + " AS StateSheetDefId "
                + "FROM doc.DocumentSheet s JOIN doc.Document d ON d.Id = s.DocumentId JOIN doc.Period p ON p.ProjectId = d.ProjectId "
                + $"WHERE s.DocumentId IN ({string.Join(",", ids)})",
                new SqlParameter("@projectId", w.ProjectId))
            .ToListAsync();
#pragma warning restore EF1003
        Assert.Equal(rows.Count + 5, year.Count / Periods.Length);

        foreach (var period in Periods)
        {
            var old = period < 202603;
            var expected = Order(new Dictionary<long, int?>
            {
                [w.RowA] = old ? w.A1 : w.A2,
                [w.RowB] = old ? w.B1 : null,
                [w.RowC] = old ? null : w.C2,
                [w.RowD] = old ? w.D1 : null,
                [w.RowT2] = period < 202604 ? w.WA1 : w.WA2,
                [Row(notMoved, stranger.Id)] = stranger.Id,
                [Row(excluded, w.A2)] = old ? w.A1 : w.A2,
                [Row(excluded, stranger.Id)] = null,
                [Row(noVersion, stranger.Id)] = stranger.Id,
            }.Select(e => new ScopeRow { RowId = e.Key, PeriodKey = period, StateSheetDefId = e.Value }));

#pragma warning disable EF1003 // identifiers come from the test, not from a user
            var set = await db.Database.SqlQueryRaw<ScopeRow>(
                    "SET NOCOUNT ON; DECLARE @docs TABLE (id bigint NOT NULL PRIMARY KEY);\n"
                    + $"INSERT INTO @docs (id) VALUES {string.Join(",", ids.Select(id => $"({id})"))};\n"
                    + $"DECLARE @period int = {period};\n"
                    + PeriodSheetScope.SqlMonthVersionTable("@period", "@docs")
                    + PeriodSheetScope.SqlSheetMapTable("@docs")
                    + "SELECT s.Id AS RowId, @period AS PeriodKey, s.StateSheetDefId FROM "
                    + PeriodSheetScope.SqlStateSheetRows("@docs") + " s")
                .ToListAsync();
            var perRow = await db.Database.SqlQueryRaw<ScopeRow>(
                    "SELECT s.Id AS RowId, @periodKey AS PeriodKey, "
                    + PeriodSheetScope.SqlStateSheetDefId("s", "d", "@periodKey") + " AS StateSheetDefId "
                    + $"FROM doc.DocumentSheet s JOIN doc.Document d ON d.Id = s.DocumentId WHERE s.DocumentId IN ({string.Join(",", ids)})",
                    new SqlParameter("@periodKey", period))
                .ToListAsync();
#pragma warning restore EF1003
            var rule = await PeriodSheetScope
                .InPeriod(db, db.DocumentSheets.Where(s => ids.Contains(s.DocumentId)), period)
                .Select(r => new ScopeRow { RowId = r.Sheet.Id, PeriodKey = r.PeriodKey, StateSheetDefId = r.StateSheetDefId })
                .ToListAsync();

            Assert.Equal(expected, Order(rule));
            Assert.Equal(expected, Order(perRow));
            Assert.Equal(expected, Order(set));
            Assert.Equal(expected, Order(year.Where(r => r.PeriodKey == period)));
        }
    }

    /// <summary>
    /// F304: a document moves to another version after the map of the year is made and before the cells are read. Its new sheet is not in the map; the cell
    /// must stay, or a year with work left would look ready for the archive.
    /// </summary>
    /// <remarks>Mutation: drop <c>OR NOT EXISTS (… @pssMapY pss_n …)</c> in <c>SqlStateSheetDefIdYearTable</c> - no sheet for these cells.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_sheet_that_came_after_the_map_of_the_year_keeps_its_cells()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (_, version, _) = await TemplateAsync(db, "PSM" + tag);
        var late = Sheet(db, version, "M" + tag);
        await db.SaveChangesAsync();

#pragma warning disable EF1003 // identifiers come from the test, not from a user
        var year = await db.Database.SqlQueryRaw<ScopeRow>(
                "SET NOCOUNT ON;\n" + PeriodSheetScope.SqlProjectVersionTable("@projectId")
                + $"UPDATE doc.DocumentSheet SET SheetDefId = {late.Id} WHERE Id = {w.RowB};\n"
                + "SELECT s.Id AS RowId, p.PeriodKey AS PeriodKey, "
                + PeriodSheetScope.SqlStateSheetDefIdYearTable("s", "d", "p.PeriodKey") + " AS StateSheetDefId "
                + "FROM doc.DocumentSheet s JOIN doc.Document d ON d.Id = s.DocumentId JOIN doc.Period p ON p.ProjectId = d.ProjectId "
                + $"WHERE s.Id = {w.RowB}",
                new SqlParameter("@projectId", w.ProjectId))
            .ToListAsync();
#pragma warning restore EF1003

        Assert.Equal(Periods.Length, year.Count);
        Assert.All(year, r => Assert.Equal(late.Id, r.StateSheetDefId));
    }

    /// <summary>
    /// The state of the calculation names the sheets a document has in a month by the version of that month, one month or several asked: the formulas of the
    /// month are of that version. An excluded sheet is not named, and a copy speaks through its original.
    /// </summary>
    /// <remarks>Mutation: the list as it is stored (<c>doc.DocumentSheet</c>) - the months before the move name the sheets of the new version.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-lost-formula-job")]
    public async Task The_state_of_the_calculation_names_the_sheets_of_the_version_of_its_month()
    {
        var w = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (_, version, _) = await TemplateAsync(db, "PSI" + tag);
        var stranger = Sheet(db, version, "X" + tag);
        await db.SaveChangesAsync();
        var notMoved = new Document(w.ProjectId, "KEEPS" + tag, 1, Now); // On no version of the project: it keeps its own sheet.
        notMoved.IncludeSheet(stranger.Id);
        db.Documents.Add(notMoved);
        await db.SaveChangesAsync();
        var store = new MethodologyStore(db);
        var document2 = w.DocumentIds.Single(id => id != w.Document1);

        await ExpectAsync(w.Document1, old: [w.A1, w.B1, w.D1], since: [w.A2, w.C2], move: 202603);
        await ExpectAsync(document2, old: [w.WA1], since: [w.WA2], move: 202604);
        await ExpectAsync(notMoved.Id, old: [stranger.Id], since: [stranger.Id], move: 202603);

        Assert.Equal(1, await db.DocumentSheets.Where(s => s.Id == w.RowC).ExecuteUpdateAsync(u => u.SetProperty(s => s.IsIncluded, false)));
        await ExpectAsync(w.Document1, old: [w.A1, w.B1, w.D1], since: [w.A2], move: 202603);

        async Task ExpectAsync(long document, int[] old, int[] since, int move)
        {
            var many = await store.GetCalculationFreshnessManyAsync(document, Periods, null, CancellationToken.None);
            foreach (var period in Periods)
            {
                var expected = (period < move ? old : since).Order().ToList();
                var one = await store.GetCalculationFreshnessAsync(document, period, null, CancellationToken.None);
                Assert.Equal(expected, one.IncludedSheets!.Order());
                Assert.Equal(expected, many[period].IncludedSheets!.Order());
            }
        }
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("@docs; DROP TABLE x")]
    [InlineData("")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public void Set_form_takes_only_a_table_variable(string table)
    {
        Assert.Throws<ArgumentException>(() => PeriodSheetScope.SqlMonthVersionTable("@period", table));
        Assert.Throws<ArgumentException>(() => PeriodSheetScope.SqlSheetMapTable(table));
        Assert.Throws<ArgumentException>(() => PeriodSheetScope.SqlStateSheetRows(table));
    }

    [Theory]
    [InlineData("s;", "d", "@periodKey")]
    [InlineData("s", "d d", "@periodKey")]
    [InlineData("pss_own", "d", "@periodKey")]
    [InlineData("s", "d", "1); DROP TABLE x;--")]
    [InlineData("s", "d", "")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "RPT-STABLE")]
    public void SQL_вигляд_відмовляє_на_псевдонімі_чи_виразі_періоду_що_не_є_простим_ідентифікатором(
        string sheet, string document, string period)
        => Assert.Throws<ArgumentException>(() => PeriodSheetScope.SqlStateSheetDefId(sheet, document, period));

    private static List<string> Order(IEnumerable<ScopeRow> rows)
        => [.. rows.Select(r => $"{r.RowId}/{r.PeriodKey}/{r.StateSheetDefId}").Order(StringComparer.Ordinal)];

    private async Task<World> ArrangeAsync()
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var (_, v1, v2) = await TemplateAsync(db, "PSS" + tag);
        var (template2, w1, w2) = await TemplateAsync(db, "PST" + tag);

        var a1 = Sheet(db, v1, "A" + tag);
        var b1 = Sheet(db, v1, "B" + tag);
        var d1 = Sheet(db, v1, "D" + tag);
        var a2 = Sheet(db, v2, "A" + tag);
        var c2 = Sheet(db, v2, "C" + tag);
        var d2 = Sheet(db, v2, "D" + tag);
        var wa1 = Sheet(db, w1, "A" + tag);
        var wa2 = Sheet(db, w2, "A" + tag);
        await db.SaveChangesAsync();
        d2.SoftDelete(1, Now);

        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        var project = new Project(
            EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2025, 12, 1), new DateOnly(2026, 12, 31),
            v2.Id, PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        foreach (var period in Periods)
        {
            var key = new PeriodKey(period);
            db.Periods.Add(new Period(project.Id, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));
        }

        db.ProjectTemplates.Add(new ProjectTemplate(project.Id, template2.Id, w2.Id));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202601, v1.Id),
            new ProjectTemplateVersion(project.Id, v1.TemplateId, 202603, v2.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202601, w1.Id),
            new ProjectTemplateVersion(project.Id, template2.Id, 202604, w2.Id));

        // Склад після переносу «з 03»: A, C — на v2; B (немає у v2) і D (видалений у v2) лишились на v1.
        var document1 = new Document(project.Id, "DOC1" + tag, 1, Now);
        document1.IncludeSheet(a2.Id);
        document1.IncludeSheet(b1.Id);
        document1.IncludeSheet(c2.Id);
        document1.IncludeSheet(d1.Id);
        var document2 = new Document(project.Id, "DOC2" + tag, 1, Now, template2.Id);
        document2.IncludeSheet(wa2.Id);
        db.Documents.AddRange(document1, document2);
        await db.SaveChangesAsync();

        var rows = await db.DocumentSheets.AsNoTracking()
            .Where(s => s.DocumentId == document1.Id || s.DocumentId == document2.Id)
            .ToDictionaryAsync(s => (s.DocumentId, s.SheetDefId), s => s.Id);

        return new World(
            project.Id, document1.Id, [document1.Id, document2.Id],
            a1.Id, b1.Id, d1.Id, a2.Id, c2.Id, wa1.Id, wa2.Id,
            rows[(document1.Id, a2.Id)], rows[(document1.Id, b1.Id)], rows[(document1.Id, c2.Id)], rows[(document1.Id, d1.Id)],
            rows[(document2.Id, wa2.Id)]);
    }

    private static async Task<(Template Template, TemplateVersion V1, TemplateVersion V2)> TemplateAsync(EcrDbContext db, string code)
    {
        var template = new Template(EcrCode.Create(code), Name(code), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var v1 = new TemplateVersion(template.Id, "1", 1, Now);
        db.TemplateVersions.Add(v1);
        await db.SaveChangesAsync();
        var v2 = new TemplateVersion(template.Id, "2", 1, Now, v1.Id);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync();
        return (template, v1, v2);
    }

    private static SheetDef Sheet(EcrDbContext db, TemplateVersion version, string code)
    {
        var sheet = new SheetDef(version.Id, EcrCode.Create(code), Name(code), 1);
        db.SheetDefs.Add(sheet);
        return sheet;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record World(
        int ProjectId, long Document1, long[] DocumentIds,
        int A1, int B1, int D1, int A2, int C2, int WA1, int WA2,
        long RowA, long RowB, long RowC, long RowD, long RowT2);

    /// <summary>Рядок порівняння двох виглядів (і результат сирого SQL).</summary>
    private sealed class ScopeRow
    {
        public long RowId { get; init; }

        public int PeriodKey { get; init; }

        public int? StateSheetDefId { get; init; }
    }
}
