using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The index that leads from a document to all its sheets, originals and copies (F304). The two unique ones hold either the originals or the copies, so a
    /// question that wants both read the sheets of all documents: the numbers above the list of documents, the readiness of a year for the archive, the campaign.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The way back
    /// removes the index and loses nothing. The questions that ask for it by <c>FORCESEEK</c> do not name it, but without it they do not answer: the program
    /// of this version needs this migration, the former program does not.
    /// </remarks>
    public partial class DS01DocumentSheetIndex : Migration
    {
        /// <summary>The statement that builds the index if it is missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                IF INDEXPROPERTY(OBJECT_ID(N'doc.DocumentSheet'), N'IX_DocumentSheet_Document', 'IndexID') IS NULL
                BEGIN
                    DECLARE @ds01Create nvarchar(max) =
                        N'CREATE NONCLUSTERED INDEX IX_DocumentSheet_Document ON doc.DocumentSheet (DocumentId) INCLUDE (SheetDefId, IsIncluded, CopyOfId, CopyOrdinal, NameOverrideL10n)'
                        + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                    EXEC sys.sp_executesql @ds01Create;
                END;
                """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("DROP INDEX IF EXISTS IX_DocumentSheet_Document ON doc.DocumentSheet;");
    }
}
