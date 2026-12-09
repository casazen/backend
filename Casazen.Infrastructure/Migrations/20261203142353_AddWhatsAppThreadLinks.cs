using System;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261203142353_AddWhatsAppThreadLinks")]
    public partial class AddWhatsAppThreadLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WhatsAppThreadLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    GuestId = table.Column<Guid>(type: "uuid", nullable: true),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: true),
                    SupplierId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeadId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WhatsAppThreadLinks", x => x.Id);
                    table.CheckConstraint("CK_WhatsAppThreadLinks_Target", "num_nonnulls(\"GuestId\", \"BookingId\", \"SupplierId\", \"LeadId\") = 1");
                    table.ForeignKey(
                        name: "FK_WhatsAppThreadLinks_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WhatsAppThreadLinks_GuestContacts_LeadId",
                        column: x => x.LeadId,
                        principalTable: "GuestContacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WhatsAppThreadLinks_Guests_GuestId",
                        column: x => x.GuestId,
                        principalTable: "Guests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WhatsAppThreadLinks_SupplierProfiles_SupplierId",
                        column: x => x.SupplierId,
                        principalTable: "SupplierProfiles",
                        principalColumn: "OrgId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WhatsAppThreadLinks_WhatsAppThreads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "WhatsAppThreads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_BookingId",
                table: "WhatsAppThreadLinks",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_GuestId",
                table: "WhatsAppThreadLinks",
                column: "GuestId");

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_LeadId",
                table: "WhatsAppThreadLinks",
                column: "LeadId");

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_SupplierId",
                table: "WhatsAppThreadLinks",
                column: "SupplierId");

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_ThreadId_BookingId",
                table: "WhatsAppThreadLinks",
                columns: new[] { "ThreadId", "BookingId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_ThreadId_GuestId",
                table: "WhatsAppThreadLinks",
                columns: new[] { "ThreadId", "GuestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_ThreadId_LeadId",
                table: "WhatsAppThreadLinks",
                columns: new[] { "ThreadId", "LeadId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppThreadLinks_ThreadId_SupplierId",
                table: "WhatsAppThreadLinks",
                columns: new[] { "ThreadId", "SupplierId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WhatsAppThreadLinks");
        }
    }
}
