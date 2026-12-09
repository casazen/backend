using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCrmProfileImportedHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ImportedFirstStayAt",
                table: "GuestCrmProfiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ImportedLastStayAt",
                table: "GuestCrmProfiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImportedStays",
                table: "GuestCrmProfiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LinkedPropertyIdsJson",
                table: "GuestCrmProfiles",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: false,
                defaultValue: "[]");

            // The history with no booking behind it, kept until now only in the totals that the recompute from the bookings overwrites. Ids are
            // rewritten as a compact sorted array of the GUIDs found, so a malformed value contributes nothing instead of failing the migration.
            // A list imported into a profile that has no guest: its totals are the import (the import wrote 0001-01-01 when the list had no date).
            migrationBuilder.Sql("""
                UPDATE "GuestCrmProfiles" AS p
                SET "ImportedStays" = p."TotalStays",
                    "ImportedFirstStayAt" = CASE WHEN p."TotalStays" > 0 AND p."FirstStayAt" > TIMESTAMPTZ '1900-01-01 00:00:00+00' THEN p."FirstStayAt" END,
                    "ImportedLastStayAt" = CASE WHEN p."TotalStays" > 0 AND p."LastStayAt" > TIMESTAMPTZ '1900-01-01 00:00:00+00' THEN p."LastStayAt" END,
                    "LinkedPropertyIdsJson" = COALESCE((
                        SELECT '[' || string_agg('"' || ids.id || '"', ',' ORDER BY ids.id) || ']'
                        FROM (SELECT DISTINCT lower(parts[1]) AS id
                              FROM regexp_matches(p."PropertyIdsJson", '"([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})"', 'g') AS m(parts)
                              ORDER BY 1 LIMIT 50) AS ids), '[]')
                WHERE p."MergedIntoProfileId" IS NULL
                    AND p."ImportedStays" = 0
                    AND NOT EXISTS (SELECT 1 FROM "Guests" g WHERE g."OrgId" = p."OrgId" AND g."GuestCrmProfileId" = p."Id")
                    AND EXISTS (SELECT 1 FROM "GuestContacts" c
                                WHERE c."OrgId" = p."OrgId" AND c."GuestCrmProfileId" = p."Id" AND (c."Origin" = 8 OR c."ConsentSource" = 7));
                """);

            // A welcome-page lead with no guest: the properties whose welcome page it came from (only properties that have a welcome link, so a
            // stale id is not pinned for good).
            migrationBuilder.Sql("""
                UPDATE "GuestCrmProfiles" AS p
                SET "LinkedPropertyIdsJson" = COALESCE((
                        SELECT '[' || string_agg('"' || ids.id || '"', ',' ORDER BY ids.id) || ']'
                        FROM (SELECT DISTINCT lower(parts[1]) AS id
                              FROM regexp_matches(p."PropertyIdsJson", '"([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})"', 'g') AS m(parts)
                              WHERE EXISTS (SELECT 1 FROM "PropertyWelcomeLinks" w WHERE w."OrgId" = p."OrgId" AND w."PropertyId"::text = lower(parts[1]))
                              ORDER BY 1 LIMIT 50) AS ids), '[]')
                WHERE p."MergedIntoProfileId" IS NULL
                    AND p."LinkedPropertyIdsJson" = '[]'
                    AND NOT EXISTS (SELECT 1 FROM "Guests" g WHERE g."OrgId" = p."OrgId" AND g."GuestCrmProfileId" = p."Id")
                    AND EXISTS (SELECT 1 FROM "GuestContacts" c
                                WHERE c."OrgId" = p."OrgId" AND c."GuestCrmProfileId" = p."Id" AND (c."Origin" = 6 OR c."ConsentSource" = 5));
                """);

            // A merge used to recompute the survivor from the bookings only, so the stays of an imported profile merged into it were lost from the
            // totals while the tombstone still holds them. Only what an import writes and nothing recomputes is taken: no guest, a composite key (an
            // erased shared profile has it emptied), one stay (a lead has none) and one property. A profile made from a booking before the primary
            // guest was recorded can look the same: its booking moved to the survivor with its guest, so a tombstone whose stay is a booking of a
            // guest of the survivor (same property, same check-in) is left out, or the reconcile would count that stay twice. The stays and the
            // property of the others go to the living profile at the end of the merges.
            migrationBuilder.Sql("""
                WITH RECURSIVE chain AS (
                    SELECT t."Id" AS tomb, t."OrgId" AS org, t."MergedIntoProfileId" AS next, 1 AS depth
                    FROM "GuestCrmProfiles" t
                    WHERE t."MergedIntoProfileId" IS NOT NULL AND t."PrimaryGuestId" IS NULL AND t."CompositeKeyHash" <> '' AND t."TotalStays" = 1
                        AND t."PropertyIdsJson" ~ '^\s*\[\s*"[0-9A-Fa-f-]{36}"\s*\]\s*$'
                    UNION ALL
                    SELECT c.tomb, c.org, p."MergedIntoProfileId", c.depth + 1
                    FROM chain c
                    JOIN "GuestCrmProfiles" p ON p."Id" = c.next AND p."OrgId" = c.org
                    WHERE p."MergedIntoProfileId" IS NOT NULL AND c.depth < 10
                ),
                ends AS (
                    SELECT c.tomb, c.next AS survivor
                    FROM chain c
                    JOIN "GuestCrmProfiles" s ON s."Id" = c.next AND s."OrgId" = c.org AND s."MergedIntoProfileId" IS NULL
                    JOIN "GuestCrmProfiles" t ON t."Id" = c.tomb
                    WHERE NOT EXISTS (
                        SELECT 1
                        FROM "Bookings" b
                        JOIN "Guests" g ON g."Id" = b."GuestId" AND g."OrgId" = b."OrgId"
                        WHERE b."OrgId" = c.org
                            AND g."GuestCrmProfileId" = c.next
                            AND b."CheckInDate" = t."FirstStayAt"
                            AND lower(b."PropertyId"::text) = lower(substring(t."PropertyIdsJson" from '"([0-9A-Fa-f-]{36})"')))
                ),
                recovered AS (
                    SELECT e.survivor,
                        sum(t."TotalStays") AS stays,
                        min(CASE WHEN t."FirstStayAt" > TIMESTAMPTZ '1900-01-01 00:00:00+00' THEN t."FirstStayAt" END) AS first_stay,
                        max(CASE WHEN t."LastStayAt" > TIMESTAMPTZ '1900-01-01 00:00:00+00' THEN t."LastStayAt" END) AS last_stay,
                        string_agg(t."PropertyIdsJson", ' ') AS property_ids
                    FROM ends e
                    JOIN "GuestCrmProfiles" t ON t."Id" = e.tomb
                    GROUP BY e.survivor
                )
                UPDATE "GuestCrmProfiles" AS s
                SET "ImportedStays" = s."ImportedStays" + r.stays,
                    "ImportedFirstStayAt" = LEAST(s."ImportedFirstStayAt", r.first_stay),
                    "ImportedLastStayAt" = GREATEST(s."ImportedLastStayAt", r.last_stay),
                    "LinkedPropertyIdsJson" = COALESCE((
                        SELECT '[' || string_agg('"' || ids.id || '"', ',' ORDER BY ids.id) || ']'
                        FROM (SELECT DISTINCT lower(parts[1]) AS id
                              FROM regexp_matches(s."LinkedPropertyIdsJson" || ' ' || r.property_ids,
                                  '"([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})"', 'g') AS m(parts)
                              ORDER BY 1 LIMIT 50) AS ids), '[]')
                FROM recovered r
                WHERE s."Id" = r.survivor;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ImportedFirstStayAt",
                table: "GuestCrmProfiles");

            migrationBuilder.DropColumn(
                name: "ImportedLastStayAt",
                table: "GuestCrmProfiles");

            migrationBuilder.DropColumn(
                name: "ImportedStays",
                table: "GuestCrmProfiles");

            migrationBuilder.DropColumn(
                name: "LinkedPropertyIdsJson",
                table: "GuestCrmProfiles");
        }
    }
}
