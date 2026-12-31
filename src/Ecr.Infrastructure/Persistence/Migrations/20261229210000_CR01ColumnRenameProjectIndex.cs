using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The indexes for the question what the moves of one project have renamed: from a project to its pairs, and the obsolete global pairs alone. The keys of both
    /// tables begin with a column, so the question read the pairs of all projects.
    /// And <c>EditedAt</c> in the index of the chats: the revision of some months of a chat counts the edits, and every poll went to the row of each message for it.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The way back removes
    /// the two indexes, gives that of the chats its former columns, and loses nothing: no question names them, so either version of the
    /// program works with them and without.
    /// <c>SheetCode</c> stays out of the index of the chats: only a table whose code stands in two sheets is asked by it. Without <c>ONLINE</c> (Standard, Express)
    /// the table of the chats is blocked for the seconds its index takes.
    /// ⚠ One of them is filtered: whoever writes to <c>cfg.ColumnRename</c> needs <c>QUOTED_IDENTIFIER ON</c> (<c>sqlcmd -I</c>), as the program has it.
    /// </remarks>
    public partial class CR01ColumnRenameProjectIndex : Migration
    {
        /// <summary>The index of the chats with the moment of the edit, or as it was before; built only where it is not so already.</summary>
        private static string ChatSql(string engineEdition, bool withEdits)
            => $"""
                DECLARE @cr01Chat nvarchar(max), @cr01ChatId int = INDEXPROPERTY(OBJECT_ID(N'doc.TableDiscussionMessage'), N'IX_TableDiscussionMessage_Chat', 'IndexID');
                IF @cr01ChatId IS NULL OR {(withEdits ? "NOT " : string.Empty)}EXISTS (
                    SELECT 1 FROM sys.index_columns AS k
                     WHERE k.object_id = OBJECT_ID(N'doc.TableDiscussionMessage') AND k.index_id = @cr01ChatId AND COL_NAME(k.object_id, k.column_id) = N'EditedAt')
                BEGIN
                    SET @cr01Chat = N'CREATE NONCLUSTERED INDEX IX_TableDiscussionMessage_Chat ON doc.TableDiscussionMessage (DocumentId, TableDefCode, SheetCopyKey, Id DESC) '
                        + N'INCLUDE (PeriodKey, AuthorUserId, CreatedAt, DeletedAt{(withEdits ? ", EditedAt" : string.Empty)}) WITH (DROP_EXISTING = '
                        + CASE WHEN @cr01ChatId IS NULL THEN N'OFF' ELSE N'ON' END
                        + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N', ONLINE = ON);' ELSE N');' END;
                    EXEC sys.sp_executesql @cr01Chat;
                END;
                """;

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

                """
                + ChatSql(engineEdition, withEdits: true);

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("""
                DROP INDEX IF EXISTS IX_ColumnRenameProject_Project ON cfg.ColumnRenameProject;
                DROP INDEX IF EXISTS IX_ColumnRename_LegacyGlobal ON cfg.ColumnRename;

                """
                + ChatSql(D450DocumentOwnerIndex.EngineEditionExpression, withEdits: false));
    }
}
