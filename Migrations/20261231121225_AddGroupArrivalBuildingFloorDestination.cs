using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddGroupArrivalBuildingFloorDestination : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "BuildingAltitudeMeters",
                table: "Tasks",
                type: "decimal(7,2)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BuildingGeofenceRadiusMeters",
                table: "Tasks",
                type: "int",
                nullable: false,
                defaultValue: 50);

            migrationBuilder.AddColumn<decimal>(
                name: "BuildingLatitude",
                table: "Tasks",
                type: "decimal(10,7)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "BuildingLongitude",
                table: "Tasks",
                type: "decimal(10,7)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DestinationArrivalNotified",
                table: "Tasks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "DestinationArrivalNotifiedAt",
                table: "Tasks",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DestinationGeofenceRadiusMeters",
                table: "Tasks",
                type: "int",
                nullable: false,
                defaultValue: 25);

            migrationBuilder.AddColumn<decimal>(
                name: "DestinationLatitude",
                table: "Tasks",
                type: "decimal(10,7)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DestinationLongitude",
                table: "Tasks",
                type: "decimal(10,7)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FloorLabel",
                table: "Tasks",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "BuildingReachedAt",
                table: "TaskRequiredMembers",
                type: "datetime",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DestinationArrivedAt",
                table: "TaskRequiredMembers",
                type: "datetime",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DestinationConsecutiveInsideCount",
                table: "TaskRequiredMembers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "HasReachedBuilding",
                table: "TaskRequiredMembers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasReachedDestination",
                table: "TaskRequiredMembers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<double>(
                name: "LastAltitudeAccuracyMeters",
                table: "TaskRequiredMembers",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "LastAltitudeMeters",
                table: "TaskRequiredMembers",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DestinationArrivalNotified",
                table: "TaskDemoTrips",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "BuildingReachedAt",
                table: "TaskDemoTripMembers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DestinationArrivedAt",
                table: "TaskDemoTripMembers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DestinationConsecutiveInsideCount",
                table: "TaskDemoTripMembers",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "HasReachedBuilding",
                table: "TaskDemoTripMembers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "HasReachedDestination",
                table: "TaskDemoTripMembers",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BuildingAltitudeMeters",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "BuildingGeofenceRadiusMeters",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "BuildingLatitude",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "BuildingLongitude",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "DestinationArrivalNotified",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "DestinationArrivalNotifiedAt",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "DestinationGeofenceRadiusMeters",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "DestinationLatitude",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "DestinationLongitude",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "FloorLabel",
                table: "Tasks");

            migrationBuilder.DropColumn(
                name: "BuildingReachedAt",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "DestinationArrivedAt",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "DestinationConsecutiveInsideCount",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "HasReachedBuilding",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "HasReachedDestination",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "LastAltitudeAccuracyMeters",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "LastAltitudeMeters",
                table: "TaskRequiredMembers");

            migrationBuilder.DropColumn(
                name: "DestinationArrivalNotified",
                table: "TaskDemoTrips");

            migrationBuilder.DropColumn(
                name: "BuildingReachedAt",
                table: "TaskDemoTripMembers");

            migrationBuilder.DropColumn(
                name: "DestinationArrivedAt",
                table: "TaskDemoTripMembers");

            migrationBuilder.DropColumn(
                name: "DestinationConsecutiveInsideCount",
                table: "TaskDemoTripMembers");

            migrationBuilder.DropColumn(
                name: "HasReachedBuilding",
                table: "TaskDemoTripMembers");

            migrationBuilder.DropColumn(
                name: "HasReachedDestination",
                table: "TaskDemoTripMembers");
        }
    }
}
