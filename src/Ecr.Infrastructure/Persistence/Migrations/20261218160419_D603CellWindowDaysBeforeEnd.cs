using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ D-603 (N днів до кінця місяця, N = 1…28): день межі вікна прив'язки комірки — <c>smallint</c> −27…31 замість
    /// <c>tinyint</c> 0…31; −k — останній день місяця мінус k. Наявні рядки (0…31) не змінюються.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>IX_CellSourceBinding_Table</c> містить обидві колонки в INCLUDE — генератор SQL Server перебудовує його сам.
    /// Down: від'ємний день у <c>tinyint</c> не вміщується — він стає <c>0</c> (останній день місяця, найближча межа, яку
    /// знала стара схема).
    /// </remarks>
    public partial class D603CellWindowDaysBeforeEnd : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CSB_Window",
                schema: "ext",
                table: "CellSourceBinding");

            // Індекс IX_CellSourceBinding_Table включає StartDay/EndDay (INCLUDE) — ALTER COLUMN без зняття індексу падає.
            migrationBuilder.DropIndex(
                name: "IX_CellSourceBinding_Table",
                schema: "ext",
                table: "CellSourceBinding");

            migrationBuilder.AlterColumn<short>(
                name: "StartDay",
                schema: "ext",
                table: "CellSourceBinding",
                type: "smallint",
                nullable: false,
                oldClrType: typeof(byte),
                oldType: "tinyint");

            migrationBuilder.AlterColumn<short>(
                name: "EndDay",
                schema: "ext",
                table: "CellSourceBinding",
                type: "smallint",
                nullable: false,
                oldClrType: typeof(byte),
                oldType: "tinyint");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CSB_Window",
                schema: "ext",
                table: "CellSourceBinding",
                sql: "StartMonthOffset BETWEEN -12 AND 12 AND EndMonthOffset BETWEEN -12 AND 12 AND StartDay BETWEEN -27 AND 31 AND EndDay BETWEEN -27 AND 31 AND StartHour BETWEEN 0 AND 23 AND EndHour BETWEEN 0 AND 23");
            migrationBuilder.CreateIndex(
                name: "IX_CellSourceBinding_Table",
                schema: "ext",
                table: "CellSourceBinding",
                column: "TableDefId",
                filter: "[IsActive] = 1")
                .Annotation("SqlServer:Include", new[] { "ColumnDefId", "RowKey", "EntityFieldMapId", "Aggregation", "IsStep", "WindowKind", "StartMonthOffset", "StartDay", "StartHour", "EndMonthOffset", "EndDay", "EndHour", "AllowManualOverride" });

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CSB_Window",
                schema: "ext",
                table: "CellSourceBinding");

            migrationBuilder.Sql(
                "UPDATE ext.CellSourceBinding SET StartDay = CASE WHEN StartDay < 0 THEN 0 ELSE StartDay END, "
                + "EndDay = CASE WHEN EndDay < 0 THEN 0 ELSE EndDay END WHERE StartDay < 0 OR EndDay < 0;");

            // Індекс IX_CellSourceBinding_Table включає StartDay/EndDay (INCLUDE) — ALTER COLUMN без зняття індексу падає.
            migrationBuilder.DropIndex(
                name: "IX_CellSourceBinding_Table",
                schema: "ext",
                table: "CellSourceBinding");

            migrationBuilder.AlterColumn<byte>(
                name: "StartDay",
                schema: "ext",
                table: "CellSourceBinding",
                type: "tinyint",
                nullable: false,
                oldClrType: typeof(short),
                oldType: "smallint");

            migrationBuilder.AlterColumn<byte>(
                name: "EndDay",
                schema: "ext",
                table: "CellSourceBinding",
                type: "tinyint",
                nullable: false,
                oldClrType: typeof(short),
                oldType: "smallint");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CSB_Window",
                schema: "ext",
                table: "CellSourceBinding",
                sql: "StartMonthOffset BETWEEN -12 AND 12 AND EndMonthOffset BETWEEN -12 AND 12 AND StartDay BETWEEN 0 AND 31 AND EndDay BETWEEN 0 AND 31 AND StartHour BETWEEN 0 AND 23 AND EndHour BETWEEN 0 AND 23");
            migrationBuilder.CreateIndex(
                name: "IX_CellSourceBinding_Table",
                schema: "ext",
                table: "CellSourceBinding",
                column: "TableDefId",
                filter: "[IsActive] = 1")
                .Annotation("SqlServer:Include", new[] { "ColumnDefId", "RowKey", "EntityFieldMapId", "Aggregation", "IsStep", "WindowKind", "StartMonthOffset", "StartDay", "StartHour", "EndMonthOffset", "EndDay", "EndHour", "AllowManualOverride" });

        }
    }
}
