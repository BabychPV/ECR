using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// <c>itg.JobRequest</c>: who asked for a job. "My tasks" shows what the person started and leaves out what the system queued after a save.
    /// </summary>
    /// <remarks>
    /// The jobs that are there already are taken over only where nothing but a request of a person queues them: the kinds of
    /// <see cref="FillSql"/>, and a recalculation whose payload has the fields of the button and names its author as the one who pressed.
    /// A recalculation of formulas is never taken over: a save queues it in the name of the editor. One statement over <c>itg.JobProgress</c>,
    /// which holds 30 days; readers do not wait for it. Run again it changes nothing. The way back drops the table and the two indexes and nothing else.
    /// One case is not certain: a press that joined a year recalculation the system had queued in the name of somebody left its fields there, so
    /// that somebody is recorded. They saw the job before as well, and it is gone with the job in 30 days.
    /// One index holds the failed jobs only, the other those that wait or run outside the queue in the database: a job of the queue that succeeds
    /// enters neither, so a save writes no more than before.
    /// </remarks>
    public partial class MT01JobRequest : Migration
    {
        /// <summary>The table; built only if it is missing.</summary>
        public const string CreateSql = """
            IF OBJECT_ID(N'itg.JobRequest', N'U') IS NULL
            BEGIN
                CREATE TABLE itg.JobRequest
                (
                    UserId int NOT NULL,
                    JobId nvarchar(100) NOT NULL,
                    RequestedAt datetime2(3) NOT NULL,
                    CONSTRAINT PK_JobRequest PRIMARY KEY CLUSTERED (UserId, JobId)
                );
                CREATE NONCLUSTERED INDEX IX_JobRequest_Job ON itg.JobRequest (JobId);
                CREATE NONCLUSTERED INDEX IX_JobRequest_Latest ON itg.JobRequest (UserId, RequestedAt DESC);
            END;
            IF INDEXPROPERTY(OBJECT_ID(N'itg.JobProgress'), N'IX_JobProgress_Own_Failed', 'IndexID') IS NULL
                CREATE NONCLUSTERED INDEX IX_JobProgress_Own_Failed ON itg.JobProgress (CreatedByUserId, UpdatedAt DESC) WHERE [State] = N'Failed';
            IF INDEXPROPERTY(OBJECT_ID(N'itg.JobProgress'), N'IX_JobProgress_Own_Outside', 'IndexID') IS NULL
                CREATE NONCLUSTERED INDEX IX_JobProgress_Own_Outside ON itg.JobProgress (CreatedByUserId, UpdatedAt DESC)
                    WHERE [Lane] IS NULL AND [State] IN ('Queued', 'Running');
            """;

        /// <summary>The jobs already there that a person has certainly asked for.</summary>
        public const string FillSql = """
            INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
            SELECT p.CreatedByUserId, p.JobId, ISNULL(p.CreatedAt, p.StartedAt)
              FROM itg.JobProgress AS p
             WHERE p.CreatedByUserId IS NOT NULL
               AND p.FanOutParentJobId IS NULL
               AND (p.JobCode IN (N'Ecr.Application.Ports.IExcelExportJob', N'Ecr.Application.Ports.IExcelImportJob',
                                  N'Ecr.Application.Ports.IMigrateDocumentVersionJob', N'Ecr.Application.Ports.IConsistencyCheckJob',
                                  N'Ecr.Application.Ports.IUnarchiveProjectJob', N'Ecr.Application.Ports.ISourceRefreshJob')
                    OR (p.JobCode = N'Ecr.Application.Ports.IRecalculationJob'
                        AND CASE WHEN ISJSON(p.Payload) = 1
                                 THEN CASE WHEN JSON_QUERY(p.Payload, N'$.screenPeriods') IS NOT NULL
                                           THEN TRY_CAST(JSON_VALUE(p.Payload, N'$.triggeredByUserId') AS int) END END = p.CreatedByUserId))
               AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS r WHERE r.UserId = p.CreatedByUserId AND r.JobId = p.JobId);
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreateSql);

            // Of its own batch: the names of a new table are not known to the batch that creates it.
            migrationBuilder.Sql("EXEC sys.sp_executesql N'" + FillSql.Replace("'", "''") + "';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(
                """
                DROP INDEX IF EXISTS IX_JobProgress_Own_Failed ON itg.JobProgress;
                DROP INDEX IF EXISTS IX_JobProgress_Own_Outside ON itg.JobProgress;
                DROP TABLE IF EXISTS itg.JobRequest;
                """);
    }
}
