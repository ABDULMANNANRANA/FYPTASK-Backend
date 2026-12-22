using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class MapTaskComments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // TaskComments already exists (created by AddTaskComments).
            // This migration only updates EF's model snapshot.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}

















































//using System;
//using Microsoft.EntityFrameworkCore.Migrations;

//#nullable disable

//namespace TODOLISTAPI.Migrations
//{
//    /// <inheritdoc />
//    public partial class MapTaskComments : Migration
//    {
//        /// <inheritdoc />
//        protected override void Up(MigrationBuilder migrationBuilder)
//        {
//            migrationBuilder.CreateTable(
//                name: "TaskComments",
//                columns: table => new
//                {
//                    Id = table.Column<int>(type: "int", nullable: false)
//                        .Annotation("SqlServer:Identity", "1, 1"),
//                    TaskId = table.Column<int>(type: "int", nullable: false),
//                    UserId = table.Column<int>(type: "int", nullable: false),
//                    CommentText = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
//                    CreatedAt = table.Column<DateTime>(type: "datetime", nullable: false, defaultValueSql: "(getdate())"),
//                    UpdatedAt = table.Column<DateTime>(type: "datetime", nullable: true)
//                },
//                constraints: table =>
//                {
//                    table.PrimaryKey("PK_TaskComments", x => x.Id);
//                    table.ForeignKey(
//                        name: "FK_TaskComments_Task",
//                        column: x => x.TaskId,
//                        principalTable: "Tasks",
//                        principalColumn: "Id",
//                        onDelete: ReferentialAction.Cascade);
//                    table.ForeignKey(
//                        name: "FK_TaskComments_User",
//                        column: x => x.UserId,
//                        principalTable: "Users",
//                        principalColumn: "Id");
//                });

//            migrationBuilder.CreateIndex(
//                name: "IX_TaskComments_Task_CreatedAt",
//                table: "TaskComments",
//                columns: new[] { "TaskId", "CreatedAt" });

//            migrationBuilder.CreateIndex(
//                name: "IX_TaskComments_UserId",
//                table: "TaskComments",
//                column: "UserId");
//        }

//        /// <inheritdoc />
//        protected override void Down(MigrationBuilder migrationBuilder)
//        {
//            migrationBuilder.DropTable(
//                name: "TaskComments");
//        }
//    }
//}
