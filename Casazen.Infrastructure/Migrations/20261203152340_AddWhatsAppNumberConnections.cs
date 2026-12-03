using System;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261203152340_AddWhatsAppNumberConnections")]
    public partial class AddWhatsAppNumberConnections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WhatsAppNumberConnections",
                columns: table => new
                {
                    PhoneNumberId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    BusinessAccountId = table.Column<string>(type: "text", nullable: false),
                    DisplayNumber = table.Column<string>(type: "text", nullable: false),
                    OpeningTemplate = table.Column<string>(type: "text", nullable: false),
                    OpeningText = table.Column<string>(type: "text", nullable: false),
                    LanguageCode = table.Column<string>(type: "text", nullable: false),
                    ProtectedAccessToken = table.Column<string>(type: "text", nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WhatsAppNumberConnections", x => x.PhoneNumberId);
                    table.ForeignKey(
                        name: "FK_WhatsAppNumberConnections_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppNumberConnections_OrgId",
                table: "WhatsAppNumberConnections",
                column: "OrgId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WhatsAppNumberConnections");
        }
    }
}
