using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The indexes for the question what the moves of one project have renamed: from a project to its pairs, and the obsolete global pairs alone. The keys of both
    /// tables begin with a column, so the question read the pairs of all projects.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The way back removes
    /// both indexes and loses nothing: no question names them, so either version of the program works with them and without.
    /// ⚠ One of them is filtered: whoever writes to <c>cfg.ColumnRename</c> needs <c>QUOTED_IDENTIFIER ON</c> (<c>sqlcmd -I</c>), as the program has it.
    /// </remarks>
    public partial class CR01ColumnRenameProjectIndex : Migration
    {
        /// <summary>The statements that build the indexes if they are missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                DECLARE @cr01Online nvarchar(40) = CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                DECLARE @cr01Create nvarchar(max);
                IF INDEXPROPERTY(OBJECT_ID(N'cfg.ColumnRenameProject'), N'IX_ColumnRenameProject_Project', 'IndexID') IS NULL
                BEGIN
                    SET @cr01Create = N'CREATE NONCLUSTERED INDEX IX_ColumnRenameProject_Project ON cfg.ColumnRenameProject (ProjectId, FromColumnDefId, ToColumnDefId)'
                        + @cr01Online;
                    EXEC sys.sp_executesql @cr01Create;
                END;
                IF INDEXPROPERTY(OBJECT_ID(N'cfg.ColumnRename'), N'IX_ColumnRename_LegacyGlobal', 'IndexID') IS NULL
                BEGIN
                    SET @cr01Create = N'CREATE NONCLUSTERED INDEX IX_ColumnRename_LegacyGlobal ON cfg.ColumnRename (FromColumnDefId, ToColumnDefId) WHERE IsLegacyGlobal = 1'
                        + @cr01Online;
                    EXEC sys.sp_executesql @cr01Create;
                END;
                """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("""
                DROP INDEX IF EXISTS IX_ColumnRenameProject_Project ON cfg.ColumnRenameProject;
                DROP INDEX IF EXISTS IX_ColumnRename_LegacyGlobal ON cfg.ColumnRename;
                """);
    }
}
