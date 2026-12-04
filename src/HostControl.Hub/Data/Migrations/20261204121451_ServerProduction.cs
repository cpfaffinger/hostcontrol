using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HostControl.Hub.Data.Migrations
{
    /// <inheritdoc />
    public partial class ServerProduction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Production",
                table: "servers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Production",
                table: "servers");
        }
    }
}
