using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPortalLayouts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SettingsUpdatedAt",
                table: "SupplierSettings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SettingsUpdatedByUserId",
                table: "SupplierSettings",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SearchKey",
                table: "SupplierServiceListings",
                type: "text",
                nullable: true,
                computedColumnSql: "btrim(regexp_replace(lower(replace(replace(replace(replace(replace(replace(translate(\"Name\", U&'\\00C0\\00C1\\00C2\\00C3\\00C4\\00C5\\00E0\\00E1\\00E2\\00E3\\00E4\\00E5\\0100\\0101\\0102\\0103\\0104\\0105\\01CD\\01CE\\01FA\\01FB\\212B\\00C7\\00E7\\0106\\0107\\0108\\0109\\010A\\010B\\010C\\010D\\00D0\\00F0\\010E\\010F\\0110\\0111\\00C8\\00C9\\00CA\\00CB\\00E8\\00E9\\00EA\\00EB\\0112\\0113\\0114\\0115\\0116\\0117\\0118\\0119\\011A\\011B\\011C\\011D\\011E\\011F\\0120\\0121\\0122\\0123\\0124\\0125\\0126\\0127\\00CC\\00CD\\00CE\\00CF\\00EC\\00ED\\00EE\\00EF\\0128\\0129\\012A\\012B\\012C\\012D\\012E\\012F\\0130\\0131\\01CF\\01D0\\0134\\0135\\0136\\0137\\0138\\212A\\0139\\013A\\013B\\013C\\013D\\013E\\013F\\0140\\0141\\0142\\00D1\\00F1\\0143\\0144\\0145\\0146\\0147\\0148\\0149\\014A\\014B\\00D2\\00D3\\00D4\\00D5\\00D6\\00D8\\00F2\\00F3\\00F4\\00F5\\00F6\\00F8\\014C\\014D\\014E\\014F\\0150\\0151\\01D1\\01D2\\01FE\\01FF\\0154\\0155\\0156\\0157\\0158\\0159\\015A\\015B\\015C\\015D\\015E\\015F\\0160\\0161\\017F\\0218\\0219\\0162\\0163\\0164\\0165\\0166\\0167\\021A\\021B\\00D9\\00DA\\00DB\\00DC\\00F9\\00FA\\00FB\\00FC\\0168\\0169\\016A\\016B\\016C\\016D\\016E\\016F\\0170\\0171\\0172\\0173\\01D3\\01D4\\0174\\0175\\00DD\\00FD\\00FF\\0176\\0177\\0178\\0179\\017A\\017B\\017C\\017D\\017E', 'aaaaaaaaaaaaaaaaaaaaaaaccccccccccddddddeeeeeeeeeeeeeeeeeegggggggghhhhiiiiiiiiiiiiiiiiiiiijjkkkkllllllllllnnnnnnnnnnnoooooooooooooooooooooorrrrrrsssssssssssttttttttuuuuuuuuuuuuuuuuuuuuuuwwyyyyyyzzzzzz'), U&'\\00DF', 'ss'), U&'\\1E9E', 'ss'), U&'\\00C6', 'ae'), U&'\\00E6', 'ae'), U&'\\0152', 'oe'), U&'\\0153', 'oe')), '[^a-z0-9]+', ' ', 'g'))",
                stored: true);

            migrationBuilder.AddColumn<string>(
                name: "SearchKey",
                table: "Orgs",
                type: "text",
                nullable: true,
                computedColumnSql: "btrim(regexp_replace(lower(replace(replace(replace(replace(replace(replace(translate(coalesce(\"DisplayName\", '') || ' ' || \"Name\", U&'\\00C0\\00C1\\00C2\\00C3\\00C4\\00C5\\00E0\\00E1\\00E2\\00E3\\00E4\\00E5\\0100\\0101\\0102\\0103\\0104\\0105\\01CD\\01CE\\01FA\\01FB\\212B\\00C7\\00E7\\0106\\0107\\0108\\0109\\010A\\010B\\010C\\010D\\00D0\\00F0\\010E\\010F\\0110\\0111\\00C8\\00C9\\00CA\\00CB\\00E8\\00E9\\00EA\\00EB\\0112\\0113\\0114\\0115\\0116\\0117\\0118\\0119\\011A\\011B\\011C\\011D\\011E\\011F\\0120\\0121\\0122\\0123\\0124\\0125\\0126\\0127\\00CC\\00CD\\00CE\\00CF\\00EC\\00ED\\00EE\\00EF\\0128\\0129\\012A\\012B\\012C\\012D\\012E\\012F\\0130\\0131\\01CF\\01D0\\0134\\0135\\0136\\0137\\0138\\212A\\0139\\013A\\013B\\013C\\013D\\013E\\013F\\0140\\0141\\0142\\00D1\\00F1\\0143\\0144\\0145\\0146\\0147\\0148\\0149\\014A\\014B\\00D2\\00D3\\00D4\\00D5\\00D6\\00D8\\00F2\\00F3\\00F4\\00F5\\00F6\\00F8\\014C\\014D\\014E\\014F\\0150\\0151\\01D1\\01D2\\01FE\\01FF\\0154\\0155\\0156\\0157\\0158\\0159\\015A\\015B\\015C\\015D\\015E\\015F\\0160\\0161\\017F\\0218\\0219\\0162\\0163\\0164\\0165\\0166\\0167\\021A\\021B\\00D9\\00DA\\00DB\\00DC\\00F9\\00FA\\00FB\\00FC\\0168\\0169\\016A\\016B\\016C\\016D\\016E\\016F\\0170\\0171\\0172\\0173\\01D3\\01D4\\0174\\0175\\00DD\\00FD\\00FF\\0176\\0177\\0178\\0179\\017A\\017B\\017C\\017D\\017E', 'aaaaaaaaaaaaaaaaaaaaaaaccccccccccddddddeeeeeeeeeeeeeeeeeegggggggghhhhiiiiiiiiiiiiiiiiiiiijjkkkkllllllllllnnnnnnnnnnnoooooooooooooooooooooorrrrrrsssssssssssttttttttuuuuuuuuuuuuuuuuuuuuuuwwyyyyyyzzzzzz'), U&'\\00DF', 'ss'), U&'\\1E9E', 'ss'), U&'\\00C6', 'ae'), U&'\\00E6', 'ae'), U&'\\0152', 'oe'), U&'\\0153', 'oe')), '[^a-z0-9]+', ' ', 'g'))",
                stored: true);

            migrationBuilder.CreateTable(
                name: "OwnerDocumentReads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerDocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerDocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerDocumentReads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OwnerDocumentReads_OwnerDocumentVersions_OwnerDocumentVersi~",
                        column: x => x.OwnerDocumentVersionId,
                        principalTable: "OwnerDocumentVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerDocumentReads_OwnerDocuments_OwnerDocumentId",
                        column: x => x.OwnerDocumentId,
                        principalTable: "OwnerDocuments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierServiceListings_SearchKey_Fts",
                table: "SupplierServiceListings",
                column: "SearchKey")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:TsVectorConfig", "simple");

            migrationBuilder.CreateIndex(
                name: "IX_Orgs_SearchKey_Fts",
                table: "Orgs",
                column: "SearchKey")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:TsVectorConfig", "simple");

            migrationBuilder.CreateIndex(
                name: "IX_OwnerDocumentReads_OrgId_OwnerDocumentId",
                table: "OwnerDocumentReads",
                columns: new[] { "OrgId", "OwnerDocumentId" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerDocumentReads_OwnerDocumentId",
                table: "OwnerDocumentReads",
                column: "OwnerDocumentId");

            migrationBuilder.CreateIndex(
                name: "IX_OwnerDocumentReads_OwnerDocumentVersionId_OwnerUserId",
                table: "OwnerDocumentReads",
                columns: new[] { "OwnerDocumentVersionId", "OwnerUserId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OwnerDocumentReads");

            migrationBuilder.DropIndex(
                name: "IX_SupplierServiceListings_SearchKey_Fts",
                table: "SupplierServiceListings");

            migrationBuilder.DropIndex(
                name: "IX_Orgs_SearchKey_Fts",
                table: "Orgs");

            migrationBuilder.DropColumn(
                name: "SearchKey",
                table: "SupplierServiceListings");

            migrationBuilder.DropColumn(
                name: "SearchKey",
                table: "Orgs");

            migrationBuilder.DropColumn(
                name: "SettingsUpdatedAt",
                table: "SupplierSettings");

            migrationBuilder.DropColumn(
                name: "SettingsUpdatedByUserId",
                table: "SupplierSettings");
        }
    }
}
