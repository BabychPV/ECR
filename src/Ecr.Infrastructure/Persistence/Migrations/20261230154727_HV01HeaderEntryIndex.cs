using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The index that leads from an entry of a registry (a permit) to the documents whose header holds it. The key of the table begins with the document, so the
    /// permits to renew read every header value between the first and the last document that is asked about, also those of other projects.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The way back
    /// removes the index and loses nothing. The search for the permits to renew asks for it by <c>FORCESEEK</c> without naming it, and does not answer
    /// without it: the program of this version needs this migration, the former program does not.
    /// ⚠ It is filtered: whoever writes to <c>doc.DocumentHeaderValue</c> needs <c>QUOTED_IDENTIFIER ON</c> (<c>sqlcmd -I</c>), as the program has it.
    /// </remarks>
    public partial class HV01HeaderEntryIndex : Migration
    {
        /// <summary>The statement that builds the index if it is missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                IF INDEXPROPERTY(OBJECT_ID(N'doc.DocumentHeaderValue'), N'IX_DocumentHeaderValue_Entry', 'IndexID') IS NULL
                BEGIN
                    DECLARE @hv01Create nvarchar(max) =
                        N'CREATE NONCLUSTERED INDEX IX_DocumentHeaderValue_Entry ON doc.DocumentHeaderValue (ValueRegistryEntryId, DocumentId) WHERE ValueRegistryEntryId IS NOT NULL'
                        + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                    EXEC sys.sp_executesql @hv01Create;
                END;
                """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("DROP INDEX IF EXISTS IX_DocumentHeaderValue_Entry ON doc.DocumentHeaderValue;");
    }
}
