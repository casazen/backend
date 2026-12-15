using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261215122000_CompleteSupplierFlows")]
public sealed class CompleteSupplierFlows : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("BillingNextAttemptAt", "GuestSupplierOrders", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("BillingJson", "GuestSupplierOrders", type: "jsonb", nullable: true);
        migrationBuilder.AddColumn<string>("CustomerBillingJson", "GuestSupplierOrders", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("CompletionReport", "GuestSupplierOrders", type: "character varying(2000)", maxLength: 2000, nullable: true);
        migrationBuilder.AddColumn<DateTime>("ScheduledEndUtc", "GuestSupplierOrders", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<bool>("StripeLive", "GuestSupplierOrders", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.CreateIndex("IX_GuestSupplierOrders_BillingNextAttemptAt", "GuestSupplierOrders", "BillingNextAttemptAt",
            filter: "\"BillingNextAttemptAt\" IS NOT NULL");
        migrationBuilder.Sql("""
            UPDATE "GuestSupplierOrders" AS o
            SET "ScheduledEndUtc" = o."RequestedFor" + make_interval(mins => COALESCE((
                SELECT l."DurationMinutes" FROM "GuestSupplierOffers" f
                JOIN "SupplierServiceListings" l ON l."Id" = f."ServiceId"
                WHERE f."Id" = o."OfferId" AND f."SupplierOrgId" = o."SupplierOrgId"
            ), 60));

            CREATE TABLE "SdiQuotaEvents" (
                "EventKey" text PRIMARY KEY, "VatHash" text NOT NULL, "OrgId" uuid NOT NULL,
                "Period" date NOT NULL, "Kind" text NOT NULL, "Units" integer NOT NULL,
                "OccurredAt" timestamptz NOT NULL
            );
            CREATE INDEX "IX_SdiQuotaEvents_VatHash_Period" ON "SdiQuotaEvents" ("VatHash", "Period");
            INSERT INTO "SdiQuotaEvents"
            SELECT 'sent:' || replace(s."DocumentId"::text, '-', ''),
                upper(encode(sha256(convert_to('IT' || regexp_replace(upper(trim(o."PartitaIvaNumber")), '^IT', ''), 'UTF8')), 'hex')),
                s."OrgId", date_trunc('month', s."SentAt" AT TIME ZONE 'Europe/Rome')::date, 'sent', 1, s."SentAt"
            FROM "SdiSends" s JOIN "Orgs" o ON o."Id" = s."OrgId"
            WHERE upper(trim(o."PartitaIvaNumber")) ~ '^(IT)?[0-9]{11}$' ON CONFLICT DO NOTHING;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_GuestSupplierOrders_BillingNextAttemptAt", "GuestSupplierOrders");
        foreach (var column in new[] { "BillingJson", "BillingNextAttemptAt", "CustomerBillingJson", "CompletionReport", "ScheduledEndUtc", "StripeLive" })
            migrationBuilder.DropColumn(column, "GuestSupplierOrders");
        migrationBuilder.Sql("""DROP TABLE "SdiQuotaEvents";""");
    }
}
