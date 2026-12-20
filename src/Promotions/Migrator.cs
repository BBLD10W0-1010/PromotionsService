using Npgsql;

namespace Promotions;

public static class Migrator
{
    public static async Task ApplyAsync(NpgsqlDataSource database)
    {
        await using var connection = await database.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var init = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(3202601);
            CREATE SCHEMA IF NOT EXISTS promotions;
            CREATE TABLE IF NOT EXISTS promotions.migrations(name text PRIMARY KEY);
            """, connection, tx);
        await init.ExecuteNonQueryAsync();

        var assembly = typeof(Migrator).Assembly;
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            await using var exists = new NpgsqlCommand("SELECT 1 FROM promotions.migrations WHERE name=$1", connection, tx);
            exists.Parameters.AddWithValue(name);
            if (await exists.ExecuteScalarAsync() is not null) continue;
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await using var migrate = new NpgsqlCommand(await reader.ReadToEndAsync(), connection, tx);
            await migrate.ExecuteNonQueryAsync();
            await using var record = new NpgsqlCommand("INSERT INTO promotions.migrations VALUES ($1)", connection, tx);
            record.Parameters.AddWithValue(name);
            await record.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
}
