using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStaySupplements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChildRateBandsJson",
                table: "Properties",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PetFee",
                table: "Properties",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PetFeeUnit",
                table: "Properties",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TravelsWithPets",
                table: "Bookings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChildRateBandsJson",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "PetFee",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "PetFeeUnit",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "TravelsWithPets",
                table: "Bookings");
        }
    }
}
