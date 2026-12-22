using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskDependencies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ============================================================
            // TASK DEPENDENCIES (Task 4)
            // ------------------------------------------------------------
            // One new table for personal AND group task prerequisites.
            // No existing table is touched, so existing rows are
            // unaffected.
            //
            //   FK_TaskDependencies_Task             -> Tasks(Id) CASCADE
            //   FK_TaskDependencies_PrerequisiteTask -> Tasks(Id) RESTRICT
            //   FK_TaskDependencies_CreatedBy        -> Users(Id) (no action)
            //   UX_TaskDependencies_Task_DependsOn   unique (TaskId, DependsOnTaskId)
            //   CK_TaskDependencies_NotSelf          TaskId <> DependsOnTaskId
            //
            // An EF-generated migration for this model also tried to ALTER
            // Users.LastLatitude / LastLongitude from float to decimal(9,6).
            // That change belongs to an older, already-applied fix (the User
            // CLR type is decimal and the DbContext maps decimal(9,6)); it is
            // unrelated to dependencies and was deliberately left out — the
            // same decision documented in AddTaskAttachments — so this
            // migration cannot fail on an existing database or touch a
            // column that already holds data.
            // ============================================================
            migrationBuilder.CreateTable(
                name: "TaskDependencies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TaskId = table.Column<int>(type: "int", nullable: false),
                    DependsOnTaskId = table.Column<int>(type: "int", nullable: false),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskDependencies", x => x.Id);
                    table.CheckConstraint("CK_TaskDependencies_NotSelf", "[TaskId] <> [DependsOnTaskId]");
                    table.ForeignKey(
                        name: "FK_TaskDependencies_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TaskDependencies_PrerequisiteTask",
                        column: x => x.DependsOnTaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TaskDependencies_Task",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskDependencies_CreatedBy",
                table: "TaskDependencies",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_TaskDependencies_DependsOnTaskId",
                table: "TaskDependencies",
                column: "DependsOnTaskId");

            migrationBuilder.CreateIndex(
                name: "UX_TaskDependencies_Task_DependsOn",
                table: "TaskDependencies",
                columns: new[] { "TaskId", "DependsOnTaskId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaskDependencies");
        }
    }
}
