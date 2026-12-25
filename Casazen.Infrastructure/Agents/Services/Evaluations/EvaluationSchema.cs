using System.Data;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using AppContextEntity = Casazen.Core.Entities.AppContext;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>
/// The tables of the application, empty, in a schema that lives as long as a round. Nothing the application runs looks in there, so no job, no page and no count ever meets an invented
/// booking, and deleting everything a round wrote is deleting its schema.
/// </summary>
public sealed class EvaluationSchema(AppDbContext db, ILogger<EvaluationSchema> logger)
{
    // PostgreSQL keeps the locks of a transaction in a table of fixed size, shared with the whole server: hundreds of tables at once would fill it.
    private const int StatementsAtOnce = 40;
    private const int TimeoutSeconds = 120;
    private const string History = "__EFMigrationsHistory";

    // PostgreSQL writes the statements itself, with every name quoted by it. An index keeps its name, because the application knows a duplicate by the name of the index that refused it.
    private const string CopyStatements =
        """
        WITH app AS (
            SELECT c.oid, c.relname, n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = current_schema() AND c.relkind IN ('r', 'p') AND NOT c.relispartition AND c.relname <> @history)
        SELECT statement FROM (
            SELECT 0 AS step, relname, format('CREATE TABLE %I.%I (LIKE %I.%I INCLUDING ALL EXCLUDING INDEXES)', @schema, relname, nspname, relname) AS statement FROM app
            UNION ALL
            SELECT 1, relname, format('ALTER TABLE %I.%I ADD CONSTRAINT %I %s', @schema, relname, k.conname, pg_get_constraintdef(k.oid))
            FROM app JOIN pg_constraint k ON k.conrelid = app.oid WHERE k.contype IN ('p', 'u', 'x')
            UNION ALL
            SELECT 2, relname, format('INSERT INTO %I.%I (%s) OVERRIDING SYSTEM VALUE SELECT %s FROM %I.%I', @schema, relname, names.list, names.list, nspname, relname)
            FROM app CROSS JOIN LATERAL (
                SELECT string_agg(quote_ident(a.attname), ', ' ORDER BY a.attnum) AS list FROM pg_attribute a
                WHERE a.attrelid = app.oid AND a.attnum > 0 AND NOT a.attisdropped AND a.attgenerated = '') names
            WHERE relname = ANY(@kept)
            UNION ALL
            SELECT 3, relname, replace(pg_get_indexdef(i.indexrelid), format(' ON %I.', nspname), format(' ON %I.', @schema))
            FROM app JOIN pg_index i ON i.indrelid = app.oid
            WHERE i.indisvalid AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = i.indexrelid AND k.conrelid = app.oid AND k.contype IN ('p', 'u', 'x'))
            UNION ALL
            SELECT 4, relname, format('ALTER TABLE %I.%I ADD CONSTRAINT %I %s', @schema, relname, k.conname,
                replace(pg_get_constraintdef(k.oid), 'REFERENCES ', format('REFERENCES %I.', @schema)))
            FROM app JOIN pg_constraint k ON k.conrelid = app.oid WHERE k.contype = 'f') work
        ORDER BY step, relname, statement
        """;

    private const string DropStatements =
        "SELECT format('DROP TABLE %I.%I CASCADE', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relkind = 'r' ORDER BY c.relname";

    // What the application is born with and every organization shares.
    private static readonly Type[] Kept =
        [typeof(AppContextEntity), typeof(Role), typeof(RolePermission), typeof(TouristTaxExemptionReason), typeof(IstatRegionRule), typeof(ComuneImport), typeof(Comune)];

    public async Task CreateAsync(string schema, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await ExecuteAsync(await ReadAsync("SELECT format('CREATE SCHEMA %I', @schema)", ct, Name(schema)), ct);
            var kept = Kept.Select(type => db.Model.FindEntityType(type)!.GetTableName()!).ToArray();
            await ExecuteAsync(await ReadAsync(CopyStatements, ct, Name(schema), new NpgsqlParameter("history", History), new NpgsqlParameter("kept", kept)), ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task DropAsync(string schema, CancellationToken ct)
    {
        if (!schema.StartsWith(AgentEvaluation.SchemaPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Only the schema of a round can be deleted.", nameof(schema));

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await ExecuteAsync(await ReadAsync(DropStatements, ct, Name(schema)), ct);
            await ExecuteAsync(await ReadAsync("SELECT format('DROP SCHEMA IF EXISTS %I CASCADE', @schema)", ct, Name(schema)), ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// The schemas of rounds that are over and whose process died before deleting them. Test and production are schemas of the same database: only the rounds written in the table of this
    /// application are looked at.
    /// </summary>
    public async Task<int> DropLeftoversAsync(CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        List<string> found;
        try
        {
            found = await ReadAsync("SELECT nspname::text FROM pg_namespace WHERE starts_with(nspname::text, @schema)", ct, Name(AgentEvaluation.SchemaPrefix));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        var dropped = 0;
        foreach (var schema in found)
        {
            if (!Guid.TryParseExact(schema[AgentEvaluation.SchemaPrefix.Length..], "N", out var id)
                || !await db.AgentEvaluations.AsNoTracking().AnyAsync(round => round.Id == id && round.EndedAt != null, ct))
                continue;

            await DropAsync(schema, ct);
            dropped++;
            logger.LogWarning("The data of the agent evaluation {EvaluationId}, left by a process that ended, were deleted", id);
        }

        return dropped;
    }

    /// <summary>Only the schema of the round, without the one of the application after it: a table that is missing is an error, never a write among the real data.</summary>
    public string ConnectionStringOf(string schema, int maxConnections) =>
        new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            SearchPath = schema,
            MinPoolSize = 0,
            MaxPoolSize = Math.Max(maxConnections, 2),
            ApplicationName = "casazen-agent-evaluation",
        }.ConnectionString;

    private static NpgsqlParameter Name(string schema) => new("schema", schema);

    private async Task<List<string>> ReadAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var command = Command(sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(ct))
            rows.Add(reader.GetString(0));
        return rows;
    }

    private async Task ExecuteAsync(IReadOnlyList<string> statements, CancellationToken ct)
    {
        foreach (var some in statements.Chunk(StatementsAtOnce))
        {
            await using var command = Command(string.Join(";\n", some));
            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private NpgsqlCommand Command(string sql)
    {
        var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = TimeoutSeconds;
        return command;
    }
}
