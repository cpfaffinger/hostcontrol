using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace HostControl.Hub.Data.Migrations
{
    /// <inheritdoc />
    public partial class ImageUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "image_updates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Server = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Unit = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Container = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Reference = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    FromVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    FromDigest = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    ToVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ToDigest = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    Result = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    User = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    JobId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Detail = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_image_updates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_image_updates_ServerId_Unit_StartedAt",
                table: "image_updates",
                columns: new[] { "ServerId", "Unit", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_image_updates_StartedAt",
                table: "image_updates",
                column: "StartedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "image_updates");
        }
    }
}
