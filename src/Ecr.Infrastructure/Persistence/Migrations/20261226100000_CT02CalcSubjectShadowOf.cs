using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F198: a stream says itself which calculation it is a shadow of. The mark is filled once by the rule that was read from the codes before:
    /// the stream X_PI beside the calculation X is a shadow of X.
    /// </summary>
    /// <remarks>
    /// A shadow has no shadow: a chain of endings is filled with the calculation at its beginning, all its streams are left out of the reports
    /// as before. The way back returns to the rule of the codes: a shadow with another code is counted as a calculation of its own again, and a
    /// stream X_PI without a mark is left out of the reports beside X, so the marks are printed before the column goes.
    /// </remarks>
    public partial class CT02CalcSubjectShadowOf : Migration
    {
        private const string Fill = """
            EXEC sys.sp_executesql N'
            UPDATE s SET ShadowOfId = b.Id
              FROM calc.CalcSubject AS s
              JOIN calc.CalcSubject AS b ON s.Code = b.Code + N''_PI'';
            DECLARE @ct02Line nvarchar(2000) = CONCAT(N''CT02: streams marked as shadows by their codes: '', @@ROWCOUNT);
            PRINT @ct02Line;
            WHILE EXISTS (SELECT 1 FROM calc.CalcSubject AS s JOIN calc.CalcSubject AS b ON b.Id = s.ShadowOfId WHERE b.ShadowOfId IS NOT NULL)
                UPDATE s SET ShadowOfId = b.ShadowOfId
                  FROM calc.CalcSubject AS s
                  JOIN calc.CalcSubject AS b ON b.Id = s.ShadowOfId
                 WHERE b.ShadowOfId IS NOT NULL;';
            """;

        private const string PrintMarks = """
            EXEC sys.sp_executesql N'
            DECLARE @ct02Line nvarchar(2000) = (SELECT CONCAT(N''CT02: marks of shadow streams, lost by this step: '', COUNT(*))
                                                  FROM calc.CalcSubject WHERE ShadowOfId IS NOT NULL);
            PRINT @ct02Line;
            DECLARE ct02Marks CURSOR LOCAL FAST_FORWARD FOR
                SELECT CONCAT(N''CT02: stream '', s.Code, N'' (id '', s.Id, N'') is a shadow of '', b.Code, N'' (id '', b.Id, N'')'',
                              CASE WHEN EXISTS (SELECT 1 FROM calc.CalcSubject AS x WHERE s.Code = x.Code + N''_PI'') THEN N''''
                                   ELSE N'': counted in the reports from now on'' END)
                  FROM calc.CalcSubject AS s
                  JOIN calc.CalcSubject AS b ON b.Id = s.ShadowOfId
                 ORDER BY s.Id;
            OPEN ct02Marks;
            FETCH NEXT FROM ct02Marks INTO @ct02Line;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                PRINT @ct02Line;
                FETCH NEXT FROM ct02Marks INTO @ct02Line;
            END
            CLOSE ct02Marks;
            DEALLOCATE ct02Marks;';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ShadowOfId",
                schema: "calc",
                table: "CalcSubject",
                type: "int",
                nullable: true);

            migrationBuilder.Sql(Fill);

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject",
                column: "ShadowOfId",
                filter: "[ShadowOfId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject",
                sql: "[ShadowOfId] <> [Id]");

            migrationBuilder.AddForeignKey(
                name: "FK_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject",
                column: "ShadowOfId",
                principalSchema: "calc",
                principalTable: "CalcSubject",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PrintMarks);

            migrationBuilder.DropForeignKey(
                name: "FK_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropIndex(
                name: "IX_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CalcSubject_ShadowOf",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "ShadowOfId",
                schema: "calc",
                table: "CalcSubject");
        }
    }
}
