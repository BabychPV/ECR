using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GAS01CompositionEntity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "gas");

            migrationBuilder.CreateSequence<int>(
                name: "StreamIdSeq",
                schema: "gas");

            migrationBuilder.CreateTable(
                name: "Stream",
                schema: "gas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Number = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Name = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    IsOnshore = table.Column<bool>(type: "bit", nullable: false),
                    IsSour = table.Column<bool>(type: "bit", nullable: false),
                    IsHmb = table.Column<bool>(type: "bit", nullable: false),
                    HmbDoc = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    StreamGroup = table.Column<int>(type: "int", nullable: true),
                    IsHidden = table.Column<bool>(type: "bit", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    SourceEntryId = table.Column<int>(type: "int", nullable: true),
                    ChangedByUserId = table.Column<int>(type: "int", nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodEndColumn", true),
                    PeriodStart = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodStartColumn", true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GasStream", x => x.Id);
                })
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "StreamHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.CreateTable(
                name: "Case",
                schema: "gas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StreamId = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    ChangedByUserId = table.Column<int>(type: "int", nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodEndColumn", true),
                    PeriodStart = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodStartColumn", true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GasCase", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GasCase_Stream",
                        column: x => x.StreamId,
                        principalSchema: "gas",
                        principalTable: "Stream",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CaseHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.CreateTable(
                name: "CompositionVersion",
                schema: "gas",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CaseId = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ValidFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                    TemperatureC = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    DensityOp = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    MwHysys = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    Z = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    RuleParse = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    NoComposition = table.Column<bool>(type: "bit", nullable: false),
                    SourceAliases = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    LegacyTypeId = table.Column<long>(type: "bigint", nullable: true),
                    LegacyCompositionId = table.Column<long>(type: "bigint", nullable: true),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    SourceEntryId = table.Column<int>(type: "int", nullable: true),
                    ChangedByUserId = table.Column<int>(type: "int", nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodEndColumn", true),
                    PeriodStart = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodStartColumn", true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GasCompositionVersion", x => x.Id);
                    table.CheckConstraint("CK_GasCompositionVersion_Period", "ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo");
                    table.ForeignKey(
                        name: "FK_GasCompositionVersion_Case",
                        column: x => x.CaseId,
                        principalSchema: "gas",
                        principalTable: "Case",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CompositionVersionHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.CreateTable(
                name: "CompositionValue",
                schema: "gas",
                columns: table => new
                {
                    VersionId = table.Column<long>(type: "bigint", nullable: false),
                    ComponentEntryId = table.Column<int>(type: "int", nullable: false),
                    MolPct = table.Column<decimal>(type: "decimal(34,16)", precision: 34, scale: 16, nullable: true),
                    PeriodEnd = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodEndColumn", true),
                    PeriodStart = table.Column<DateTime>(type: "datetime2(3)", precision: 3, nullable: false)
                        .Annotation("SqlServer:TemporalIsPeriodStartColumn", true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GasCompositionValue", x => new { x.VersionId, x.ComponentEntryId });
                    table.ForeignKey(
                        name: "FK_GasCompositionValue_Component",
                        column: x => x.ComponentEntryId,
                        principalSchema: "dic",
                        principalTable: "RegistryEntry",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_GasCompositionValue_Version",
                        column: x => x.VersionId,
                        principalSchema: "gas",
                        principalTable: "CompositionVersion",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CompositionValueHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.CreateIndex(
                name: "UQ_GasCase_Name",
                schema: "gas",
                table: "Case",
                columns: new[] { "StreamId", "Name" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_GasCompositionValue_Component",
                schema: "gas",
                table: "CompositionValue",
                column: "ComponentEntryId");

            migrationBuilder.CreateIndex(
                name: "UQ_GasCompositionVersion_Code",
                schema: "gas",
                table: "CompositionVersion",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_GasCompositionVersion_From",
                schema: "gas",
                table: "CompositionVersion",
                columns: new[] { "CaseId", "ValidFrom" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UQ_GasCompositionVersion_Source",
                schema: "gas",
                table: "CompositionVersion",
                column: "SourceEntryId",
                unique: true,
                filter: "[SourceEntryId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UQ_GasStream_Code",
                schema: "gas",
                table: "Stream",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_GasStream_Name",
                schema: "gas",
                table: "Stream",
                columns: new[] { "Name", "IsOnshore" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UQ_GasStream_Source",
                schema: "gas",
                table: "Stream",
                column: "SourceEntryId",
                unique: true,
                filter: "[SourceEntryId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CompositionValue",
                schema: "gas")
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CompositionValueHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.DropTable(
                name: "CompositionVersion",
                schema: "gas")
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CompositionVersionHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.DropTable(
                name: "Case",
                schema: "gas")
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "CaseHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.DropTable(
                name: "Stream",
                schema: "gas")
                .Annotation("SqlServer:IsTemporal", true)
                .Annotation("SqlServer:TemporalHistoryTableName", "StreamHistory")
                .Annotation("SqlServer:TemporalHistoryTableSchema", "gas")
                .Annotation("SqlServer:TemporalPeriodEndColumnName", "PeriodEnd")
                .Annotation("SqlServer:TemporalPeriodStartColumnName", "PeriodStart");

            migrationBuilder.DropSequence(
                name: "StreamIdSeq",
                schema: "gas");
        }
    }
}
