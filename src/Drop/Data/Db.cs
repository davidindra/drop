using Dapper;
using Drop.Config;
using Microsoft.Data.Sqlite;

namespace Drop.Data;

/// <summary>The SQLite connection and simple versioned migrations from embedded .sql files.</summary>
public sealed class Db
{
    private readonly string _connectionString;

    static Db()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public Db(DropOptions options)
    {
        Directory.CreateDirectory(options.DataDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.DataDir, "drop.db"),
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task<SqliteConnection> OpenAsync()
    {
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync();
        await c.ExecuteAsync("PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 10000;");
        return c;
    }

    public void Migrate(ILogger logger)
    {
        using var c = new SqliteConnection(_connectionString);
        c.Open();
        c.Execute("PRAGMA journal_mode = WAL;");
        c.Execute("CREATE TABLE IF NOT EXISTS schema_migrations (version TEXT PRIMARY KEY, applied_at INTEGER NOT NULL);");
        var applied = c.Query<string>("SELECT version FROM schema_migrations").ToHashSet();

        var asm = typeof(Db).Assembly;
        var scripts = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Data.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal);
        foreach (var name in scripts)
        {
            var version = name[(name.IndexOf(".Data.Migrations.", StringComparison.Ordinal) + ".Data.Migrations.".Length)..^4];
            if (applied.Contains(version))
            {
                continue;
            }

            using var stream = asm.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var sql = reader.ReadToEnd();
            using var tx = c.BeginTransaction();
            c.Execute(sql, transaction: tx);
            c.Execute("INSERT INTO schema_migrations (version, applied_at) VALUES (@version, @now)",
                new { version, now = Clock.Now() }, tx);
            tx.Commit();
            logger.LogInformation("Applied the migration {Version}", version);
        }
    }
}
