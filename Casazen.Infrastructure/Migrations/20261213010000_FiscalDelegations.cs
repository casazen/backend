using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261213010000_FiscalDelegations")]
public sealed class FiscalDelegations : Migration
{
    private const string Profiles = "OrgFiscalIssuerProfiles";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("SdiDelegationGrantedAt", Profiles, type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("SdiDelegationGrantedBy", Profiles, type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<DateTime>("SdiDelegationRevokedAt", Profiles, type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("SdiDelegationRevokedBy", Profiles, type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<string>("SdiDelegationVatNumber", Profiles, type: "text", nullable: true);
        migrationBuilder.AddColumn<DateTime>("SdiDelegationGrantedAt", "FiscalDocuments", type: "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("SdiDelegationGrantedAt", "FiscalDocuments");
        migrationBuilder.DropColumn("SdiDelegationGrantedAt", Profiles);
        migrationBuilder.DropColumn("SdiDelegationGrantedBy", Profiles);
        migrationBuilder.DropColumn("SdiDelegationRevokedAt", Profiles);
        migrationBuilder.DropColumn("SdiDelegationRevokedBy", Profiles);
        migrationBuilder.DropColumn("SdiDelegationVatNumber", Profiles);
    }
}
