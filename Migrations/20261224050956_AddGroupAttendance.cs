using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddGroupAttendance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "TaskId",
                table: "Notifications",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddColumn<int>(
                name: "AttendanceSessionId",
                table: "Notifications",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AttendanceSessions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GroupId = table.Column<int>(type: "int", nullable: false),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    LocationName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Latitude = table.Column<decimal>(type: "decimal(9,6)", nullable: false),
                    Longitude = table.Column<decimal>(type: "decimal(9,6)", nullable: false),
                    RadiusMeters = table.Column<int>(type: "int", nullable: false),
                    AttendanceDate = table.Column<DateOnly>(type: "date", nullable: false),
                    StartTime = table.Column<TimeOnly>(type: "time", nullable: false),
                    EndTime = table.Column<TimeOnly>(type: "time", nullable: false),
                    StartAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EndAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LateGraceMinutes = table.Column<int>(type: "int", nullable: false),
                    EarlyDepartureGraceMinutes = table.Column<int>(type: "int", nullable: false),
                    Status = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    StartNotifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AttendanceSessions", x => x.Id);
                    table.CheckConstraint("CK_AttendanceSessions_Radius", "[RadiusMeters] IN (100, 200, 300, 500)");
                    table.CheckConstraint("CK_AttendanceSessions_Window", "[EndAtUtc] > [StartAtUtc]");
                    table.ForeignKey(
                        name: "FK_AttendanceSessions_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_AttendanceSessions_Group",
                        column: x => x.GroupId,
                        principalTable: "GroupsUser",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AttendanceRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AttendanceSessionId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    CheckInTime = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CheckOutTime = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CheckInLatitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    CheckInLongitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    CheckInAccuracyMeters = table.Column<double>(type: "float", nullable: true),
                    CheckOutLatitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    CheckOutLongitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    CheckOutAccuracyMeters = table.Column<double>(type: "float", nullable: true),
                    TotalDurationMinutes = table.Column<int>(type: "int", nullable: true),
                    AttendanceStatus = table.Column<string>(type: "varchar(20)", unicode: false, maxLength: 20, nullable: false),
                    IsLate = table.Column<bool>(type: "bit", nullable: false),
                    LeftEarly = table.Column<bool>(type: "bit", nullable: false),
                    IsDemoCheckIn = table.Column<bool>(type: "bit", nullable: false),
                    IsDemoCheckOut = table.Column<bool>(type: "bit", nullable: false),
                    IsDemoAttendance = table.Column<bool>(type: "bit", nullable: false),
                    CheckOutSource = table.Column<string>(type: "varchar(10)", unicode: false, maxLength: 10, nullable: true),
                    LastDistanceMeters = table.Column<double>(type: "float", nullable: true),
                    LastLatitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    LastLongitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    LastLocationAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ConsecutiveOutsideReadings = table.Column<int>(type: "int", nullable: false),
                    FirstOutsideAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FirstOutsideLatitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    FirstOutsideLongitude = table.Column<decimal>(type: "decimal(9,6)", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResolvedBy = table.Column<int>(type: "int", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AttendanceRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AttendanceRecords_ResolvedBy",
                        column: x => x.ResolvedBy,
                        principalTable: "Users",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_AttendanceRecords_Session",
                        column: x => x.AttendanceSessionId,
                        principalTable: "AttendanceSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AttendanceRecords_User",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Notifications_AttendanceSessionId",
                table: "Notifications",
                column: "AttendanceSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_ResolvedBy",
                table: "AttendanceRecords",
                column: "ResolvedBy");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_User_Status",
                table: "AttendanceRecords",
                columns: new[] { "UserId", "AttendanceStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_UserId",
                table: "AttendanceRecords",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "UX_AttendanceRecords_Session_User",
                table: "AttendanceRecords",
                columns: new[] { "AttendanceSessionId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceSessions_CreatedBy",
                table: "AttendanceSessions",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceSessions_Group_Date",
                table: "AttendanceSessions",
                columns: new[] { "GroupId", "AttendanceDate" });

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceSessions_StartAtUtc",
                table: "AttendanceSessions",
                column: "StartAtUtc");

            migrationBuilder.AddForeignKey(
                name: "FK_Notifications_AttendanceSession",
                table: "Notifications",
                column: "AttendanceSessionId",
                principalTable: "AttendanceSessions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Notifications_AttendanceSession",
                table: "Notifications");

            migrationBuilder.DropTable(
                name: "AttendanceRecords");

            migrationBuilder.DropTable(
                name: "AttendanceSessions");

            migrationBuilder.DropIndex(
                name: "IX_Notifications_AttendanceSessionId",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "AttendanceSessionId",
                table: "Notifications");

            migrationBuilder.AlterColumn<int>(
                name: "TaskId",
                table: "Notifications",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);
        }
    }
}
