using System.Text;

namespace Ecr.TestKit;

/// <summary>
/// Права облікового запису служби в базі (DB-1) — єдине джерело для тесту найменших прав
/// (<c>ServiceAccountLeastPrivilegeTests</c>) і сторожа розбіжності з runbook
/// (<c>ServiceAccountGrantsRunbookTests</c>, Ecr.Architecture.Tests).
/// </summary>
/// <remarks>
/// ✎ D-602: MSI видає ці права роллю <c>ecr_service</c> (<see cref="MsiRolesScript"/>) на кожній установці й оновленні;
/// ручний скрипт DBA лишається. Перелік тут — це те, що
/// runbook (<c>docs/admin/operations-runbook.md</c>, абзац «Права облікового запису служби») просить
/// видати, і рівно те, під чим тест ганяє реальні шляхи застосунку. Новий табличний тип чи процедура, яку
/// застосунок викликає, без рядка тут і в runbook — червоний сторож.
/// </remarks>
public static partial class ServiceAccountGrants
{
    /// <summary>Фіксовані ролі бази: читання й запис усіх таблиць (сід виконується на кожному старті).</summary>
    public static readonly IReadOnlyList<string> Roles = ["db_datareader", "db_datawriter"];

    /// <summary>Послідовності (<c>NEXT VALUE FOR</c>, <c>sp_sequence_get_range</c>) — право <c>UPDATE</c>.</summary>
    public static readonly IReadOnlyList<string> Sequences =
        ["doc.TableInstanceSeq", "doc.TableRowSeq", "calc.CalculationResultSeq", "dic.RegistryEntryCodeSeq", "itg.JobProgressEnqueueSeq", "gas.StreamIdSeq"];

    /// <summary>Табличні типи (TVP) — право <c>EXECUTE</c>.</summary>
    public static readonly IReadOnlyList<string> TableTypes = ["doc.CellValueTvp", "aud.CellChangeTvp"];

    /// <summary>Процедури (<c>WITH EXECUTE AS OWNER</c>) — право <c>EXECUTE</c>.</summary>
    public static readonly IReadOnlyList<string> Procedures =
    [
        "arc.usp_ArchiveYear", "arc.usp_EnsureAuditPartitions", "arc.usp_ArchiveAudit",
        "arc.usp_RestoreYear", // ✎ project-window (етап 7, P8a): нічне повернення року з архіву (ArchiveRestoreExecutor)
        "arc.usp_PurgeArchivedCalcResults", // H04: the nightly removal of live results that are in the archive (ArchivedResultRemoval)
        "rpt.usp_GenerateTemplateViews", "rpt.usp_GenerateStableViews",
        "rpt.usp_GenerateDatasetViews", "rpt.usp_DescribeDatasetSource", "rpt.usp_PreviewDataset", "rpt.usp_DatasetViewState",
        "rpt.usp_DatasetOutOfRangeRows", "rpt.usp_GenerateRegistryViews", "rpt.usp_GenerateHeaderViews",
        "rpt.usp_DescribeDatasetJoin", "rpt.usp_CheckDatasetJoin", "rpt.usp_ArchiveDataset",
        "doc.usp_DocumentIssueCounts", // the number of issues in the list of documents; the program does not start without it
        "rpt.usp_GenerateCalcSubjectViews", // ✎ calc-pi-2b: вʼюхи потоків rpt.cs_<Code>
    ];

    /// <summary>Скалярні функції, які застосунок викликає у власних запитах (не через вʼюху) — право <c>EXECUTE</c>.</summary>
    public static readonly IReadOnlyList<string> Functions =
    [
        "doc.fn_VersionOf", "doc.fn_TemplateVersionOf",
        "calc.fn_StreamOwner", // ✎ project-window (етап 4, M2): власник місяця потоку
    ];

    /// <summary>
    /// Табличні функції (inline TVF) для звітів і вʼюх — право <c>SELECT</c> (<c>EXECUTE</c> на TVF не видається).
    /// CALC-PI PR-2a: <c>rpt.fn_PermitWindows</c> — вікна дії дозволів.
    /// ✎ sync-months-outside-project: <c>db_datareader</c> covers inline table functions too (checked: a member of that role alone
    /// reads <c>rpt.fn_CalcSubjectMonthState</c>; <c>ServiceAccountLeastPrivilegeTests</c> calls it through the approval), so a new
    /// function needs no line here and no new GRANT on an installation. The listed one stays: it is in the runbooks.
    /// </summary>
    public static readonly IReadOnlyList<string> TableFunctions = ["rpt.fn_PermitWindows"];

    /// <summary>
    /// R-5: схеми, запис у які службі ЗАБОРОНЕНО поверх <c>db_datawriter</c>: архів пишуть лише процедури
    /// <c>WITH EXECUTE AS OWNER</c> (D-66, D-71); DENY на викликача на них не діє.
    /// </summary>
    public static readonly IReadOnlyList<string> DeniedWriteSchemas = ["arc"];

    /// <summary>Скрипт видачі прав користувачу бази <paramref name="principal"/> — без будь-чого понад перелік.</summary>
    /// <param name="principal">Ім'я користувача бази (без дужок).</param>
    /// <param name="except">Об'єкт, право на який пропустити (для доказу «без цього права шлях падає»).</param>
    /// <returns>T-SQL, один пакет.</returns>
    public static string Script(string principal, string? except = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principal);
        var who = "[" + principal.Replace("]", "]]", StringComparison.Ordinal) + "]";
        var sql = new StringBuilder();
        foreach (var role in Roles)
        {
            sql.Append("ALTER ROLE ").Append(role).Append(" ADD MEMBER ").Append(who).AppendLine(";");
        }

        foreach (var sequence in Sequences.Where(s => s != except))
        {
            sql.Append("GRANT UPDATE ON OBJECT::").Append(sequence).Append(" TO ").Append(who).AppendLine(";");
        }

        foreach (var type in TableTypes.Where(t => t != except))
        {
            sql.Append("GRANT EXECUTE ON TYPE::").Append(type).Append(" TO ").Append(who).AppendLine(";");
        }

        foreach (var procedure in Procedures.Concat(Functions).Where(p => p != except))
        {
            sql.Append("GRANT EXECUTE ON OBJECT::").Append(procedure).Append(" TO ").Append(who).AppendLine(";");
        }

        foreach (var function in TableFunctions.Where(f => f != except))
        {
            sql.Append("GRANT SELECT ON OBJECT::").Append(function).Append(" TO ").Append(who).AppendLine(";");
        }

        foreach (var schema in DeniedWriteSchemas)
        {
            sql.Append("DENY INSERT, UPDATE, DELETE ON SCHEMA::").Append(schema).Append(" TO ").Append(who).AppendLine(";");
        }

        return sql.ToString();
    }

    /// <summary>Заповнювач бази в скрипті встановлення.</summary>
    public const string DatabasePlaceholder = "<DB>";

    /// <summary>Заповнювач облікового запису служби (логін SQL Server, напр. <c>DOMAIN\ecr-svc$</c>).</summary>
    public const string ServiceAccountPlaceholder = "<SERVICE_ACCOUNT>";

    /// <summary>
    /// Повний скрипт для DBA з інструкцій встановлення: користувач бази для логіну служби (якщо його ще немає) і рівно
    /// перелік прав. Рядки — через <c>\n</c> (документи в репозиторії, незалежно від ОС збірки).
    /// </summary>
    /// <returns>T-SQL із заповнювачами <see cref="DatabasePlaceholder"/> і <see cref="ServiceAccountPlaceholder"/>.</returns>
    public static string InstallScript()
    {
        var lines = new List<string>
        {
            $"USE [{DatabasePlaceholder}];",
            $"IF DATABASE_PRINCIPAL_ID(N'{ServiceAccountPlaceholder}') IS NULL",
            $"    CREATE USER [{ServiceAccountPlaceholder}] FOR LOGIN [{ServiceAccountPlaceholder}];",
        };
        lines.AddRange(Script(ServiceAccountPlaceholder)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return string.Join("\n", lines) + "\n";
    }
}
