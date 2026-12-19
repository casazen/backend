using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BackfillAutomaticMessageAnswersGuestThread : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // An automatic message of CasaZen (GuestMessageSender.Host = 1, MessageOrigin.Automation = 4) now takes the conversation out of «Da rispondere»:
            // the ones written before this rule did not move LastHostMessageAt. HostReadAt stays as it is, so the guest's messages remain unread.
            migrationBuilder.Sql("""
                UPDATE "GuestThreads" AS t
                SET "LastHostMessageAt" = m."LastAutomaticAt"
                FROM (
                    SELECT "ThreadId", MAX("CreatedAt") AS "LastAutomaticAt"
                    FROM "GuestMessages"
                    WHERE "Sender" = 1 AND "Origin" = 4
                    GROUP BY "ThreadId"
                ) AS m
                WHERE m."ThreadId" = t."Id"
                  AND (t."LastHostMessageAt" IS NULL OR t."LastHostMessageAt" < m."LastAutomaticAt");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
