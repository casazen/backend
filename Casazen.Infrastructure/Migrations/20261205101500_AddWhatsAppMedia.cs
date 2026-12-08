using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWhatsAppMedia : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MediaFileName",
                table: "WhatsAppMessages",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaId",
                table: "WhatsAppMessages",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaKind",
                table: "WhatsAppMessages",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaMimeType",
                table: "WhatsAppMessages",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaStorageKey",
                table: "WhatsAppMessages",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MediaFileName",
                table: "WhatsAppMessages");

            migrationBuilder.DropColumn(
                name: "MediaId",
                table: "WhatsAppMessages");

            migrationBuilder.DropColumn(
                name: "MediaKind",
                table: "WhatsAppMessages");

            migrationBuilder.DropColumn(
                name: "MediaMimeType",
                table: "WhatsAppMessages");

            migrationBuilder.DropColumn(
                name: "MediaStorageKey",
                table: "WhatsAppMessages");
        }
    }
}
