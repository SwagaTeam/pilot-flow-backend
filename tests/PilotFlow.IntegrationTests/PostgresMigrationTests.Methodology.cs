using System.Security.Cryptography;
using System.Text;
using Npgsql;
using PilotFlow.Infrastructure.Persistence;

namespace PilotFlow.IntegrationTests;

public sealed partial class PostgresMigrationTests
{
    [Fact]
    public async Task MethodologyUpgrade_OnlyChangesDraftsAndRestoresIdentityGuards()
    {
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await ApplyLegacySchemaAsync(dataSource);
        await using var seed = dataSource.CreateCommand("""
            BEGIN;
            INSERT INTO pilot.analysis (id, owner_subject)
            VALUES (md5('draft-analysis')::uuid, 'owner'), (md5('fixed-analysis')::uuid, 'owner');
            INSERT INTO pilot.analysis_version (id, analysis_id, version_number, rules_version, title)
            VALUES (md5('draft')::uuid, md5('draft-analysis')::uuid, 1, 'fck-2026-tz-v1', 'Draft'),
                   (md5('fixed')::uuid, md5('fixed-analysis')::uuid, 1, 'fck-2026-tz-v1', 'Fixed');
            INSERT INTO pilot.family (id, version_id, name, confirmation_evidence)
            VALUES (md5('draft-family')::uuid, md5('draft')::uuid, 'Draft family', '{}'),
                   (md5('fixed-family')::uuid, md5('fixed')::uuid, 'Fixed family', '{}');
            INSERT INTO pilot.selection (version_id, family_id, mode, direct_basis_evidence)
            VALUES (md5('draft')::uuid, md5('draft-family')::uuid, 'ranked', '{}'),
                   (md5('fixed')::uuid, md5('fixed-family')::uuid, 'ranked', '{}');
            INSERT INTO pilot.decision (id, version_id, analysis_id, family_id, created_by_subject,
                created_by_name, snapshot_schema_version, rules_version, snapshot, snapshot_sha256)
            VALUES (md5('decision')::uuid, md5('fixed')::uuid, md5('fixed-analysis')::uuid,
                md5('fixed-family')::uuid, 'owner', 'Owner', '1.0', 'fck-2026-tz-v1', '{}', repeat('b', 64));
            UPDATE pilot.analysis_version SET state = 'fixed', revision = 2 WHERE id = md5('fixed')::uuid;
            COMMIT;
            """);
        await seed.ExecuteNonQueryAsync(CancellationToken.None);
        await PostgresMigrator.ApplyAsync(dataSource, CancellationToken.None);
        await PostgresMigrator.ApplyAsync(dataSource, CancellationToken.None);

        Assert.Equal(1L, await ScalarAsync(dataSource, """
            SELECT count(*) FROM pilot.analysis_version WHERE id = md5('draft')::uuid
              AND rules_version = 'fck-2026-mr11-v2' AND revision = 2 AND state = 'draft'
            """));
        Assert.Equal(1L, await ScalarAsync(dataSource, """
            SELECT count(*) FROM pilot.analysis_version WHERE id = md5('fixed')::uuid
              AND rules_version = 'fck-2026-tz-v1' AND revision = 2 AND state = 'fixed'
            """));
        Assert.Equal(1L, await ScalarAsync(dataSource, "SELECT count(*) FROM pilot.selection WHERE version_id = md5('fixed')::uuid"));
        Assert.Equal(0L, await ScalarAsync(dataSource, "SELECT count(*) FROM pilot.selection WHERE version_id = md5('draft')::uuid"));
        Assert.Equal(1L, await ScalarAsync(dataSource, "SELECT count(*) FROM pilot.decision WHERE snapshot = '{}'::jsonb AND snapshot_sha256 = repeat('b', 64)"));
        await using var invalid = dataSource.CreateCommand("UPDATE pilot.analysis_version SET title = 'Invalid' WHERE id = md5('draft')::uuid");
        var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync(CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Contains("revision_must_increment", error.MessageText, StringComparison.Ordinal);
    }

    private static async Task ApplyLegacySchemaAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var history = new NpgsqlCommand("""
            CREATE SCHEMA pilot_migrations;
            CREATE TABLE pilot_migrations.history (
                version integer PRIMARY KEY, sha256 text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now());
            """, connection, transaction);
        await history.ExecuteNonQueryAsync();
        for (var version = 1; version <= 2; version++)
        {
            await using var source = typeof(PostgresMigrator).Assembly.GetManifestResourceStream($"Migrations.V{version:000}.sql")!;
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer);
            var bytes = buffer.ToArray();
            await using var migration = new NpgsqlCommand("SET LOCAL search_path = pilot, pg_temp;\n" + Encoding.UTF8.GetString(bytes), connection, transaction);
            await migration.ExecuteNonQueryAsync();
            await using var record = new NpgsqlCommand("INSERT INTO pilot_migrations.history (version, sha256) VALUES ($1, $2)", connection, transaction);
            record.Parameters.AddWithValue(version);
            record.Parameters.AddWithValue(Convert.ToHexString(SHA256.HashData(bytes)));
            await record.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
