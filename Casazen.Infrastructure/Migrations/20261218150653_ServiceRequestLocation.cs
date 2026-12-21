using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ServiceRequestLocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceRequests_Context",
                table: "ServiceRequests");

            migrationBuilder.AddColumn<string>(
                name: "Location",
                table: "ServiceRequests",
                type: "text",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceRequests_Context",
                table: "ServiceRequests",
                sql: "(\"RentalContext\" = 2 AND \"PropertyId\" IS NULL AND \"BookingId\" IS NULL AND \"Source\" = 1 AND \"CustomerId\" IS NOT NULL AND \"PublicCode\" IS NOT NULL AND \"LocationCity\" IS NOT NULL AND \"Location\" IS NULL) OR (\"RentalContext\" IN (0, 1) AND ((\"PropertyId\" IS NOT NULL AND \"Location\" IS NULL) OR (\"PropertyId\" IS NULL AND \"RentalContext\" = 0 AND \"BookingId\" IS NULL AND \"LeaseContractId\" IS NULL)) AND \"Source\" = 0 AND \"CustomerId\" IS NULL AND \"PublicCode\" IS NULL AND \"LocationComuneIstat\" IS NULL AND \"LocationCity\" IS NULL AND \"LocationPostalCode\" IS NULL AND \"LocationAddress\" IS NULL AND \"LocationFloor\" IS NULL AND \"LocationAccessNotes\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceRequests_Context",
                table: "ServiceRequests");

            migrationBuilder.DropColumn(
                name: "Location",
                table: "ServiceRequests");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceRequests_Context",
                table: "ServiceRequests",
                sql: "(\"RentalContext\" = 2 AND \"PropertyId\" IS NULL AND \"BookingId\" IS NULL AND \"Source\" = 1 AND \"CustomerId\" IS NOT NULL AND \"PublicCode\" IS NOT NULL AND \"LocationCity\" IS NOT NULL) OR (\"RentalContext\" IN (0, 1) AND \"PropertyId\" IS NOT NULL AND \"Source\" = 0 AND \"CustomerId\" IS NULL AND \"PublicCode\" IS NULL AND \"LocationComuneIstat\" IS NULL AND \"LocationCity\" IS NULL AND \"LocationPostalCode\" IS NULL AND \"LocationAddress\" IS NULL AND \"LocationFloor\" IS NULL AND \"LocationAccessNotes\" IS NULL)");
        }
    }
}
