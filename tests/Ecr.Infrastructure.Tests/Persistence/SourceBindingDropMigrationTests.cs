// tests/Ecr.Infrastructure.Tests/Persistence/SourceBindingDropMigrationTests.cs
using System.Globalization;
using System.Text;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ direct-ref-cleanup P4 (AC-3/AC-21): міграція, що знімає <c>cfg.DocumentSourceBinding</c> — fail-closed відмова на ЖИВИХ
/// версіях (одне визначення з остаточним видаленням довідника), перенесення налаштувань і станів прогонів, повтор без змін.
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): <c>References</c>: <c>Blocking</c> завжди 0 → «selected»/«published» червоні; у
/// <c>LiveMethodologyVersions</c> прибрати <c>99991231</c> → «openEnded» червоний; <c>BetterVersion</c> без порівняння дат →
/// «superseded» червоний; у <c>CopySettings</c>/<c>RewriteRunStates</c> порожній текст → тест переходу червоний; <c>LiveTemplateFormulas</c> без
/// <c>IsDeleted = 0</c> чи <c>ExecutableFormulaVersions</c> без рушія/<c>Kind</c>/імпорту → відповідний рядок червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "direct-ref-cleanup")]
public sealed class SourceBindingDropMigrationTests(SqlServerFixture sql)
{
    private const string BeforeMigration = "20261130104243_Hse400DirectReference";
    private const string Code = "LAND_HSE400_COMPOSITION";
    private const string Script = "output X : kg = REGFIELD(REGFIND(\"LAND_HSE400_COMPOSITION\", 1), \"VALUE\");";

    /// <summary>Усі гілки правила на одній базі: рядки сценарію прибираються після кожного.</summary>
    [Fact]
    public async Task Відмова_лише_на_живих_версіях()
    {
        var cs = await CreateDatabaseBeforeMigrationAsync("_P4A");
        await PrepareAsync(cs);

        // Без посилань — проходить.
        await AssertPassesAsync(cs, "порожня");

        // Шаблони: чернетка й виведена без проєкту — ні; опублікована; виведена на незаархівованому проєкті (і минулі періоди); архів — ні.
        await CaseAsync(cs, "draft template", false, () => TemplateAsync(cs, 0));
        await CaseAsync(cs, "deprecated template", false, () => TemplateAsync(cs, 2));
        await CaseAsync(cs, "published template", true, () => TemplateAsync(cs, 1));
        await CaseAsync(cs, "deprecated on project", true, async () => await ProjectAsync(cs, 1, await TemplateAsync(cs, 2)));
        await CaseAsync(cs, "deprecated on archived project", false, async () => await ProjectAsync(cs, 4, await TemplateAsync(cs, 2)));
        await CaseAsync(cs, "deprecated, past periods", true, async () =>
        {
            var version = await TemplateAsync(cs, 2);
            var project = await ProjectAsync(cs, 1, 0);
            await InsertAsync(cs, "doc.ProjectTemplateVersion", ("ProjectId", project), ("TemplateVersionId", version));
        });

        // Методології: чернетка — ні; найновіша чинна (open-ended) — так, навіть без періодів; замінена й не вибрана — ні.
        await CaseAsync(cs, "methodology draft", false, () => MethodologyAsync(cs, 1, "1.0", null, 0));
        await CaseAsync(cs, "openEnded", true, () => MethodologyAsync(cs, 1, "1.0", "2024-01-01", 1));
        await CaseAsync(cs, "superseded", false, async () =>
        {
            await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "2.0", "2024-01-05", 1, clean: true);
            await ProjectAsync(cs, 1, 0, "2026-01-31");
        });
        await CaseAsync(cs, "selected", true, async () =>
        {
            await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "2.0", "2026-02-01", 1, clean: true);
            await ProjectAsync(cs, 1, 0, "2026-01-31");
        });
        await CaseAsync(cs, "selected by an archived project only", false, async () =>
        {
            await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "2.0", "2026-02-01", 1, clean: true);
            await ProjectAsync(cs, 4, 0, "2026-01-31");
        });
        await CaseAsync(cs, "deprecated selected", true, async () =>
        {
            await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 2);
            await MethodologyAsync(cs, 1, "2.0", "2026-02-01", 1, clean: true);
            await ProjectAsync(cs, 1, 0, "2026-01-31");
        });

        // Прогін бере лише опубліковані: виведена новіша не рятує замінену опубліковану.
        await CaseAsync(cs, "published under a deprecated newer", true, async () =>
        {
            await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "2.0", "2024-01-05", 2, clean: true);
        });

        // Рівна дата: старший НОМЕР (1.10 > 1.9 — числами), а нерозбірний номер — fail-closed.
        await CaseAsync(cs, "same date, 1.9 loses to 1.10", false, async () =>
        {
            await MethodologyAsync(cs, 1, "1.9", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "1.10", "2024-01-04", 1, clean: true);
        });
        await CaseAsync(cs, "same date, 1.10 wins over 1.9", true, async () =>
        {
            await MethodologyAsync(cs, 1, "1.10", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "1.9", "2024-01-04", 1, clean: true);
        });
        await CaseAsync(cs, "same date, unparsable number", true, async () =>
        {
            await MethodologyAsync(cs, 1, "x", "2024-01-04", 1);
            await MethodologyAsync(cs, 1, "2.0", "2024-01-04", 1, clean: true);
        });

        // Рушій формул: формула з довідником — так; скриптова версія з лишками формул — ні.
        await CaseAsync(cs, "formula engine", true, () => FormulaMethodologyAsync(cs, 0));
        await CaseAsync(cs, "script engine with old formulas", false, () => FormulaMethodologyAsync(cs, 1));

        // Бібліотека чи імпортована методологія на скрипті: її рядки формул може рахувати імпортер на формулах — так.
        await CaseAsync(cs, "script library with old formulas", true, async () =>
        {
            await FormulaMethodologyAsync(cs, 1);
            await ExecuteAsync(cs, "UPDATE calc.Methodology SET Kind = 2 WHERE Code = N'MF'");
        });
        await CaseAsync(cs, "imported script methodology with old formulas", true, async () =>
        {
            await FormulaMethodologyAsync(cs, 1);
            await ExecuteAsync(cs, "INSERT INTO calc.MethodologyImport (MethodologyVersionId, ImportedMethodologyId) SELECT 0, Id FROM calc.Methodology WHERE Code = N'MF'");
        });

        // Видалена формула опублікованої версії — ні; поруч із нею жива — так.
        await CaseAsync(cs, "deleted formula of a published template", false, async () =>
        {
            await TemplateAsync(cs, 1);
            await ExecuteAsync(cs, "UPDATE cfg.FormulaDef SET IsDeleted = 1");
        });
        await CaseAsync(cs, "deleted and live formulas of a published template", true, async () =>
        {
            await TemplateAsync(cs, 1);
            await ExecuteAsync(cs, "UPDATE cfg.FormulaDef SET IsDeleted = 1");
            await InsertAsync(
                cs, "cfg.FormulaDef", ("TableDefId", int.Parse(await ScalarAsync(cs, "SELECT MAX(Id) FROM cfg.TableDef"), CultureInfo.InvariantCulture)),
                ("Expression", $"REGFIELD(REGFIND('{Code}', 1), 'VALUE')"));
        });
    }

    [Fact]
    public async Task Відмова_нічого_не_змінює_а_після_заміни_перехід_переносить_налаштування_і_повтор_без_змін()
    {
        var cs = await CreateDatabaseBeforeMigrationAsync("_P4B");
        await PrepareAsync(cs);
        var source = await InsertAsync(cs, "cfg.Template", ("Code", "P4_HSE400"), ("SourceState", 0), ("SourcePolicy", 0));
        var registry = await InsertAsync(cs, "cfg.RegistryDef", ("Code", Code));
        var binding = await InsertAsync(
            cs, "cfg.DocumentSourceBinding", ("Code", "HSE400_LAND_COMPOSITION"), ("SourceTemplateId", source), ("RegistryDefId", registry),
            ("MappingKind", 1), ("Policy", 2), ("SourceState", 1), ("ReadFromDocument", 1), ("RecalculateDependents", 0),
            ("UpdatedAt", "2026-11-20T08:00:00"));
        var run = await InsertAsync(
            cs, "calc.CalculationRun", ("SourceStateJson", $$"""{"{{binding}}:98:202603":"abc","t7:1:202601":"z"}"""));
        var unknown = await InsertAsync(cs, "calc.CalculationRun", ("SourceStateJson", "?"));
        await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);

        // Відмова обома шляхами: таблиця, стовпець і рядки — як були.
        foreach (var run1 in new Func<Task>[] { () => RunIdempotentScriptAsync(cs), () => MigrateAsync(cs, null) })
        {
            var error = FindSql(await Record.ExceptionAsync(run1));
            Assert.Equal(SourceBindingDropSql.RefusalNumber, error?.Number);
            Assert.Contains("methodology version M1 v1.0", error!.Message, StringComparison.Ordinal);
        }

        Assert.Equal("1", await ScalarAsync(cs, "SELECT COUNT(*) FROM cfg.DocumentSourceBinding"));
        Assert.Equal(string.Empty, await ScalarAsync(cs, "SELECT COL_LENGTH('cfg.Template', 'SourceStateChangedAt')"));

        await MethodologyAsync(cs, 1, "2.0", "2024-01-05", 1, clean: true);
        await RunIdempotentScriptAsync(cs);

        Assert.Equal(string.Empty, await ScalarAsync(cs, "SELECT OBJECT_ID(N'cfg.DocumentSourceBinding')"));
        Assert.Equal(
            "1|2|0|2026-11-20",
            await ScalarAsync(cs, $"SELECT CONCAT(SourceState, '|', SourcePolicy, '|', SourceRecalculateDependents, '|', CONVERT(char(10), SourceStateChangedAt, 23)) FROM cfg.Template WHERE Id = {source}"));
        Assert.Equal(
            $$"""{"t{{source}}:98:202603":"abc","t7:1:202601":"z"}""",
            await ScalarAsync(cs, $"SELECT SourceStateJson FROM calc.CalculationRun WHERE Id = {run}"));
        Assert.Equal("?", await ScalarAsync(cs, $"SELECT SourceStateJson FROM calc.CalculationRun WHERE Id = {unknown}"));
        var archived = await ScalarAsync(cs, $"SELECT DetailsJson FROM aud.SecurityEvent WHERE EventType = N'{SourceBindingDropSql.RetiredEventType}'");
        Assert.Contains("HSE400_LAND_COMPOSITION", archived, StringComparison.Ordinal);

        // Другий прогін ідемпотентного скрипта — 0 змін.
        await RunIdempotentScriptAsync(cs);
        Assert.Equal("1", await ScalarAsync(cs, $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{SourceBindingDropSql.RetiredEventType}'"));
        await using var db = Context(cs);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
    }

    /// <summary>
    /// ✎ P4 рев'ю M3: скрипт (ідемпотентний і звичайний), накочений БЕЗ <c>sqlcmd -b</c> (помилка пакета не зупиняє наступні), на живій
    /// версії таблицю не знімає — перевірку повторює сам пакет <c>DROP</c>.
    /// </summary>
    /// <remarks>
    /// Скрипт EF — один пакет до <c>GO</c>, тож <c>THROW</c> обриває й решту міграції: цей тест зелений і без повтору перевірки
    /// (захист від зміни форми скрипта); червоним на мутації «<c>DropGuarded</c> без <c>Preflight</c>» стає
    /// <see cref="Пакет_DROP_сам_відмовляє_на_живій_версії"/>.
    /// </remarks>
    [Theory]
    [InlineData(true, "_P4C")]
    [InlineData(false, "_P4D")]
    public async Task Без_sqlcmd_b_відмова_таблицю_не_знімає(bool idempotent, string suffix)
    {
        var cs = await CreateDatabaseBeforeMigrationAsync(suffix);
        await PrepareAsync(cs);
        var source = await InsertAsync(cs, "cfg.Template", ("Code", "P4_HSE400"));
        var registry = await InsertAsync(cs, "cfg.RegistryDef", ("Code", Code));
        await InsertAsync(
            cs, "cfg.DocumentSourceBinding", ("Code", "HSE400_LAND_COMPOSITION"), ("SourceTemplateId", source), ("RegistryDefId", registry),
            ("MappingKind", 1), ("Policy", 2), ("SourceState", 1), ("ReadFromDocument", 1), ("RecalculateDependents", 0));
        await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);

        await RunIdempotentScriptAsync(cs, continueOnError: true, idempotent);

        Assert.Equal("1", await ScalarAsync(cs, "SELECT COUNT(*) FROM cfg.DocumentSourceBinding"));
    }

    /// <summary>
    /// ✎ P4 рев'ю M3: пакет <c>DROP</c> сам (як його накотив би DBA окремо) на живій версії відмовляє 50584, а на чистій знімає
    /// таблицю; повтор на вже знятій — без помилки.
    /// </summary>
    /// <remarks>Мутація: <c>DropGuarded</c> = лише <c>DROP TABLE</c> — перша перевірка червона (таблицю знято).</remarks>
    [Fact]
    public async Task Пакет_DROP_сам_відмовляє_на_живій_версії()
    {
        var cs = await CreateDatabaseBeforeMigrationAsync("_P4E");
        await PrepareAsync(cs);
        var source = await InsertAsync(cs, "cfg.Template", ("Code", "P4_HSE400"));
        var registry = await InsertAsync(cs, "cfg.RegistryDef", ("Code", Code));
        await InsertAsync(
            cs, "cfg.DocumentSourceBinding", ("Code", "HSE400_LAND_COMPOSITION"), ("SourceTemplateId", source), ("RegistryDefId", registry),
            ("MappingKind", 1), ("Policy", 2), ("SourceState", 1), ("ReadFromDocument", 1), ("RecalculateDependents", 0));
        await MethodologyAsync(cs, 1, "1.0", "2024-01-04", 1);

        var error = FindSql(await Record.ExceptionAsync(() => ExecuteAsync(cs, SourceBindingDropSql.DropGuarded)));
        Assert.Equal(SourceBindingDropSql.RefusalNumber, error?.Number);
        Assert.Equal("1", await ScalarAsync(cs, "SELECT COUNT(*) FROM cfg.DocumentSourceBinding"));

        await MethodologyAsync(cs, 1, "2.0", "2024-01-05", 1, clean: true);
        await ExecuteAsync(cs, SourceBindingDropSql.DropGuarded);
        Assert.Equal(string.Empty, await ScalarAsync(cs, "SELECT OBJECT_ID(N'cfg.DocumentSourceBinding')"));
        await ExecuteAsync(cs, SourceBindingDropSql.DropGuarded);
    }

    /// <summary>
    /// ✎ P4 рев'ю M4: два зв'язки одного шаблону-джерела — налаштування бере зв'язка з меншим id (як <c>SourceLinks</c>), а
    /// ключі станів прогонів зливаються в один (значення тієї самої зв'язки), без дубля ключа в JSON; ключ лише другої зв'язки
    /// не втрачається.
    /// </summary>
    /// <remarks>Мутація: у <c>RewriteRunStates</c> прибрати <c>NOT EXISTS</c> — рядок прогону має дубль ключа, тест червоний.</remarks>
    [Fact]
    public async Task Дві_зв_язки_одного_джерела_дають_один_ключ_стану_й_налаштування_першої()
    {
        var cs = await CreateDatabaseBeforeMigrationAsync("_P4F");
        await PrepareAsync(cs);
        var source = await InsertAsync(cs, "cfg.Template", ("Code", "P4_HSE400"), ("SourceState", 0), ("SourcePolicy", 0));
        var registry = await InsertAsync(cs, "cfg.RegistryDef", ("Code", Code));
        var first = await InsertAsync(
            cs, "cfg.DocumentSourceBinding", ("Code", "B_FIRST"), ("SourceTemplateId", source), ("RegistryDefId", registry),
            ("MappingKind", 1), ("Policy", 2), ("SourceState", 1), ("ReadFromDocument", 1), ("RecalculateDependents", 0),
            ("UpdatedAt", "2026-11-20T08:00:00"));
        var otherRegistry = await InsertAsync(cs, "cfg.RegistryDef", ("Code", "P4_OTHER_REGISTRY"));
        var second = await InsertAsync(
            cs, "cfg.DocumentSourceBinding", ("Code", "B_SECOND"), ("SourceTemplateId", source), ("RegistryDefId", otherRegistry),
            ("MappingKind", 1), ("Policy", 0), ("SourceState", 0), ("ReadFromDocument", 1), ("RecalculateDependents", 1),
            ("UpdatedAt", "2026-11-25T08:00:00"));
        Assert.True(first < second);
        var run = await InsertAsync(
            cs, "calc.CalculationRun",
            ("SourceStateJson", $$"""{"{{second}}:98:202603":"two","{{first}}:98:202603":"one","{{second}}:99:202603":"only-second"}"""));

        await RunIdempotentScriptAsync(cs);

        Assert.Equal(
            "1|2|0|2026-11-20",
            await ScalarAsync(cs, $"SELECT CONCAT(SourceState, '|', SourcePolicy, '|', SourceRecalculateDependents, '|', CONVERT(char(10), SourceStateChangedAt, 23)) FROM cfg.Template WHERE Id = {source}"));
        var json = await ScalarAsync(cs, $"SELECT SourceStateJson FROM calc.CalculationRun WHERE Id = {run}");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, $"\"t{source}:98:202603\""));
        Assert.Equal(
            new Dictionary<string, string> { [$"t{source}:98:202603"] = "one", [$"t{source}:99:202603"] = "only-second" },
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json));
    }

    private static async Task PrepareAsync(string cs)
        => await ExecuteAsync(cs, "DECLARE @s nvarchar(max) = N''; SELECT @s += N'ALTER TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N' NOCHECK CONSTRAINT ALL;' FROM sys.tables WHERE schema_id IN (SCHEMA_ID(N'cfg'), SCHEMA_ID(N'calc'), SCHEMA_ID(N'doc')) AND temporal_type = 0; EXEC(@s); DROP INDEX UQ_MV_Effective ON calc.MethodologyVersion;");

    private static async Task CaseAsync(string cs, string name, bool refused, Func<Task> arrange)
    {
        await arrange();
        var error = FindSql(await Record.ExceptionAsync(() => ExecuteAsync(cs, SourceBindingDropSql.Preflight)));
        Assert.True((error?.Number == SourceBindingDropSql.RefusalNumber) == refused, $"{name}: {error?.Number} {error?.Message}");
        await ExecuteAsync(cs, """
            DELETE FROM calc.MethodologyImport; DELETE FROM calc.MethodologyFormula; DELETE FROM calc.MethodologyVersion; DELETE FROM calc.Methodology;
            DELETE FROM cfg.FormulaDef; DELETE FROM cfg.TableDef; DELETE FROM cfg.SheetDef;
            DELETE FROM doc.ProjectTemplateVersion; DELETE FROM doc.ProjectTemplate; DELETE FROM doc.Period; DELETE FROM doc.Project;
            DELETE FROM cfg.TemplateVersion; DELETE FROM cfg.Template;
            """);
        await AssertPassesAsync(cs, name + " (прибрано)");
    }

    private static async Task AssertPassesAsync(string cs, string name)
    {
        var error = await Record.ExceptionAsync(() => ExecuteAsync(cs, SourceBindingDropSql.Preflight));
        Assert.True(error is null, $"{name}: {error?.Message}");
    }

    private static async Task<int> TemplateAsync(string cs, int status)
    {
        var template = await InsertAsync(cs, "cfg.Template", ("Code", "P4_LAND"));
        var version = await InsertAsync(cs, "cfg.TemplateVersion", ("TemplateId", template), ("Version", "1.0.0.0"), ("Status", status));
        var sheet = await InsertAsync(cs, "cfg.SheetDef", ("TemplateVersionId", version), ("Code", "S"));
        var table = await InsertAsync(cs, "cfg.TableDef", ("SheetDefId", sheet), ("Code", "T"));
        await InsertAsync(cs, "cfg.FormulaDef", ("TableDefId", table), ("Expression", $"REGFIELD(REGFIND('{Code}', 1), 'VALUE')"));
        return version;
    }

    private static async Task<int> ProjectAsync(string cs, int status, int templateVersion, string? periodEnd = null)
    {
        var project = await InsertAsync(cs, "doc.Project", ("Code", "P4" + Guid.NewGuid().ToString("N")[..6]), ("Status", status), ("TemplateVersionId", templateVersion));
        if (periodEnd is not null)
        {
            await InsertAsync(cs, "doc.Period", ("ProjectId", project), ("PeriodKey", 202601), ("Sequence", 1), ("PeriodStart", periodEnd), ("PeriodEnd", periodEnd));
        }

        return project;
    }

    private static async Task MethodologyAsync(string cs, int number, string version, string? from, int status, bool clean = false)
    {
        var id = await ScalarAsync(cs, $"SELECT Id FROM calc.Methodology WHERE Code = N'M{number}'");
        var methodology = id.Length > 0
            ? int.Parse(id, CultureInfo.InvariantCulture)
            : await InsertAsync(cs, "calc.Methodology", ("Code", $"M{number}"));
        await InsertAsync(
            cs, "calc.MethodologyVersion", ("MethodologyId", methodology), ("Version", version), ("EffectiveFrom", from), ("Status", status),
            ("Engine", 1), ("ScriptText", clean ? "output X : kg = 1;" : Script));
    }

    private static async Task FormulaMethodologyAsync(string cs, int engine)
    {
        var methodology = await InsertAsync(cs, "calc.Methodology", ("Code", "MF"));
        var version = await InsertAsync(
            cs, "calc.MethodologyVersion", ("MethodologyId", methodology), ("Version", "1.0"), ("EffectiveFrom", "2024-01-01"), ("Status", 1),
            ("Engine", engine), ("ScriptText", engine == 1 ? "output X : kg = 1;" : null));
        await InsertAsync(cs, "calc.MethodologyFormula", ("MethodologyVersionId", version), ("Code", "F"), ("Expression", $"REGFIND('{Code}', 1)"));
    }

    /// <summary>Рядок із заданими стовпцями; решта обов'язкових — нульові значення типу (ключі й перевірки вимкнено).</summary>
    private static async Task<int> InsertAsync(string cs, string table, params (string Column, object? Value)[] values)
    {
        var given = values.ToDictionary(v => v.Column, v => v.Value, StringComparer.OrdinalIgnoreCase);
        var columns = new List<string>();
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = $"""
                SELECT c.name, t.name FROM sys.columns AS c JOIN sys.types AS t ON t.user_type_id = c.user_type_id
                 WHERE c.object_id = OBJECT_ID(N'{table}') AND c.is_identity = 0 AND c.is_computed = 0 AND c.generated_always_type = 0
                   AND c.is_nullable = 0 AND c.default_object_id = 0 AND t.name <> N'timestamp'
                """;
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var column = reader.GetString(0);
                if (given.ContainsKey(column))
                {
                    continue;
                }

                given[column] = reader.GetString(1) switch
                {
                    "nvarchar" or "varchar" or "nchar" or "char" => "{}",
                    "date" or "datetime2" or "datetime" => "2026-01-01",
                    "varbinary" or "binary" => Array.Empty<byte>(),
                    _ => 0,
                };
            }
        }

        var text = new StringBuilder("SET NOCOUNT ON; INSERT INTO ").Append(table).Append(" (");
        foreach (var (column, value) in given)
        {
            columns.Add(column);
            command.Parameters.AddWithValue("@" + column, value ?? DBNull.Value);
        }

        text.AppendJoin(", ", columns.Select(c => $"[{c}]")).Append(") VALUES (").AppendJoin(", ", columns.Select(c => "@" + c))
            .Append("); SELECT CAST(SCOPE_IDENTITY() AS int);");
        command.CommandText = text.ToString();
        return await command.ExecuteScalarAsync() is int id ? id : Convert.ToInt32(given.GetValueOrDefault("Id") ?? 0, CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarAsync(string cs, string query)
    {
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static SqlException? FindSql(Exception? error)
    {
        while (error is not null and not SqlException)
        {
            error = error.InnerException;
        }

        return error as SqlException;
    }

    private static async Task RunIdempotentScriptAsync(string connectionString, bool continueOnError = false, bool idempotent = true)
    {
        string script;
        await using (var db = Context(connectionString))
        {
            script = idempotent
                ? db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent)
                : db.GetService<IMigrator>().GenerateScript(BeforeMigration, null);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            try
            {
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException) when (continueOnError)
            {
                // sqlcmd без -b: помилка пакета не зупиняє скрипт.
            }
        }
    }

    /// <summary>Своя база до <see cref="BeforeMigration"/> плюс справжні <c>aud.SecurityEvent</c> і тригер з 11-audit-tables.sql.</summary>
    private async Task<string> CreateDatabaseBeforeMigrationAsync(string suffix)
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + suffix;

        await ExecuteAsync(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString,
            $"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """);

        builder.InitialCatalog = name;
        await MigrateAsync(builder.ConnectionString, BeforeMigration);

        var audit = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "11-audit-tables.sql"));
        await ExecuteAsync(builder.ConnectionString, "IF SCHEMA_ID(N'aud') IS NULL EXEC(N'CREATE SCHEMA aud');");
        await ExecuteAsync(
            builder.ConnectionString,
            Block(audit, "IF OBJECT_ID(N'aud.SecurityEvent', N'U') IS NULL").Replace(" ON ps_AuditByMonth(ChangedAt)", string.Empty, StringComparison.Ordinal));
        await ExecuteAsync(builder.ConnectionString, Block(audit, "CREATE OR ALTER TRIGGER aud.TR_SecurityEvent_Immutable"));
        return builder.ConnectionString;
    }

    /// <summary>Пакет скрипта від <paramref name="start"/> до найближчого <c>GO</c>.</summary>
    private static string Block(string script, string start)
    {
        var from = script.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"у 11-audit-tables.sql немає «{start}»");
        var to = script.IndexOf("\nGO", from, StringComparison.Ordinal);
        return script[from..to];
    }

    private static async Task MigrateAsync(string connectionString, string? target)
    {
        await using var db = Context(connectionString);
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task ExecuteAsync(string connectionString, string commandText)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static EcrDbContext Context(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);
}
