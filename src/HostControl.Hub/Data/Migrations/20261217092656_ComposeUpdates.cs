using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HostControl.Hub.Data.Migrations
{
    /// <inheritdoc />
    public partial class ComposeUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "image_updates",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "dockerweb");

            migrationBuilder.CreateIndex(
                name: "IX_image_updates_Result",
                table: "image_updates",
                column: "Result");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_image_updates_Result",
                table: "image_updates");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "image_updates");
        }
    }
}
