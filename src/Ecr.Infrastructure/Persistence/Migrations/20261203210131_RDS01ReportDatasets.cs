using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RDS01ReportDatasets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReportDataset",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    NameL10n = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    DescriptionL10n = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Consumer = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDataset", x => x.Id);
                    table.CheckConstraint("CK_ReportDataset_Code", "[Code] NOT LIKE '%[^A-Za-z0-9_]%' AND LEN([Code]) > 0");
                });

            migrationBuilder.CreateTable(
                name: "ReportDatasetRevision",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    DatasetId = table.Column<int>(type: "int", nullable: false),
                    Revision = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<byte>(type: "tinyint", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    PublishedByUserId = table.Column<int>(type: "int", nullable: true),
                    PublishReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false),
                    DraftSavedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDatasetRevision", x => x.Id);
                    table.CheckConstraint("CK_ReportDatasetRevision_Published", "[Status] = 0 OR ([PublishedAt] IS NOT NULL AND [PublishedByUserId] IS NOT NULL AND [PublishReason] IS NOT NULL)");
                    table.CheckConstraint("CK_ReportDatasetRevision_Status", "[Status] BETWEEN 0 AND 2");
                    table.ForeignKey(
                        name: "FK_ReportDatasetRevision_Dataset",
                        column: x => x.DatasetId,
                        principalSchema: "cfg",
                        principalTable: "ReportDataset",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReportDatasetRevision_User",
                        column: x => x.PublishedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReportDatasetColumn",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RevisionId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Kind = table.Column<byte>(type: "tinyint", nullable: false),
                    NameL10n = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDatasetColumn", x => x.Id);
                    table.CheckConstraint("CK_ReportDatasetColumn_Code", "[Code] NOT LIKE '%[^A-Za-z0-9_]%' AND LEN([Code]) > 0");
                    table.CheckConstraint("CK_ReportDatasetColumn_Kind", "[Kind] BETWEEN 0 AND 4");
                    table.ForeignKey(
                        name: "FK_ReportDatasetColumn_Revision",
                        column: x => x.RevisionId,
                        principalSchema: "cfg",
                        principalTable: "ReportDatasetRevision",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReportDatasetSource",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RevisionId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<int>(type: "int", nullable: false),
                    Label = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    TemplateCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SheetCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    TableCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Shape = table.Column<byte>(type: "tinyint", nullable: false),
                    FromYearMonth = table.Column<int>(type: "int", nullable: true),
                    ToYearMonth = table.Column<int>(type: "int", nullable: true),
                    TemplateVersionsJson = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    RowFilterJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    JoinsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SucceedsSourceOrdinal = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDatasetSource", x => x.Id);
                    table.CheckConstraint("CK_ReportDatasetSource_Bounds", "([FromYearMonth] IS NULL OR ([FromYearMonth] BETWEEN 190001 AND 999912 AND [FromYearMonth] % 100 BETWEEN 1 AND 12)) AND ([ToYearMonth] IS NULL OR ([ToYearMonth] BETWEEN 190001 AND 999912 AND [ToYearMonth] % 100 BETWEEN 1 AND 12)) AND ([FromYearMonth] IS NULL OR [ToYearMonth] IS NULL OR [FromYearMonth] <= [ToYearMonth])");
                    table.CheckConstraint("CK_ReportDatasetSource_Ordinal", "[Ordinal] >= 1");
                    table.CheckConstraint("CK_ReportDatasetSource_Shape", "[Shape] IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_ReportDatasetSource_Revision",
                        column: x => x.RevisionId,
                        principalSchema: "cfg",
                        principalTable: "ReportDatasetRevision",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReportDatasetMap",
                schema: "cfg",
                columns: table => new
                {
                    SourceId = table.Column<int>(type: "int", nullable: false),
                    ColumnId = table.Column<int>(type: "int", nullable: false),
                    RevisionId = table.Column<int>(type: "int", nullable: false),
                    Kind = table.Column<byte>(type: "tinyint", nullable: false),
                    ArgsJson = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportDatasetMap", x => new { x.SourceId, x.ColumnId });
                    table.CheckConstraint("CK_ReportDatasetMap_Kind", "[Kind] BETWEEN 0 AND 4");
                    table.ForeignKey(
                        name: "FK_ReportDatasetMap_Column",
                        column: x => x.ColumnId,
                        principalSchema: "cfg",
                        principalTable: "ReportDatasetColumn",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReportDatasetMap_Revision",
                        column: x => x.RevisionId,
                        principalSchema: "cfg",
                        principalTable: "ReportDatasetRevision",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReportDatasetMap_Source",
                        column: x => x.SourceId,
                        principalSchema: "cfg",
                        principalTable: "ReportDatasetSource",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDataset_Code",
                schema: "cfg",
                table: "ReportDataset",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDatasetColumn_Code",
                schema: "cfg",
                table: "ReportDatasetColumn",
                columns: new[] { "RevisionId", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDatasetColumn_Ordinal",
                schema: "cfg",
                table: "ReportDatasetColumn",
                columns: new[] { "RevisionId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReportDatasetMap_Column",
                schema: "cfg",
                table: "ReportDatasetMap",
                column: "ColumnId");

            migrationBuilder.CreateIndex(
                name: "IX_ReportDatasetMap_Revision",
                schema: "cfg",
                table: "ReportDatasetMap",
                column: "RevisionId");

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDatasetRevision_Number",
                schema: "cfg",
                table: "ReportDatasetRevision",
                columns: new[] { "DatasetId", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDatasetRevision_Published",
                schema: "cfg",
                table: "ReportDatasetRevision",
                column: "DatasetId",
                unique: true,
                filter: "[Status] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_ReportDatasetSource_Table",
                schema: "cfg",
                table: "ReportDatasetSource",
                columns: new[] { "TemplateCode", "SheetCode", "TableCode" });

            migrationBuilder.CreateIndex(
                name: "UQ_ReportDatasetSource_Ordinal",
                schema: "cfg",
                table: "ReportDatasetSource",
                columns: new[] { "RevisionId", "Ordinal" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReportDatasetMap",
                schema: "cfg");

            migrationBuilder.DropTable(
                name: "ReportDatasetColumn",
                schema: "cfg");

            migrationBuilder.DropTable(
                name: "ReportDatasetSource",
                schema: "cfg");

            migrationBuilder.DropTable(
                name: "ReportDatasetRevision",
                schema: "cfg");

            migrationBuilder.DropTable(
                name: "ReportDataset",
                schema: "cfg");
        }
    }
}
