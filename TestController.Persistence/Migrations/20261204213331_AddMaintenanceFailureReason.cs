using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TestController.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceFailureReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "MaintenanceOperations",
                type: "TEXT",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "MaintenanceOperations");
        }
    }
}
