using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ConvertGuestInterventionPayerToAgency : Migration
    {
        // In short rents an intervention is never charged to the guest: the retired value 2 (Guest) becomes Agency, the default payer.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE \"ServiceRequests\" SET \"Payer\" = 0 WHERE \"Payer\" = 2;");
        }

        // The converted rows cannot be told apart from the requests that were already Agency.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
