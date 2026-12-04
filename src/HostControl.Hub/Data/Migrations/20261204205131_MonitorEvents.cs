using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HostControl.Hub.Data.Migrations
{
    /// <inheritdoc />
    public partial class MonitorEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "MonitorEventId",
                table: "servers",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MonitorEventId",
                table: "servers");
        }
    }
}
