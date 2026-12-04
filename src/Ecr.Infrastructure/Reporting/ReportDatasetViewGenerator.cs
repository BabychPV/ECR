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

    /// <summary>Межа часу генерації всіх наборів, секунд.</summary>
    public const int GenerateTimeoutSeconds = 300;

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetViewResult>> GenerateAsync(int? datasetId, CancellationToken ct)
    {
        var result = new List<DatasetViewResult>();
        await using var command = await CreateAsync("rpt.usp_GenerateDatasetViews", ct).ConfigureAwait(false);
        command.CommandTimeout = GenerateTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@DatasetId", SqlDbType.Int) { Value = (object?)datasetId ?? DBNull.Value });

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

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetViewState>> ViewStatesAsync(CancellationToken ct)
    {
        var result = new List<DatasetViewState>();
        await using var command = await CreateAsync("rpt.usp_DatasetViewState", ct).ConfigureAwait(false);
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

    /// <summary>Вид «шапка документа» у <c>rpt.fn_DatasetJoinView</c>.</summary>
    private const byte DocumentHeaderJoinKind = 255;

    /// <inheritdoc />
    public async Task<DatasetSourceSchema> DescribeJoinAsync(ReportDatasetJoinKind? kind, string code, string? table, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_DescribeDatasetJoin", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@Kind", SqlDbType.TinyInt) { Value = kind is { } k ? (byte)k : DocumentHeaderJoinKind });
        command.Parameters.Add(new SqlParameter("@Code", SqlDbType.NVarChar, 100) { Value = code });
        command.Parameters.Add(new SqlParameter("@Table", SqlDbType.NVarChar, 100) { Value = (object?)table ?? DBNull.Value });
        return await ReadSchemaAsync(command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DatasetJoinCardinality> CheckJoinAsync(int revisionId, int sourceOrdinal, string alias, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_CheckDatasetJoin", ct).ConfigureAwait(false);
        command.CommandTimeout = OutOfRangeTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@RevisionId", SqlDbType.Int) { Value = revisionId });
        command.Parameters.Add(new SqlParameter("@SourceOrdinal", SqlDbType.Int) { Value = sourceOrdinal });
        command.Parameters.Add(new SqlParameter("@Alias", SqlDbType.NVarChar, 64) { Value = alias });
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
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetViewResult>> GenerateRegistryViewAsync(string registryCode, CancellationToken ct)
    {
        var result = new List<DatasetViewResult>();
        await using var command = await CreateAsync("rpt.usp_GenerateRegistryViews", ct).ConfigureAwait(false);
        command.CommandTimeout = GenerateTimeoutSeconds;
        command.Parameters.Add(new SqlParameter("@RegistryCode", SqlDbType.NVarChar, 100) { Value = registryCode });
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

    /// <summary>Читає два набори рядків опису вʼюхи: імʼя з ознакою наявності, потім колонки.</summary>
    private static async Task<DatasetSourceSchema> ReadSchemaAsync(DbCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var viewName = string.Empty;
        var exists = false;
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            viewName = reader.GetString(0);
            exists = reader.GetBoolean(1);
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

        return new DatasetSourceSchema(viewName, exists, columns);
    }

    /// <inheritdoc />
    public async Task<DatasetPreview> PreviewAsync(
        int revisionId, int projectId, int? periodFrom, int? periodTo, int? sourceOrdinal, int top, CancellationToken ct)
    {
        await using var command = await CreateAsync("rpt.usp_PreviewDataset", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@RevisionId", SqlDbType.Int) { Value = revisionId });
        command.Parameters.Add(new SqlParameter("@ProjectId", SqlDbType.Int) { Value = projectId });
        command.Parameters.Add(new SqlParameter("@PeriodFrom", SqlDbType.Int) { Value = (object?)periodFrom ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@PeriodTo", SqlDbType.Int) { Value = (object?)periodTo ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@SourceOrdinal", SqlDbType.Int) { Value = (object?)sourceOrdinal ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@Top", SqlDbType.Int) { Value = top });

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

            return new DatasetPreview(names, rows);
        }
        catch (SqlException ex) when (ex.Number == CannotBuildError)
        {
            throw CannotBuild(ex);
        }
    }

    /// <summary>Текст процедури — про обʼєкти бази (імʼя вʼюхи, колонки), даних у ньому немає: віддаємо як причину.</summary>
    private static BusinessRuleException CannotBuild(SqlException ex) => new(
        ErrorCodes.ReportDatasetInvalid,
        "Опис звітного набору не збирається у вʼюху.",
        new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-RDS-0422.cannotBuild",
            ["reason"] = ex.Message,
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<DatasetViewResult>> GenerateRegistryViewsAsync(int? registryDefId, CancellationToken ct)
        => GenerateViewsAsync("rpt.usp_GenerateRegistryViews", "@RegistryDefId", registryDefId, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DatasetViewResult>> GenerateHeaderViewsAsync(int? templateId, CancellationToken ct)
        => GenerateViewsAsync("rpt.usp_GenerateHeaderViews", "@TemplateId", templateId, ct);

    /// <summary>Спільний виклик генераторів допоміжних вʼюх: один необовʼязковий ключ, результат — рядок на вʼюху.</summary>
    private async Task<IReadOnlyList<DatasetViewResult>> GenerateViewsAsync(string procedure, string parameter, int? id, CancellationToken ct)
    {
        var result = new List<DatasetViewResult>();
        await using var command = await CreateAsync(procedure, ct).ConfigureAwait(false);
        command.CommandTimeout = GenerateTimeoutSeconds;
        command.Parameters.Add(new SqlParameter(parameter, SqlDbType.Int) { Value = (object?)id ?? DBNull.Value });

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

    /// <inheritdoc />
    public async Task<IReadOnlyList<DatasetOutOfRangeRows>> OutOfRangeRowsAsync(int datasetId, CancellationToken ct)
    {
        var result = new List<DatasetOutOfRangeRows>();
        await using var command = await CreateAsync("rpt.usp_DatasetOutOfRangeRows", ct).ConfigureAwait(false);
        command.Parameters.Add(new SqlParameter("@DatasetId", SqlDbType.Int) { Value = datasetId });
        command.CommandTimeout = OutOfRangeTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new DatasetOutOfRangeRows(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)));
        }

        return result;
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
