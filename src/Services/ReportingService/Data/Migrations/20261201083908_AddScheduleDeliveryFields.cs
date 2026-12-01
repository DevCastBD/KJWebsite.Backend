using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ReportingService.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduleDeliveryFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastAttemptAt",
                schema: "reporting",
                table: "report_schedules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastDeliveredPeriod",
                schema: "reporting",
                table: "report_schedules",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastFailureCode",
                schema: "reporting",
                table: "report_schedules",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastFailureReason",
                schema: "reporting",
                table: "report_schedules",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastAttemptAt",
                schema: "reporting",
                table: "report_schedules");

            migrationBuilder.DropColumn(
                name: "LastDeliveredPeriod",
                schema: "reporting",
                table: "report_schedules");

            migrationBuilder.DropColumn(
                name: "LastFailureCode",
                schema: "reporting",
                table: "report_schedules");

            migrationBuilder.DropColumn(
                name: "LastFailureReason",
                schema: "reporting",
                table: "report_schedules");
        }
    }
}
