using System.Data;
using System.Data.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Reporting;

/// <summary>
/// Вʼюхи звітних наборів: лише ВИКЛИКАЄ процедури <c>rpt.usp_GenerateDatasetViews</c>, <c>rpt.usp_DescribeDatasetSource</c>
/// і <c>rpt.usp_PreviewDataset</c> (<c>Sql/17-rpt-datasets.sql</c>, <c>EXECUTE AS OWNER</c>). Застосунок DDL не виконує (D-66).
/// </summary>
public sealed class ReportDatasetViewGenerator(EcrDbContext db) : IReportDatasetViewGenerator
{
    /// <summary>Помилка процедури «опис набору не збирається у вʼюху».</summary>
    public const int CannotBuildError = 50432;

    /// <summary>The errors of the procedures "no such revision" and "the revision was changed after it was read".</summary>
    private const int RevisionMissingError = 50431, RevisionChangedError = 50438;

    /// <summary>Межа часу генерації всіх наборів, секунд.</summary>
    public const int GenerateTimeoutSeconds = 300;

    /// <summary>
    /// How long the state of the views may take, seconds (F78). It reads the definitions of the report views; while these are built, they are
    /// locked, and /health/ready would wait until the build ends. Usually the answer takes a few milliseconds.
    /// </summary>
    public const int ViewStateTimeoutSeconds = 2;

    /// <inheritdoc />
    public Task<IReadOnlyList<DatasetViewResult>> GenerateAsync(int? datasetId, CancellationToken ct)
        => GenerateViewsAsync("rpt.usp_GenerateDatasetViews", new SqlParameter("@DatasetId", SqlDbType.Int) { Value = (object?)datasetId ?? DBNull.Value }, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetViewState>> ViewStatesAsync(CancellationToken ct)
    {
        var result = new List<DatasetViewState>();
        await using var command = await CreateAsync("rpt.usp_DatasetViewState", ct).ConfigureAwait(false);
        command.CommandTimeout = ViewStateTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new DatasetViewState(
                reader.GetString(0),
                reader.GetInt32(1),
                await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetInt32(2),
                reader.GetString(3)));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<DatasetSourceSchema> DescribeSourceAsync(
        string templateCode, string sheetCode, string tableCode, ReportDatasetSourceShape shape, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_DescribeDatasetSource", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@TemplateCode", SqlDbType.NVarChar, 100) { Value = templateCode });
        command.Parameters.Add(new SqlParameter("@SheetCode", SqlDbType.NVarChar, 100) { Value = sheetCode });
        command.Parameters.Add(new SqlParameter("@TableCode", SqlDbType.NVarChar, 100) { Value = tableCode });
        command.Parameters.Add(new SqlParameter("@Shape", SqlDbType.TinyInt) { Value = (byte)shape });
        return await ReadSchemaAsync(command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DatasetSourceSchema> DescribeCalcSubjectAsync(string calcSubjectCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(calcSubjectCode);
        await using var command = await CreateAsync("rpt.usp_DescribeDatasetSource", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@TemplateCode", SqlDbType.NVarChar, 100) { Value = string.Empty });
        command.Parameters.Add(new SqlParameter("@SheetCode", SqlDbType.NVarChar, 100) { Value = string.Empty });
        command.Parameters.Add(new SqlParameter("@TableCode", SqlDbType.NVarChar, 100) { Value = string.Empty });
        command.Parameters.Add(new SqlParameter("@Shape", SqlDbType.TinyInt) { Value = (byte)ReportDatasetSourceShape.CalcSubject });
        command.Parameters.Add(new SqlParameter("@CalcSubjectCode", SqlDbType.NVarChar, 100) { Value = calcSubjectCode });
        return await ReadSchemaAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Вид «шапка документа» у <c>rpt.fn_DatasetJoinView</c>.</summary>
    private const byte DocumentHeaderJoinKind = 255;

    /// <inheritdoc />
    public async Task<DatasetSourceSchema> DescribeJoinAsync(ReportDatasetJoinKind? kind, string code, string? table, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_DescribeDatasetJoin", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@Kind", SqlDbType.TinyInt) { Value = kind is { } k ? (byte)k : DocumentHeaderJoinKind });
        command.Parameters.Add(new SqlParameter("@Code", SqlDbType.NVarChar, 100) { Value = code });
        command.Parameters.Add(new SqlParameter("@Table", SqlDbType.NVarChar, 100) { Value = (object?)table ?? DBNull.Value });
        try
        {
            return await ReadSchemaAsync(command, ct).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == CannotBuildError)
        {
            throw CannotBuild(ex);
        }
        catch
        {
            await RollbackOrphanTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DatasetJoinCardinality> CheckJoinAsync(int revisionId, byte[]? rowVersion, int sourceOrdinal, string alias, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_CheckDatasetJoin", ct).ConfigureAwait(false);
        command.CommandTimeout = OutOfRangeTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@RevisionId", SqlDbType.Int) { Value = revisionId });
        command.Parameters.Add(new SqlParameter("@SourceOrdinal", SqlDbType.Int) { Value = sourceOrdinal });
        command.Parameters.Add(new SqlParameter("@Alias", SqlDbType.NVarChar, 64) { Value = alias });
        command.Parameters.Add(RowVersion(rowVersion));
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? new DatasetJoinCardinality(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2))
                : new DatasetJoinCardinality(0, 0, 0);
        }
        catch (SqlException ex) when (ex.Number == CannotBuildError)
        {
            throw CannotBuild(ex);
        }
        catch (SqlException ex) when (ex.Number is RowTooWideToPlan or RowTooWideToKeep)
        {
            throw RowTooWide();
        }
        catch (SqlException ex) when (rowVersion is not null && ex.Number is RevisionMissingError or RevisionChangedError)
        {
            throw RevisionChanged();
        }
        catch
        {
            await RollbackOrphanTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DatasetArchiveResult> ArchiveAsync(int datasetId, CancellationToken ct)
    {
        try
        {
            await using var command = await CreateAsync("rpt.usp_ArchiveDataset", ct).ConfigureAwait(false);
            command.CommandTimeout = GenerateTimeoutSeconds;
            command.Parameters.Add(new SqlParameter("@DatasetId", SqlDbType.Int) { Value = datasetId });

            var action = "Busy";
            var dependants = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                action = reader.GetString(0);
                if (!await reader.IsDBNullAsync(1, ct).ConfigureAwait(false))
                {
                    dependants.Add(reader.GetString(1));
                }
            }

            return new DatasetArchiveResult(action, dependants);
        }
        catch
        {
            await RollbackOrphanTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Читає два набори рядків опису вʼюхи: імʼя з ознакою наявності, потім колонки.</summary>
    private static async Task<DatasetSourceSchema> ReadSchemaAsync(DbCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var viewName = string.Empty;
        var exists = false;
        var oneRowAYear = false;
        var monthRowsSplit = false;
        var nameShared = false;
        string? monthColumnsLeft = null, monthNamesOther = null;
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            viewName = reader.GetString(0);
            exists = reader.GetBoolean(1);
            nameShared = reader.FieldCount == 3 && reader.GetBoolean(2);   // the third column of a join
            oneRowAYear = reader.FieldCount > 3 && reader.GetBoolean(2);
            monthRowsSplit = reader.FieldCount > 3 && reader.GetBoolean(3);
            monthColumnsLeft = reader.FieldCount > 4 ? reader.GetValue(4) as string : null;
            monthNamesOther = reader.FieldCount > 5 ? reader.GetValue(5) as string : null;
        }

        var columns = new List<DatasetSourceColumn>();
        if (await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                columns.Add(new DatasetSourceColumn(
                    reader.GetString(0),
                    reader.GetString(2),
                    (ReportDatasetColumnKind)reader.GetByte(3),
                    reader.GetBoolean(4),
                    reader.GetBoolean(5)));
            }
        }

        // Третій набір віддає лише опис таблиці шаблону (кандидати ключа дозволу); у приєднань його немає.
        List<DatasetPermitKeyCandidate>? permitKeys = null;
        if (await reader.NextResultAsync(ct).ConfigureAwait(false))
        {
            permitKeys = [];
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                permitKeys.Add(new DatasetPermitKeyCandidate(
                    string.Equals(reader.GetString(0), "header", StringComparison.Ordinal) ? DatasetPermitKeySource.Header : DatasetPermitKeySource.Row,
                    reader.GetString(1)));
            }
        }

        return new DatasetSourceSchema(viewName, exists, columns, permitKeys)
        {
            OneRowAYear = oneRowAYear,
            MonthRowsSplit = monthRowsSplit,
            NameShared = nameShared,
            MonthColumnsLeft = monthColumnsLeft,
            MonthNamesOther = monthNamesOther,
        };
    }

    /// <inheritdoc />
    public async Task<DatasetPreview> PreviewAsync(
        int revisionId, byte[]? rowVersion, int projectId, int? periodFrom, int? periodTo, int? sourceOrdinal, int top, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_PreviewDataset", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@RevisionId", SqlDbType.Int) { Value = revisionId });
        command.Parameters.Add(new SqlParameter("@ProjectId", SqlDbType.Int) { Value = projectId });
        command.Parameters.Add(new SqlParameter("@PeriodFrom", SqlDbType.Int) { Value = (object?)periodFrom ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@PeriodTo", SqlDbType.Int) { Value = (object?)periodTo ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@SourceOrdinal", SqlDbType.Int) { Value = (object?)sourceOrdinal ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@Top", SqlDbType.Int) { Value = top });
        command.Parameters.Add(RowVersion(rowVersion));

        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var names = new string[reader.FieldCount];
            for (var i = 0; i < names.Length; i++)
            {
                names[i] = reader.GetName(i);
            }

            var rows = new List<IReadOnlyList<object?>>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new object?[names.Length];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = await reader.IsDBNullAsync(i, ct).ConfigureAwait(false) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            return new DatasetPreview(names, InOrder(names, rows));
        }
        catch (SqlException ex) when (ex.Number == CannotBuildError)
        {
            throw CannotBuild(ex);
        }
        catch (SqlException ex) when (ex.Number is RowTooWideToPlan or RowTooWideToKeep)
        {
            throw RowTooWide();
        }
        catch (SqlException ex) when (rowVersion is not null && ex.Number is RevisionMissingError or RevisionChangedError)
        {
            throw RevisionChanged();
        }
        catch
        {
            await RollbackOrphanTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The columns a preview is ordered by, as <c>rpt.usp_PreviewDataset</c> chooses its rows.</summary>
    private static readonly string[] PreviewOrder = ["_SourceOrdinal", "_PeriodKey", "_DocumentId", "_RowOrdinal", "_Month"];

    /// <summary>The rows of a wide data set come in no order: the server cannot sort rows of more than 8,060 bytes.</summary>
    private static List<IReadOnlyList<object?>> InOrder(string[] names, List<IReadOnlyList<object?>> rows)
    {
        IOrderedEnumerable<IReadOnlyList<object?>>? ordered = null;
        foreach (var at in PreviewOrder.Select(name => Array.IndexOf(names, name)).Where(at => at >= 0))
        {
            ordered = ordered is null ? rows.OrderBy(row => row[at]) : ordered.ThenBy(row => row[at]);
        }

        // Rows that start from a permit have no month and no document; the entry is their key.
        var (period, id) = (Array.IndexOf(names, "_PeriodKey"), Array.IndexOf(names, "_RowId"));
        if (period >= 0 && id >= 0)
        {
            ordered = ordered?.ThenBy(row => row[period] is null ? row[id] : null);
        }

        return ordered is null ? rows : [.. ordered];
    }

    private static SqlParameter RowVersion(byte[]? rowVersion)
        => new("@RowVersion", SqlDbType.Binary, 8) { Value = (object?)rowVersion ?? DBNull.Value };

    /// <summary>The revision that was read and allowed is not there any more: another version of it, or none.</summary>
    private static ConcurrencyConflictException RevisionChanged() => new(
        ErrorCodes.ReportDatasetConflict,
        "The revision of the report dataset was changed after it was read.",
        new Dictionary<string, object?> { ["messageKey"] = "err.ECR-RDS-0409.draftChanged" });

    /// <summary>Текст процедури — про обʼєкти бази (імʼя вʼюхи, колонки), даних у ньому немає: віддаємо як причину.</summary>
    private static BusinessRuleException CannotBuild(SqlException ex) => new(
        ErrorCodes.ReportDatasetInvalid,
        "Опис звітного набору не збирається у вʼюху.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-RDS-0422.cannotBuild",
            ["reason"] = ex.Message,
        });

    /// <summary>SQL Server 8618: no plan, the row to group or to sort is wider than 8,060 bytes.</summary>
    private const int RowTooWideToPlan = 8618;

    /// <summary>SQL Server 511: the same limit met by a row at run time.</summary>
    private const int RowTooWideToKeep = 511;

    /// <summary>The columns taken together do not fit into one row. A person gets what to do, not the text of the server.</summary>
    private static BusinessRuleException RowTooWide() => new(
        ErrorCodes.ReportDatasetInvalid,
        "The columns of the report data set do not fit into one row.",
        new Dictionary<string, object?> { ["messageKey"] = "err.ECR-RDS-0422.rowTooWide" });

    /// <inheritdoc />
    public Task<IReadOnlyList<DatasetViewResult>> GenerateRegistryViewsAsync(int? registryDefId, CancellationToken ct)
        => GenerateViewsAsync("rpt.usp_GenerateRegistryViews", new SqlParameter("@RegistryDefId", SqlDbType.Int) { Value = (object?)registryDefId ?? DBNull.Value }, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DatasetViewResult>> GenerateHeaderViewsAsync(int? templateId, CancellationToken ct)
        => GenerateViewsAsync("rpt.usp_GenerateHeaderViews", new SqlParameter("@TemplateId", SqlDbType.Int) { Value = (object?)templateId ?? DBNull.Value }, ct);

    /// <summary>
    /// Спільний виклик генераторів вʼюх: один параметр, результат — рядок на вʼюху.
    ///
    /// ⚠ Процедури генерації працюють із <c>XACT_ABORT OFF</c> (помилка DDL однієї вʼюхи не рве решту), тому скасування чи
    /// тайм-аут клієнта посеред їхнього <c>BEGIN TRANSACTION</c> транзакцію НЕ відкочує: вона лишається відкритою на зʼєднанні
    /// контексту, і наступний запис того самого контексту (стан задачі) тримав би блокування, доки пул не перевикористає
    /// зʼєднання. Тож після БУДЬ-ЯКОЇ відмови виклику «осиротілу» транзакцію відкочує сам генератор.
    /// </summary>
    private async Task<IReadOnlyList<DatasetViewResult>> GenerateViewsAsync(string procedure, SqlParameter parameter, CancellationToken ct)
    {
        try
        {
            var result = new List<DatasetViewResult>();
            await using var command = await CreateAsync(procedure, ct).ConfigureAwait(false);
            command.CommandTimeout = GenerateTimeoutSeconds;
            command.Parameters.Add(parameter);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(new DatasetViewResult(
                    reader.GetString(0),
                    reader.GetString(1),
                    await reader.IsDBNullAsync(2, ct).ConfigureAwait(false) ? null : reader.GetString(2)));
            }

            return result;
        }
        catch
        {
            await RollbackOrphanTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Відкочує транзакцію, яку обірвана процедура лишила на зʼєднанні. Транзакцію самого контексту (її відкрив викликач) не
    /// чіпає. Без токена скасування: прибирання має відбутись і тоді, коли виклик скасовано. Власна відмова прибирання не
    /// затуляє початкової — зʼєднання в такому разі скине пул.
    /// </summary>
    private async Task RollbackOrphanTransactionAsync()
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return;
        }

        try
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
            {
                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;";
            command.CommandTimeout = 15;
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // прибирання після відмови: початковий виняток важливіший за відмову відкату
        catch (Exception)
#pragma warning restore CA1031
        {
            // Зʼєднання розірване чи зайняте: транзакцію зніме скидання зʼєднання в пулі.
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetOutOfRangeRows>> OutOfRangeRowsAsync(int datasetId, CancellationToken ct)
    {
        var result = new List<DatasetOutOfRangeRows>();
        await using (var command = await CreateAsync("rpt.usp_DatasetOutOfRangeRows", ct).ConfigureAwait(false))
        {
            command.Parameters.Add(new SqlParameter("@DatasetId", SqlDbType.Int) { Value = datasetId });
            command.CommandTimeout = OutOfRangeTimeoutSeconds;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(new DatasetOutOfRangeRows(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)));
            }
        }

        return await WithPeriodKindsAsync(datasetId, result, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What the periods of the rows are called: the kinds of the projects that have the template of the source. One command for the whole
    /// answer, and none when there are no rows. A source of months has months whatever the project.
    /// </summary>
    private async Task<IReadOnlyList<DatasetOutOfRangeRows>> WithPeriodKindsAsync(
        int datasetId, List<DatasetOutOfRangeRows> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return rows;
        }

        var ordinals = rows.Select(r => r.SourceOrdinal).Distinct().ToList();
        var kinds = (await (
                    from source in db.ReportDatasetSources.AsNoTracking()
                    join revision in db.ReportDatasetRevisions.AsNoTracking() on source.RevisionId equals revision.Id
                    where revision.DatasetId == datasetId && revision.Status == ReportDatasetRevisionStatus.Published
                          && ordinals.Contains(source.Ordinal) && source.Shape == ReportDatasetSourceShape.Wide
                    join template in db.Templates.AsNoTracking() on source.TemplateCode equals template.Code
                    join own in db.ProjectTemplates.AsNoTracking() on template.Id equals own.TemplateId
                    join project in db.Projects.AsNoTracking() on own.ProjectId equals project.Id
                    select new { source.Ordinal, project.PeriodKind })
                .Distinct().ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(k => k.Ordinal, k => k.PeriodKind);

        return [.. rows.Select(r => r with { PeriodKinds = [.. kinds[r.SourceOrdinal].Order().Select(k => k.ToString())] })];
    }

    /// <inheritdoc />
    public async Task<DatasetRangeCheck> LastRangeCheckAsync(int datasetId, CancellationToken ct)
    {
        var code = Jobs.DatasetRangeCheckJob.Code;
        var last = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == code && r.Status == "Succeeded" && r.FinishedAt != null)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.FinishedAt, r.DetailsJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return Jobs.DatasetRangeCheckDetails.ForDataset(last?.DetailsJson, last?.FinishedAt, datasetId);
    }

    /// <summary>Перевірка «поза межею» читає дані повним проходом вʼюхи — їй довший тайм-аут, ніж запитам сторінок.</summary>
    private const int OutOfRangeTimeoutSeconds = 300;

    private async Task<DbCommand> CreateAsync(string procedure, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        }

        var command = connection.CreateCommand();
        command.CommandText = procedure;
        command.CommandType = CommandType.StoredProcedure;
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        return command;
    }
}
