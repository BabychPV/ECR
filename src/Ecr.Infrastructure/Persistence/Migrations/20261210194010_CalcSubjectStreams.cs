using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CalcSubjectStreams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EventIdColumn",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModifiedColumn",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PermitFormColumn",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PermitTypeCode",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RangeColumn",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScheduleCron",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourceEntityId",
                schema: "calc",
                table: "CalcSubject",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UnpackColumnPattern",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UnpackDropWithoutSeparator",
                schema: "calc",
                table: "CalcSubject",
                type: "bit",
                nullable: false,
                defaultValue: false)
                .Annotation("Relational:DefaultConstraintName", "DF_CalcSubject_UnpackDrop");

            migrationBuilder.AddColumn<string>(
                name: "UnpackKeySlots",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "UnpackKind",
                schema: "calc",
                table: "CalcSubject",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0)
                .Annotation("Relational:DefaultConstraintName", "DF_CalcSubject_UnpackKind");

            migrationBuilder.AddColumn<string>(
                name: "UnpackSeparator",
                schema: "calc",
                table: "CalcSubject",
                type: "nvarchar(4)",
                maxLength: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CalcSubjectMethodologyRule",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<short>(type: "smallint", nullable: false),
                    Column = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Op = table.Column<byte>(type: "tinyint", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    MethodologyId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectMethodologyRule", x => new { x.CalcSubjectId, x.Ordinal });
                    table.CheckConstraint("CK_CalcSubjectMethodologyRule_Op", "[Op] BETWEEN 1 AND 5");
                    table.ForeignKey(
                        name: "FK_CalcSubjectMethodologyRule_Methodology",
                        column: x => x.MethodologyId,
                        principalSchema: "calc",
                        principalTable: "Methodology",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CalcSubjectMethodologyRule_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectPermitRule",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<short>(type: "smallint", nullable: false),
                    Op = table.Column<byte>(type: "tinyint", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PermitFlagField = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectPermitRule", x => new { x.CalcSubjectId, x.Ordinal });
                    table.CheckConstraint("CK_CalcSubjectPermitRule_Op", "[Op] BETWEEN 1 AND 5");
                    table.ForeignKey(
                        name: "FK_CalcSubjectPermitRule_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectProject",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    OffsetBeforeDays = table.Column<short>(type: "smallint", nullable: false),
                    OffsetAfterDays = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectProject", x => new { x.CalcSubjectId, x.ProjectId });
                    table.CheckConstraint("CK_CalcSubjectProject_Offsets", "[OffsetBeforeDays] BETWEEN 0 AND 366 AND [OffsetAfterDays] BETWEEN 0 AND 366");
                    table.ForeignKey(
                        name: "FK_CalcSubjectProject_Project",
                        column: x => x.ProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CalcSubjectProject_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectSlot",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<short>(type: "smallint", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DataType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectSlot", x => new { x.CalcSubjectId, x.Ordinal });
                    table.ForeignKey(
                        name: "FK_CalcSubjectSlot_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectSourceRow",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    RowKey = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    EventId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    SourceTime = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    PeriodKey = table.Column<int>(type: "int", nullable: false),
                    RowDate = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ModifiedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    ValuesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ValuesHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    SyncedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectSourceRow", x => new { x.CalcSubjectId, x.RowKey });
                    table.ForeignKey(
                        name: "FK_CalcSubjectSourceRow_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectSyncState",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    RangeSignature = table.Column<string>(type: "varchar(2000)", unicode: false, maxLength: 2000, nullable: true),
                    WatermarkModified = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LastReconcileAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LastSyncAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    LastStatus = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    SourceRows = table.Column<int>(type: "int", nullable: false),
                    DeletedRows = table.Column<int>(type: "int", nullable: false),
                    SkippedDeletes = table.Column<int>(type: "int", nullable: false),
                    DroppedSlots = table.Column<int>(type: "int", nullable: false),
                    ApprovedConflicts = table.Column<int>(type: "int", nullable: false),
                    Message = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    DirtyPeriods = table.Column<string>(type: "varchar(4000)", unicode: false, maxLength: 4000, nullable: true),
                    DeferredPeriods = table.Column<string>(type: "varchar(4000)", unicode: false, maxLength: 4000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectSyncState", x => x.CalcSubjectId);
                    table.ForeignKey(
                        name: "FK_CalcSubjectSyncState_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectViewColumn",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<short>(type: "smallint", nullable: false),
                    Kind = table.Column<byte>(type: "tinyint", nullable: false),
                    SourceName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ColumnName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DataType = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    IsVisible = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectViewColumn", x => new { x.CalcSubjectId, x.Ordinal });
                    table.CheckConstraint("CK_CalcSubjectViewColumn_Kind", "[Kind] BETWEEN 1 AND 4");
                    table.ForeignKey(
                        name: "FK_CalcSubjectViewColumn_Subject",
                        column: x => x.CalcSubjectId,
                        principalSchema: "calc",
                        principalTable: "CalcSubject",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CalcSubjectProjectFilter",
                schema: "calc",
                columns: table => new
                {
                    CalcSubjectId = table.Column<int>(type: "int", nullable: false),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    Ordinal = table.Column<short>(type: "smallint", nullable: false),
                    Column = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    Op = table.Column<byte>(type: "tinyint", nullable: false),
                    Value = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CalcSubjectProjectFilter", x => new { x.CalcSubjectId, x.ProjectId, x.Ordinal });
                    table.CheckConstraint("CK_CalcSubjectProjectFilter_Op", "[Op] BETWEEN 1 AND 5");
                    table.ForeignKey(
                        name: "FK_CalcSubjectProjectFilter_Link",
                        columns: x => new { x.CalcSubjectId, x.ProjectId },
                        principalSchema: "calc",
                        principalTable: "CalcSubjectProject",
                        principalColumns: new[] { "CalcSubjectId", "ProjectId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CalcSubject_Stream",
                schema: "calc",
                table: "CalcSubject",
                sql: "[SourceEntityId] IS NULL OR [EventIdColumn] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CalcSubject_UnpackKind",
                schema: "calc",
                table: "CalcSubject",
                sql: "[UnpackKind] IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubject_SourceEntity",
                schema: "calc",
                table: "CalcSubject",
                column: "SourceEntityId",
                filter: "[SourceEntityId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectMethodologyRule_Methodology",
                schema: "calc",
                table: "CalcSubjectMethodologyRule",
                column: "MethodologyId");

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectProject_Project",
                schema: "calc",
                table: "CalcSubjectProject",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectSourceRow_Period",
                schema: "calc",
                table: "CalcSubjectSourceRow",
                columns: new[] { "CalcSubjectId", "PeriodKey" });

            migrationBuilder.CreateIndex(
                name: "IX_CalcSubjectSourceRow_Range",
                schema: "calc",
                table: "CalcSubjectSourceRow",
                columns: new[] { "CalcSubjectId", "SourceTime" });

            migrationBuilder.CreateIndex(
                name: "UX_CalcSubjectViewColumn_Name",
                schema: "calc",
                table: "CalcSubjectViewColumn",
                columns: new[] { "CalcSubjectId", "ColumnName" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CalcSubject_SourceEntity",
                schema: "calc",
                table: "CalcSubject",
                column: "SourceEntityId",
                principalSchema: "ext",
                principalTable: "SourceEntity",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CalcSubject_SourceEntity",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropIndex(
                name: "IX_CalcSubject_SourceEntity",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropTable(
                name: "CalcSubjectMethodologyRule",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectPermitRule",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectProjectFilter",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectSlot",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectSourceRow",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectSyncState",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectViewColumn",
                schema: "calc");

            migrationBuilder.DropTable(
                name: "CalcSubjectProject",
                schema: "calc");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CalcSubject_Stream",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CalcSubject_UnpackKind",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "EventIdColumn",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "ModifiedColumn",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "PermitFormColumn",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "PermitTypeCode",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "RangeColumn",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "ScheduleCron",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "SourceEntityId",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "UnpackColumnPattern",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "UnpackDropWithoutSeparator",
                schema: "calc",
                table: "CalcSubject")
                .Annotation("Relational:DefaultConstraintName", "DF_CalcSubject_UnpackDrop");

            migrationBuilder.DropColumn(
                name: "UnpackKeySlots",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "UnpackKind",
                schema: "calc",
                table: "CalcSubject")
                .Annotation("Relational:DefaultConstraintName", "DF_CalcSubject_UnpackKind");

            migrationBuilder.DropColumn(
                name: "UnpackSeparator",
                schema: "calc",
                table: "CalcSubject");
        }
    }
}
