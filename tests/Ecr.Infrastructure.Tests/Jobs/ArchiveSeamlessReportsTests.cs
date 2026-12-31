using System.Globalization;
using System.Text;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P5, §10.4, рішення П5/П10) — ПРИЙМАЛЬНИЙ: кожна вʼюха <c>rpt.*</c> (перелік — із
/// <c>sys.views</c>) і перегляд набору кожного виду джерела (<c>rpt.usp_PreviewDataset</c>, види 0–3) віддають для проєкту
/// ті самі рядки до перенесення року, після нього (різниця — лише <c>_IsArchived</c> / <c>IsArchived</c> = 1), після зміни
/// прив'язок методології (архівна гілка читає знімок, а не живі прив'язки) і після повернення (<c>_IsArchived</c> = 0).
/// Відбиток <c>arc.*</c> (<see cref="ArchiveFingerprint"/>) доводить: генератор і вʼюхи архіву не торкаються.
/// </summary>
/// <remarks>
/// <para>⚠ Свій рік (2041), якого не торкається жоден інший тест збірки; повернення — у <c>finally</c>.</para>
/// <para>
/// Мутації (P5, 15.12; кожна червона, потім повернута): прибрати архівну гілку стабільних вʼюх — червоний (рядків після
/// перенесення немає); архівна гілка з <c>_IsArchived</c> = 0 — червоний (позначка); генератор <c>_vN</c> без архівної
/// гілки — червоний; підстановки архівної гілки розгортаються в живі <c>calc.*</c>/<c>cfg.*</c> — червоний на кроці «зміна
/// прив'язки».
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveSeamlessReportsTests(SqlServerFixture sql)
{
    private const int Period = 204101;
    private static readonly DateTime Now = new(2041, 2, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Flags = ["_IsArchived", "IsArchived"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window П5/П10 (P5)")]
    public async Task Звіти_й_набори_до_перенесення_після_нього_після_зміни_прив_язки_і_після_повернення_ті_самі()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Period, Period);
        var kit = await ArrangeAsync();
        await SetClosedAsync();

        var before = await CaptureAsync(kit);
        AssertCovered(before, kit);
        Assert.All(before.Flags, f => Assert.Equal(0, f.Value));
        var fingerprint0 = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

        var restored = false;
        var bindingsChanged = false;
        await ArchiveAsync(kit.ProjectId);
        try
        {
            Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.TableInstance WHERE PeriodKey = {Period}"));
            var fingerprint1 = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            ArchiveFingerprint.AssertUnchanged(fingerprint0, fingerprint1, exceptYear: Period / 100);

            // 1. Після перенесення: ті самі рядки, позначка 1 у кожній вʼюсі з даними року.
            var archived = await CaptureAsync(kit);
            AssertSame(before, archived, "після перенесення");
            AssertFlags(archived, expected: 1, "після перенесення", kit);

            // 1a. The move has emptied doc.* and not closed its run yet: the year is in the archive already.
            await SetStatusAsync(kit.ProjectId, "ToArchive", "Running");
            var closing = await CaptureAsync(kit);
            AssertSame(before, closing, "the move did not close its run");
            AssertFlags(closing, expected: 1, "the move did not close its run", kit);
            await SetStatusAsync(kit.ProjectId, "ToArchive", "Completed");

            // 2. Прив'язки змінено наживо (інший вихід, вимкнена, нова з предикатом - інша форма rv), вʼюхи перегенеровано:
            //    архівна гілка читає знімок - рядки ті самі; генерація не торкається arc.*.
            await ChangeBindingsAsync(kit);
            bindingsChanged = true;
            await RegenerateAsync(kit);
            var changed = await CaptureAsync(kit);
            AssertSame(before, changed, "після зміни прив'язки");
            AssertFlags(changed, expected: 1, "після зміни прив'язки", kit);
            ArchiveFingerprint.AssertUnchanged(
                fingerprint1, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));

            // 3. Прив'язки як були, рік повернуто: ті самі рядки, позначка 0.
            await RevertBindingsAsync(kit);
            bindingsChanged = false;
            await RegenerateAsync(kit);

            // 3a. fx-archive-return-cut-off: the return copies in batches (instances, then rows, then cells). Whatever lies in doc.* when
            //     it stops, every view and data set shows what it showed before: the last completed transfer left the year in the archive.
            await StartReturnAsync(kit.ProjectId);
            await ExecuteAsync(CopyInstances);
            var instances = await CaptureAsync(kit);
            AssertSame(before, instances, "the return copied the instances only");
            AssertFlags(instances, expected: 1, "the return copied the instances only", kit);
            await ExecuteAsync(CopyRows);
            var rows = await CaptureAsync(kit);
            AssertSame(before, rows, "the return copied the rows, no cells yet");
            AssertFlags(rows, expected: 1, "the return copied the rows, no cells yet", kit);

            await RestoreAsync(kit.ProjectId);
            restored = true;

            // 3b. The return cleared the archive and stopped before it closed its run: the log still names the archive, which is empty.
            await SetStatusAsync(kit.ProjectId, "FromArchive", "Running");
            var unclosed = await CaptureAsync(kit);
            AssertSame(before, unclosed, "the return did not close its run");
            AssertFlags(unclosed, expected: 0, "the return did not close its run", kit);
            await SetStatusAsync(kit.ProjectId, "FromArchive", "Completed");
            await SetClosedAsync();
            var back = await CaptureAsync(kit);
            AssertSame(before, back, "після повернення");
            AssertFlags(back, expected: 0, "після повернення", kit);
            ArchiveFingerprint.AssertUnchanged(
                fingerprint0, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None), exceptYear: Period / 100);

            // 4. Archived a second time: the last completed transfer decides, not the first and not the return between them.
            restored = false;
            await ArchiveAsync(kit.ProjectId);
            var again = await CaptureAsync(kit);
            AssertSame(before, again, "archived again");
            AssertFlags(again, expected: 1, "archived again", kit);
        }
        finally
        {
            if (bindingsChanged)
            {
                await RevertBindingsAsync(kit);
                await RegenerateAsync(kit);
            }

            if (!restored)
            {
                await RestoreAsync(kit.ProjectId);
            }
        }
    }

    /// <summary>Знімок звітного шару для проєкту: вʼюха / перегляд набору → відсортовані рядки без позначки архіву.</summary>
    private sealed record Capture(SortedDictionary<string, string> Sources, Dictionary<string, int> Flags);

    private sealed record Kit(
        string Tag, int ProjectId, long DocumentId, int TemplateVersionId, int TableDefId, Dictionary<string, int> Col,
        int MethodologyId, int BindingA, int BindingB, int UserId, IReadOnlyList<(ReportDatasetSourceShape Shape, int RevisionId)> Datasets);

    private static void AssertCovered(Capture capture, Kit kit)
    {
        string[] Of(Func<string, bool> predicate) => capture.Sources.Keys.Where(predicate).ToArray();

        // Перелік охоплює всі види вʼюх: _vN, стабільна, «місяць — рядок», «факт за дозволом», набори, довга, стан рядка.
        Assert.NotEmpty(Of(k => k.StartsWith("view:", StringComparison.Ordinal) && k.Contains(kit.Tag, StringComparison.Ordinal)
                                                                               && k.Contains("_v1", StringComparison.Ordinal)));
        Assert.NotEmpty(Of(k => k.EndsWith("_m", StringComparison.Ordinal)));
        Assert.NotEmpty(Of(k => k.EndsWith("_p", StringComparison.Ordinal)));
        Assert.Contains("view:v_DocumentCells", capture.Sources.Keys);
        Assert.Contains("view:v_DocumentCellsByPermit", capture.Sources.Keys);
        Assert.Contains("view:v_CalculationRowStatus", capture.Sources.Keys);
        Assert.Contains("view:v_CalculationResult", capture.Sources.Keys);
        Assert.Equal(4, Of(k => k.StartsWith("preview:", StringComparison.Ordinal)).Length);
        Assert.Equal(4, Of(k => k.StartsWith("view:ds_", StringComparison.Ordinal)).Length);

        // Рядки є: числа методології (Calculated) у широких вʼюхах, рядок стану розрахунку, кожен вид набору (вʼюха набору над
        // потоком - без проєкту: її рядки видно лише в перегляді).
        foreach (var (key, rows) in capture.Sources)
        {
            if (key.StartsWith("preview:", StringComparison.Ordinal)
                || (key.StartsWith("view:ds_", StringComparison.Ordinal) && key != "view:ds_C" + kit.Tag)
                || key is "view:v_DocumentCells" or "view:v_CalculationRowStatus" or "view:v_DocumentCellsByPermit"
                || key.EndsWith("_m", StringComparison.Ordinal) || key.EndsWith("_p", StringComparison.Ordinal))
            {
                Assert.True(rows.Length > 0, $"{key}: рядків немає");
            }
        }
    }

    private static void AssertSame(Capture expected, Capture actual, string step)
    {
        Assert.Equal(expected.Sources.Keys.ToList(), actual.Sources.Keys.ToList());
        foreach (var (key, rows) in expected.Sources)
        {
            Assert.True(
                string.Equals(rows, actual.Sources[key], StringComparison.Ordinal),
                $"{step}: {key} різниться.{Environment.NewLine}до:{Environment.NewLine}{rows}{Environment.NewLine}"
                + $"після:{Environment.NewLine}{actual.Sources[key]}");
        }
    }

    private static void AssertFlags(Capture capture, int expected, string step, Kit kit)
    {
        // Позначка є в кожній вʼюсі з даними року (стабільна, _vN, _m, _p, довгі, стан рядка, набори, перегляди). Потік
        // розрахунку (вид 3) - не дані документів року: не переноситься, позначка 0 завжди.
        Assert.NotEmpty(capture.Flags);
        Assert.Equal(0, capture.Flags.GetValueOrDefault("preview:" + ReportDatasetSourceShape.CalcSubject, 0));
        foreach (var (key, value) in capture.Flags.Where(f => f.Key != "preview:" + ReportDatasetSourceShape.CalcSubject
                                                             && f.Key != "view:ds_C" + kit.Tag))
        {
            Assert.True(value == expected, $"{step}: {key} має позначку архіву {value}, очікувано {expected}");
        }
    }

    private async Task<Capture> CaptureAsync(Kit kit)
    {
        var sources = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var flags = new Dictionary<string, int>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();

        // Вʼюхи rpt.* з колонкою проєкту. Згенеровані вʼюхи ІНШИХ шаблонів/наборів (інші тести) - не цього проєкту, їх
        // рядків тут немає; вони відкидаються за текстом лише заради часу.
        var views = new List<(string Name, string Column)>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = """
                SELECT v.name, c.name
                  FROM sys.views AS v
                  JOIN sys.columns AS c ON c.object_id = v.object_id AND c.name IN (N'_ProjectId', N'ProjectId')
                 WHERE v.schema_id = SCHEMA_ID(N'rpt')
                   AND (CHARINDEX(@tag, v.name) > 0 OR CHARINDEX(@tag, OBJECT_DEFINITION(v.object_id)) > 0
                        OR (v.name NOT LIKE N'ds[_]%' AND v.name NOT LIKE N'cs[_]%' AND v.name NOT LIKE N'pt[_]%'
                            AND v.name NOT LIKE N'hdr[_]%' AND v.name NOT LIKE N'v[_]%[_]%[_]%'))
                 ORDER BY v.name;
                """;
            list.Parameters.AddWithValue("@tag", kit.Tag);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                views.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (name, column) in views)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM rpt.[{name}] WHERE [{column}] = @project";
            command.CommandTimeout = 300;
            command.Parameters.AddWithValue("@project", kit.ProjectId);
            var key = "view:" + name;
            try
            {
                await using var reader = await command.ExecuteReaderAsync();
                sources[key] = await RowsAsync(reader, key, flags);
            }
            catch (SqlException error)
            {
                // Зламана чужа вʼюха (видалений об'єкт) - той самий збій і до, і після; порівнюється номер помилки.
                sources[key] = "error " + error.Number.ToString(CultureInfo.InvariantCulture);
            }
        }

        await using var db = sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);
        foreach (var (shape, revisionId) in kit.Datasets)
        {
            var preview = await generator.PreviewAsync(revisionId, null, kit.ProjectId, null, null, null, top: 1000, default);
            var key = "preview:" + shape;
            var flag = preview.Columns.ToList().FindIndex(c => Flags.Contains(c, StringComparer.Ordinal));
            var lines = new List<string>();
            foreach (var row in preview.Rows)
            {
                lines.Add(Line(row.Where((_, i) => i != flag)));
                if (flag >= 0)
                {
                    Flag(flags, key, Convert.ToInt32(row[flag], CultureInfo.InvariantCulture));
                }
            }

            lines.Sort(StringComparer.Ordinal);
            sources[key] = string.Join(Environment.NewLine, lines);
        }

        return new Capture(sources, flags);
    }

    private static async Task<string> RowsAsync(SqlDataReader reader, string key, Dictionary<string, int> flags)
    {
        var flag = Enumerable.Range(0, reader.FieldCount).FirstOrDefault(i => Flags.Contains(reader.GetName(i), StringComparer.Ordinal), -1);
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            reader.GetValues(values!);
            lines.Add(Line(values.Where((_, i) => i != flag).Select(v => v is DBNull ? null : v)));
            if (flag >= 0)
            {
                Flag(flags, key, Convert.ToInt32(values[flag], CultureInfo.InvariantCulture));
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Позначка джерела: єдине значення на всіх рядках, інакше -1 (суміш гарячих і архівних рядків).</summary>
    private static void Flag(Dictionary<string, int> flags, string key, int value)
        => flags[key] = flags.TryGetValue(key, out var seen) && seen != value ? -1 : value;

    private static string Line(IEnumerable<object?> row)
    {
        var text = new StringBuilder();
        foreach (var value in row)
        {
            text.Append(value switch
            {
                null => "∅",
                decimal d => (d / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            }).Append('|');
        }

        return text.ToString();
    }

    private async Task<Kit> ArrangeAsync()
    {
        var tag = "ASR" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int projectId, versionId, tableId, userId;
        long documentId;
        Dictionary<string, int> col;
        long permitA, permitB;
        string permitType;
        await using (var db = sql.CreateContext())
        {
            // Тип дозволу й два дозволи (джерело «факт за дозволом» і шапка набору).
            var header = new RegistryDef(EcrCode.Create($"PRM_{tag}"), Name("permits"), isTemporal: true);
            db.RegistryDefs.Add(header);
            await db.SaveChangesAsync();
            permitType = $"PT{tag}";
            var type = new PermitTypeDef(EcrCode.Create(permitType), Name("permit"), PermitCategory.Air, header.Id);
            db.PermitTypeDefs.Add(type);
            await db.SaveChangesAsync();
            type.Publish(1, Now);
            var a = new RegistryEntry(header.Id, EcrCode.Create($"A{tag}"), Name("A"), 1, Now);
            var b = new RegistryEntry(header.Id, EcrCode.Create($"B{tag}"), Name("B"), 1, Now);
            db.RegistryEntries.AddRange(a, b);
            var user = new User($"u_{tag}".ToLowerInvariant(), "ASR", AuthProvider.Local);
            user.SetPassword("not-a-real-hash");
            db.Users.Add(user);
            await db.SaveChangesAsync();
            (permitA, permitB, userId) = (a.Id, b.Id, user.Id);

            // Шаблон: таблиця T - дозвіл рядка, введене число, дві Calculated (числа методології), місячна колонка і
            // місячна родина V_M02/V_M03 (вʼюха «місяць — рядок»).
            var template = new Template(EcrCode.Create(tag), Name(tag), 1, Now);
            db.Templates.Add(template);
            await db.SaveChangesAsync();
            var version = new TemplateVersion(template.Id, "1", 1, Now);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var t = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(t);
            await db.SaveChangesAsync();

            var cols = new Dictionary<string, ColumnDef>(StringComparer.Ordinal);
            var permit = new ColumnDef(t.Id, EcrCode.Create("PERMIT"), Name("PERMIT"), 1, CellDataType.Lookup);
            permit.SetLookup(header.Id);
            cols["PERMIT"] = permit;
            cols["Q"] = new ColumnDef(t.Id, EcrCode.Create("Q"), Name("Q"), 2, CellDataType.Decimal);
            cols["CALC"] = new ColumnDef(t.Id, EcrCode.Create("CALC"), Name("CALC"), 3, CellDataType.Calculated);
            cols["CALC2"] = new ColumnDef(t.Id, EcrCode.Create("CALC2"), Name("CALC2"), 4, CellDataType.Calculated);
            var m03 = new ColumnDef(t.Id, EcrCode.Create("M03"), Name("M03"), 5, CellDataType.Decimal);
            m03.SetMonth(true, 3);
            cols["M03"] = m03;
            foreach (byte m in new byte[] { 2, 3 })
            {
                var family = new ColumnDef(t.Id, EcrCode.Create($"V_M0{m}"), Name($"V_M0{m}"), 10 + m, CellDataType.Decimal);
                family.SetMonth(true, m);
                cols[$"V_M0{m}"] = family;
            }

            db.ColumnDefs.AddRange(cols.Values);
            await db.SaveChangesAsync();
            version.Publish(1, Now);
            await db.SaveChangesAsync();

            var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
            var project = new Project(
                EcrCode.Create("PRJ" + tag), Name(tag), new DateOnly(2041, 1, 1), new DateOnly(2041, 12, 31),
                version.Id, PeriodKind.Monthly, policyId, "Asia/Atyrau");
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            db.Periods.Add(new Period(project.Id, new PeriodKey(Period), 1, new DateOnly(2041, 1, 1), new DateOnly(2041, 1, 31)));
            var document = new Document(project.Id, "DOC" + tag, 1, Now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();

            (projectId, documentId, versionId, tableId) = (project.Id, document.Id, version.Id, t.Id);
            col = cols.ToDictionary(c => c.Key, c => c.Value.Id, StringComparer.Ordinal);
        }

        // Екземпляр, два рядки, комірки (Calculated - матеріалізоване значення, запасне до числа методології).
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var r1 = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        var r2 = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await using (var db = sql.CreateContext())
        {
            var key = new PeriodKey(Period);
            db.TableInstances.Add(new TableInstance(key, instanceId, documentId, tableId, Now));
            db.TableRows.Add(new TableRow(key, r1, instanceId, RowKey.Create("R1"), 1, Now));
            db.TableRows.Add(new TableRow(key, r2, instanceId, RowKey.Create("R2"), 2, Now));
            await db.SaveChangesAsync();
        }

        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueRegistryEntryId, IsCalculated, IsEmpty)
            VALUES ({Period}, {r1}, {col["PERMIT"]}, {tableId}, NULL, {permitA}, 0, 0),
                   ({Period}, {r2}, {col["PERMIT"]}, {tableId}, NULL, {permitB}, 0, 0),
                   ({Period}, {r1}, {col["Q"]}, {tableId}, 10.5, NULL, 0, 0),
                   ({Period}, {r2}, {col["Q"]}, {tableId}, 20.25, NULL, 0, 0),
                   ({Period}, {r1}, {col["CALC"]}, {tableId}, 0.5, NULL, 1, 0),
                   ({Period}, {r2}, {col["CALC2"]}, {tableId}, 0.75, NULL, 1, 0),
                   ({Period}, {r1}, {col["M03"]}, {tableId}, 12, NULL, 0, 0),
                   ({Period}, {r1}, {col["V_M02"]}, {tableId}, 4, NULL, 0, 0),
                   ({Period}, {r2}, {col["V_M03"]}, {tableId}, 9, NULL, 0, 0);
            """);
        // Методологія: CALC <- OUT_A, CALC2 <- OUT_B; прогін Current документа з результатами екземпляра і стан рядків.
        int methodologyId, bindingA, bindingB;
        await using (var db = sql.CreateContext())
        {
            var methodology = new Methodology(EcrCode.Create("M" + tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var mv = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(mv);
            var a = new CalculationBinding(tableId, col["CALC"], methodology.Id, "OUT_A", "{}");
            var b = new CalculationBinding(tableId, col["CALC2"], methodology.Id, "OUT_B", "{}");
            db.CalculationBindings.AddRange(a, b);
            await db.SaveChangesAsync();

            var run = new CalculationRun(projectId, Period, triggeredByUserId: null, Now, documentId);
            run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();

            var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            foreach (var (row, output, value) in new[] { ("R1", "OUT_A", 1.5m), ("R2", "OUT_A", 3m), ("R1", "OUT_B", 2.25m), ("R2", "OUT_B", 7m) })
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO calc.CalculationResult
                        (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                    VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {mv.Id}, {Period}, {documentId},
                            {row}, {output}, CAST({value} AS decimal(34,16)), {unit}, {instanceId})
                    """);
            }

            db.CalculationRowStatuses.Add(new CalculationRowStatus(run.Id, instanceId, "R1", methodology.Id, documentId, Period, RowCalculationReason.Counted));
            db.CalculationRowStatuses.Add(new CalculationRowStatus(run.Id, instanceId, "R2", methodology.Id, documentId, Period, RowCalculationReason.Counted));
            await db.SaveChangesAsync();
            (methodologyId, bindingA, bindingB) = (methodology.Id, a.Id, b.Id);
        }

        // Потік розрахунку (вид 3): рядок без проєкту - у перегляді будь-якого проєкту.
        var subjectCode = "CS" + tag;
        await using (var db = sql.CreateContext())
        {
            var source = new DataSource(EcrCode.Create("SRC" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, "VIEW_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            var subject = new CalcSubject(
                subjectCode, "Rows " + tag, source.Id, string.Empty, "EventId", "Start", null, CalcSubjectGrain.Event, null,
                new CalcSubjectStreamSettings(entity.Id, "EventId", null, null, null, "Loc", permitType, CalcSubjectUnpackKind.None, null, null, false, null));
            db.CalcSubjects.Add(subject);
            await db.SaveChangesAsync();
            db.CalcSubjectViewColumns.Add(new CalcSubjectViewColumn(subject.Id, 1, CalcSubjectViewColumnKind.Input, "Vol", "Volume", "Number", true));
            var start = new DateTime(2041, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            var row = new CalcSubjectSourceRow(subject.Id, "e1");
            var json = CalcSubjectValues.ToJson([new("EventId", "e1"), new("Loc", "L"), new("Vol", 12.5m), new("Start", start)]);
            row.Set("e1", start, Period, start, null, json, CalcSubjectValues.Hash(json), Now);
            db.CalcSubjectSourceRows.Add(row);
            await db.SaveChangesAsync();
            Assert.Contains(await new CalcSubjectViewGenerator(db).GenerateAsync(subject.Id, default), r => r.Action == "Created");
        }

        // Вʼюхи шаблону (_vN, стабільні, _m), довідників і по одному набору на вид джерела.
        string templateCode = tag;
        var datasets = new List<(ReportDatasetSourceShape, int)>();
        await using (var db = sql.CreateContext())
        {
            await new ReportViewGenerator(db).GenerateAsync(versionId, default);
            var generator = new ReportDatasetViewGenerator(db);
            await generator.GenerateRegistryViewsAsync(null, default);
            var keyColumn = (await generator.DescribeSourceAsync(templateCode, "S", "T", ReportDatasetSourceShape.MonthRows, default))
                .Columns.Single(c => c.Name.StartsWith("PERMIT", StringComparison.Ordinal) && c.Name.EndsWith("_Id", StringComparison.Ordinal)).Name;
            var permitJoin = new DatasetJoinSpec(
                "permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: permitType), [new(keyColumn, "_EntryId", null, DatasetJoinKey.AsOfPeriodEnd)]);

            foreach (var (shape, code, columns, source) in new (ReportDatasetSourceShape, string, DatasetColumnSpec[], DatasetSourceSpec)[]
                     {
                         (ReportDatasetSourceShape.Wide, "W" + tag,
                          [new("Q", ReportDatasetColumnKind.Number), new("Calc", ReportDatasetColumnKind.Number),
                           new("Calc2", ReportDatasetColumnKind.Number), new("Period", ReportDatasetColumnKind.Key)],
                          new DatasetSourceSpec(null, templateCode, "S", "T", ReportDatasetSourceShape.Wide, null, null, null, null, null,
                              new Dictionary<string, DatasetMapSpec>
                              {
                                  ["Q"] = new(ReportDatasetMapKind.Column, Column: "Q"),
                                  ["Calc"] = new(ReportDatasetMapKind.Column, Column: "CALC"),
                                  ["Calc2"] = new(ReportDatasetMapKind.Column, Column: "CALC2"),
                                  ["Period"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
                              })),
                         (ReportDatasetSourceShape.MonthRows, "M" + tag,
                          [new("V", ReportDatasetColumnKind.Number), new("Mon", ReportDatasetColumnKind.Key), new("PermitCode", ReportDatasetColumnKind.Text)],
                          new DatasetSourceSpec(null, templateCode, "S", "T", ReportDatasetSourceShape.MonthRows, null, null, null, null, null,
                              new Dictionary<string, DatasetMapSpec>
                              {
                                  ["V"] = new(ReportDatasetMapKind.Column, Column: "V"),
                                  ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
                                  ["PermitCode"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode", Join: "permit"),
                              },
                              [permitJoin])),
                         (ReportDatasetSourceShape.PermitFact, "P" + tag,
                          [new("Value", ReportDatasetColumnKind.Number), new("Col", ReportDatasetColumnKind.Text), new("Mon", ReportDatasetColumnKind.Key)],
                          new DatasetSourceSpec(null, templateCode, "S", "T", ReportDatasetSourceShape.PermitFact, null, null, null, null, null,
                              new Dictionary<string, DatasetMapSpec>
                              {
                                  ["Value"] = new(ReportDatasetMapKind.Column, Column: "Value"),
                                  ["Col"] = new(ReportDatasetMapKind.Column, Column: "ColumnCode"),
                                  ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
                              })),
                         (ReportDatasetSourceShape.CalcSubject, "C" + tag,
                          [new("Vol", ReportDatasetColumnKind.Number), new("Period", ReportDatasetColumnKind.Key)],
                          new DatasetSourceSpec("stream", string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject,
                              null, null, null, null, null,
                              new Dictionary<string, DatasetMapSpec>
                              {
                                  ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Volume"),
                                  ["Period"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
                              },
                              null,
                              subjectCode)),
                     })
            {
                var spec = new ReportDatasetSpec(ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, null, columns, [source]);
                var store = new ReportDatasetStore(db);
                var id = (await store.CreateAsync(spec, Now, default))!.Value;
                var draft = await store.GetDraftAsync(id, default);
                var published = await store.PublishDraftAsync(id, draft!.RowVersion, userId, "test", Now, default);
                Assert.NotNull(published);
                var result = Assert.Single(await generator.GenerateAsync(id, default));
                Assert.True(result.Action == "Created", $"{shape}: {result.Action}: {result.Warning}");
                datasets.Add((shape, published.RevisionId));
            }
        }

        return new Kit(tag, projectId, documentId, versionId, tableId, col, methodologyId, bindingA, bindingB, userId, datasets);
    }

    /// <summary>
    /// Прив'язки змінено наживо: CALC читає інший вихід, CALC2 - вимкнена, нова прив'язка CALC2 з предикатом (таблиця
    /// переходить на форму rv «на рядок»). Гаряча вʼюха дала б інші числа; архівна мусить лишитися на знімку.
    /// </summary>
    private Task ChangeBindingsAsync(Kit kit) => ExecuteAsync($$"""
        UPDATE cfg.CalculationBinding SET OutputCode = N'OUT_B' WHERE Id = {{kit.BindingA}};
        UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE Id = {{kit.BindingB}};
        INSERT INTO cfg.CalculationBinding (TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive)
        VALUES ({{kit.TableDefId}}, {{kit.Col["CALC2"]}}, {{kit.MethodologyId}}, N'OUT_A', N'{"{{kit.Col["Q"]}}":"10.5"}', 1);
        """);

    private Task RevertBindingsAsync(Kit kit) => ExecuteAsync($"""
        UPDATE cfg.CalculationBinding SET OutputCode = N'OUT_A' WHERE Id = {kit.BindingA};
        UPDATE cfg.CalculationBinding SET IsActive = 1 WHERE Id = {kit.BindingB};
        DELETE FROM cfg.CalculationBinding WHERE TableDefId = {kit.TableDefId} AND Id NOT IN ({kit.BindingA}, {kit.BindingB});
        """);

    private async Task RegenerateAsync(Kit kit)
    {
        await using var db = sql.CreateContext();
        await new ReportViewGenerator(db).GenerateAsync(kit.TemplateVersionId, default);
    }

    /// <summary>Стан проєкту «Архівний» до кожного знімка: вʼюха проєкту показує статус, а він - не дані року.</summary>
    private Task SetClosedAsync() => ExecuteAsync($"""
        UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
         WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
        """);

    /// <summary>Архівація так, як її виконує система (див. <c>RestoreYearTests.ArchiveAsync</c>).</summary>
    private async Task ArchiveAsync(int projectId)
    {
        await SetClosedAsync();
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};");
    }

    private static readonly string CopyInstances = $"""
        INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
        SELECT a.PeriodKey, a.Id, a.DocumentId, a.TableDefId, a.CreatedAt, a.ModifiedAt, a.SheetCopyId
          FROM arc.TableInstance AS a WHERE a.PeriodKey = {Period};
        """;

    private static readonly string CopyRows = $"""
        INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
        SELECT a.PeriodKey, a.Id, a.TableInstanceId, a.RowKey, a.RowDefId, a.Ordinal, a.IsDeleted, a.IsOrphaned, a.ModifiedAt
          FROM arc.TableRow AS a WHERE a.PeriodKey = {Period};
        """;

    /// <summary>The line the return writes first; a run that was cut off stays like this.</summary>
    private Task StartReturnAsync(int projectId) => ExecuteAsync($"""
        INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
        VALUES ({projectId}, N'FromArchive', {Period}, {Period}, SYSUTCDATETIME(), N'Running');
        """);

    private Task SetStatusAsync(int projectId, string direction, string status) => ExecuteAsync($"""
        UPDATE itg.ArchiveRun SET Status = N'{status}'
         WHERE Id = (SELECT MAX(r.Id) FROM itg.ArchiveRun AS r WHERE r.ProjectId = {projectId} AND r.Direction = N'{direction}');
        """);

    private Task RestoreAsync(int projectId)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};");

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
