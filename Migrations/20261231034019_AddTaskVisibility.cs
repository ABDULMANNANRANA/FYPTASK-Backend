using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskVisibility : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ============================================================
            // The EF-generated diff for this model also tried to:
            //   * AddColumn "Priority" on Tasks
            //   * CreateTable "TaskDependencyLogs"
            //   * CreateTable "TaskPreferences" (+ their indexes)
            // All three already exist in the real database — they were
            // added by earlier raw-SQL scripts / "EnsureMissingFeatureTables"
            // rather than through a migration, so EF's migration history
            // does not know about them and tries to recreate them. That is
            // unrelated to Task Visibility and was deliberately left out —
            // the same decision AddTaskDependencies/AddTaskAttachments made
            // for a different stray column — so this migration cannot fail
            // on "column/table already exists" against the live database.
            // Only the two things that are genuinely new remain below:
            // the Visibility column + check constraint, and the new
            // TaskVisibilityUsers table.
            // ============================================================
            migrationBuilder.AddColumn<string>(
                name: "Visibility",
                table: "Tasks",
                type: "varchar(20)",
                unicode: false,
                maxLength: 20,
                nullable: false,
                defaultValue: "Selected");

            migrationBuilder.CreateTable(
                name: "TaskVisibilityUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TaskId = table.Column<int>(type: "int", nullable: false),
                    SelectedUserId = table.Column<int>(type: "int", nullable: false),
                    AddedAt = table.Column<DateTime>(type: "datetime", nullable: false, defaultValueSql: "(DATEADD(HOUR, 5, GETUTCDATE()))")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskVisibilityUsers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskVisibilityUsers_SelectedUser",
                        column: x => x.SelectedUserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TaskVisibilityUsers_Task",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Tasks_Visibility",
                table: "Tasks",
                sql: "[Visibility] IN ('Everyone','MyGroups','Selected')");

            migrationBuilder.CreateIndex(
                name: "IX_TaskVisibilityUsers_SelectedUserId",
                table: "TaskVisibilityUsers",
                column: "SelectedUserId");

            migrationBuilder.CreateIndex(
                name: "UX_TaskVisibilityUsers_Task_SelectedUser",
                table: "TaskVisibilityUsers",
                columns: new[] { "TaskId", "SelectedUserId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaskVisibilityUsers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Tasks_Visibility",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "Visibility",
                table: "Tasks");
        }
    }
}
