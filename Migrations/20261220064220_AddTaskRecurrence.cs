using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskRecurrence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "OccurrenceDate",
                table: "Tasks",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecurrenceSeriesId",
                table: "Tasks",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "TaskRecurrences",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RecurrenceType = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    DaysOfWeek = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: true),
                    DayOfMonth = table.Column<int>(type: "int", nullable: true),
                    StartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    NextOccurrenceDate = table.Column<DateOnly>(type: "date", nullable: true),
                    DueTime = table.Column<TimeOnly>(type: "time", nullable: true),
                    IsTimeBased = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    GroupId = table.Column<int>(type: "int", nullable: true),
                    AssignedTo = table.Column<int>(type: "int", nullable: true),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "varchar(300)", unicode: false, maxLength: 300, nullable: false),
                    Description = table.Column<string>(type: "varchar(max)", unicode: false, nullable: true),
                    Latitude = table.Column<decimal>(type: "decimal(10,7)", nullable: true),
                    Longitude = table.Column<decimal>(type: "decimal(10,7)", nullable: true),
                    GeofenceRadiusMeters = table.Column<int>(type: "int", nullable: false, defaultValue: 200),
                    GeofenceEnabled = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime", nullable: false, defaultValueSql: "(getdate())"),
                    UpdatedAt = table.Column<DateTime>(type: "datetime", nullable: false, defaultValueSql: "(getdate())"),
                    StoppedAt = table.Column<DateTime>(type: "datetime", nullable: true),
                    StoppedBy = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRecurrences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskRecurrences_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TaskRecurrences_Group",
                        column: x => x.GroupId,
                        principalTable: "GroupsUser",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Tasks_RecurrenceSeriesId",
                table: "Tasks",
                column: "RecurrenceSeriesId");

            migrationBuilder.CreateIndex(
                name: "UX_Tasks_Recurrence_Occurrence",
                table: "Tasks",
                columns: new[] { "RecurrenceSeriesId", "OccurrenceDate" },
                unique: true,
                filter: "[RecurrenceSeriesId] IS NOT NULL AND [OccurrenceDate] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRecurrences_Group_Active",
                table: "TaskRecurrences",
                columns: new[] { "GroupId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRecurrences_Owner",
                table: "TaskRecurrences",
                columns: new[] { "CreatedBy", "AssignedTo" });

            migrationBuilder.AddForeignKey(
                name: "FK_Tasks_RecurrenceSeries",
                table: "Tasks",
                column: "RecurrenceSeriesId",
                principalTable: "TaskRecurrences",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Tasks_RecurrenceSeries",
                table: "Tasks");

            migrationBuilder.DropTable(
                name: "TaskRecurrences");

            migrationBuilder.DropIndex(
                name: "IX_Tasks_RecurrenceSeriesId",
                table: "Tasks");

            migrationBuilder.DropIndex(
                name: "UX_Tasks_Recurrence_Occurrence",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "OccurrenceDate",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "RecurrenceSeriesId",
                table: "Tasks");
        }
    }
}
