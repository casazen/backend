using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261218221500_RenameChannelManagerAuthCode")]
    public partial class RenameChannelManagerAuthCode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The refusal code is shown to clients: the one that named the provider is rewritten wherever a failure or a reason is kept. Only
            // exact matches change, so a column holding free text is left as it was.
            migrationBuilder.Sql(Rewrite("octorate_auth_failed", "cm_auth_failed"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Rewrite("cm_auth_failed", "octorate_auth_failed"));
        }

        private static string Rewrite(string from, string to) => $$"""
            DO $$
            DECLARE c record;
            BEGIN
                FOR c IN
                    SELECT col.table_name, col.column_name
                    FROM information_schema.columns col
                    JOIN information_schema.tables t ON t.table_schema = col.table_schema AND t.table_name = col.table_name
                    WHERE col.table_schema = current_schema()
                      AND t.table_type = 'BASE TABLE'
                      AND col.data_type IN ('text', 'character varying')
                      AND (col.column_name ILIKE '%error%' OR col.column_name ILIKE '%reason%')
                      AND coalesce(col.character_maximum_length, {{to.Length}}) >= {{to.Length}}
                LOOP
                    EXECUTE format('UPDATE %I.%I SET %I = %L WHERE %I = %L',
                        current_schema(), c.table_name, c.column_name, '{{to}}', c.column_name, '{{from}}');
                END LOOP;
            END $$;
            """;
    }
}
