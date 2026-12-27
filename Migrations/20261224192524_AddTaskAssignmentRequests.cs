using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskAssignmentRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DevLocationOverrides",
                columns: table => new
                {
                    UserId = table.Column<int>(type: "int", nullable: false),
                    Latitude = table.Column<decimal>(type: "decimal(9,6)", nullable: false),
                    Longitude = table.Column<decimal>(type: "decimal(9,6)", nullable: false),
                    Label = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DevLocationOverrides", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_DevLocationOverrides_User",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "TaskAssignmentProcesses",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TaskId = table.Column<int>(type: "int", nullable: false),
                    GroupId = table.Column<int>(type: "int", nullable: false),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    ProcessStatus = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    CurrentMemberUserId = table.Column<int>(type: "int", nullable: true),
                    CurrentRequestId = table.Column<int>(type: "int", nullable: true),
                    ResponseTimeoutMinutes = table.Column<int>(type: "int", nullable: false),
                    OffersSent = table.Column<int>(type: "int", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CancelReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskAssignmentProcesses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskAssignmentProcesses_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_TaskAssignmentProcesses_Task",
                        column: x => x.TaskId,
                        principalTable: "Tasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TaskAssignmentRequests",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProcessId = table.Column<int>(type: "int", nullable: false),
                    TaskId = table.Column<int>(type: "int", nullable: false),
                    GroupId = table.Column<int>(type: "int", nullable: false),
                    OfferedToUserId = table.Column<int>(type: "int", nullable: false),
                    DistanceInMeters = table.Column<double>(type: "float", nullable: false),
                    IsSimulatedLocation = table.Column<bool>(type: "bit", nullable: false),
                    SequenceNumber = table.Column<int>(type: "int", nullable: false),
                    RequestStatus = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    OfferedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResponseDeadline = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RespondedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskAssignmentRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskAssignmentRequests_Process",
                        column: x => x.ProcessId,
                        principalTable: "TaskAssignmentProcesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TaskAssignmentRequests_User",
                        column: x => x.OfferedToUserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentProcesses_CreatedBy",
                table: "TaskAssignmentProcesses",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentProcesses_Group_Status",
                table: "TaskAssignmentProcesses",
                columns: new[] { "GroupId", "ProcessStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentProcesses_TaskId",
                table: "TaskAssignmentProcesses",
                column: "TaskId",
                unique: true,
                filter: "[ProcessStatus] = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentRequests_Process_Seq",
                table: "TaskAssignmentRequests",
                columns: new[] { "ProcessId", "SequenceNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentRequests_Recipient_Status",
                table: "TaskAssignmentRequests",
                columns: new[] { "OfferedToUserId", "RequestStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskAssignmentRequests_TaskId",
                table: "TaskAssignmentRequests",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "UX_TaskAssignmentRequests_ActivePerProcess",
                table: "TaskAssignmentRequests",
                column: "ProcessId",
                unique: true,
                filter: "[RequestStatus] = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DevLocationOverrides");

            migrationBuilder.DropTable(
                name: "TaskAssignmentRequests");

            migrationBuilder.DropTable(
                name: "TaskAssignmentProcesses");
        }
    }
}