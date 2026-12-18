using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPropertyPlannerIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PlannerName",
                table: "Properties",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PropertyGroupId",
                table: "Properties",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShortCode",
                table: "Properties",
                type: "character varying(4)",
                maxLength: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PropertyGroups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Color = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropertyGroups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PropertyGroups_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Properties_PropertyGroupId",
                table: "Properties",
                column: "PropertyGroupId");

            migrationBuilder.CreateIndex(
                name: "UIX_Properties_OrgId_ShortCode",
                table: "Properties",
                columns: new[] { "OrgId", "ShortCode" },
                unique: true,
                filter: "\"ShortCode\" IS NOT NULL AND \"IsDeleted\" = false");

            migrationBuilder.CreateIndex(
                name: "UIX_PropertyGroups_OrgId_Name",
                table: "PropertyGroups",
                columns: new[] { "OrgId", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Properties_PropertyGroups_PropertyGroupId",
                table: "Properties",
                column: "PropertyGroupId",
                principalTable: "PropertyGroups",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Properties_PropertyGroups_PropertyGroupId",
                table: "Properties");

            migrationBuilder.DropTable(
                name: "PropertyGroups");

            migrationBuilder.DropIndex(
                name: "IX_Properties_PropertyGroupId",
                table: "Properties");

            migrationBuilder.DropIndex(
                name: "UIX_Properties_OrgId_ShortCode",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "PlannerName",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "PropertyGroupId",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "ShortCode",
                table: "Properties");
        }
    }
}
