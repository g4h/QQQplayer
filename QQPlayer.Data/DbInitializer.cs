using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using QQPlayer.Data.Entities;

namespace QQPlayer.Data;

/// <summary>Applies pending migrations, migrates legacy data, and creates the database.</summary>
public static class DbInitializer
{
    /// <summary>Schema version for one-time data repairs stored in SQLite <c>user_version</c>.</summary>
    private const long SchemaVersion = 2;
    private static readonly SqlitePragmaInterceptor PragmaInterceptor = new();

    private static bool TryFastPath(string connectionString)
    {
        try
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            var verObj = cmd.ExecuteScalar();
            var version = verObj is null or DBNull ? 0 : Convert.ToInt64(verObj);
            if (version < SchemaVersion) return false;

            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('MediaFile','Library','HiddenFolder','FavoriteFolder');";
            var countObj = cmd.ExecuteScalar();
            var count = countObj is null or DBNull ? 0 : Convert.ToInt64(countObj);
            if (count != 4) return false;

            cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            ApplyPragmas(connection);
        }

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            ApplyPragmas(connection);
            return Task.CompletedTask;
        }

        private static void ApplyPragmas(DbConnection connection)
        {
            try
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best-effort pragma setup; never fail opening a connection.
            }
        }
    }

    public static DbContextOptions<QplayerDbContext> CreateOptions(string connectionString) =>
        new DbContextOptionsBuilder<QplayerDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(PragmaInterceptor)
            .Options;

    public static void Initialize(string connectionString, ILogger? logger = null)
    {
        if (TryFastPath(connectionString))
        {
            logger?.LogInformation("Database ready (fast path) at {ConnectionString}", connectionString);
            return;
        }

        var options = CreateOptions(connectionString);

        using var db = new QplayerDbContext(options);
        db.Database.Migrate();
        EnsureHiddenFolderTable(db);
        EnsureFavoriteFolderTable(db);
        EnsureLibraryShowOnHome(db);

        // Ensure a writable WAL file exists next to the db (SQLite PRAGMA).
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        db.Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");
        db.Database.ExecuteSqlRaw("PRAGMA busy_timeout=5000;");

        // One-time repairs (full-table dedup + scope backfill) are expensive on large
        // libraries, so they run only when the recorded schema version is behind. New
        // rows always carry PathKey/LibraryId/Directory, so they never need re-running.
        var currentVersion = GetUserVersion(db);
        if (currentVersion < 1)
        {
            EnsureMediaPathKeyColumn(db);
            BackfillMediaPathKey(db);
            BackfillMediaScope(db);
        }

        // Legacy migration: pre-Library rows had no LibraryId (0). Create a default
        // library and attach any orphaned folders to it.
        if (!db.Libraries.Any())
        {
            var library = new Library { Name = "默认媒体库", CreatedAt = DateTime.Now };
            db.Libraries.Add(library);
            db.SaveChanges();

            var orphans = db.LibraryFolders.Where(f => f.LibraryId == 0).ToList();
            foreach (var folder in orphans)
            {
                folder.LibraryId = library.Id;
            }
            db.SaveChanges();
        }

        if (currentVersion < SchemaVersion)
            SetUserVersion(db);

        logger?.LogInformation("Database ready at {ConnectionString}", connectionString);
    }

    private static long GetUserVersion(QplayerDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) connection.Open();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            var value = cmd.ExecuteScalar();
            return value is null or DBNull ? 0 : Convert.ToInt64(value);
        }
        finally
        {
            if (opened) connection.Close();
        }
    }

    private static void SetUserVersion(QplayerDbContext db) =>
        db.Database.ExecuteSqlRaw($"PRAGMA user_version = {SchemaVersion};");

    private static void EnsureHiddenFolderTable(QplayerDbContext db)
    {
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS HiddenFolder (
                Id INTEGER NOT NULL CONSTRAINT PK_HiddenFolder PRIMARY KEY AUTOINCREMENT,
                LibraryId INTEGER NOT NULL,
                Path TEXT NOT NULL,
                HiddenAt TEXT NOT NULL
            );
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_HiddenFolder_LibraryId_Path
            ON HiddenFolder (LibraryId, Path);
            """);
    }

    private static void EnsureFavoriteFolderTable(QplayerDbContext db)
    {
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS FavoriteFolder (
                Id INTEGER NOT NULL CONSTRAINT PK_FavoriteFolder PRIMARY KEY AUTOINCREMENT,
                LibraryId INTEGER NOT NULL,
                Path TEXT NOT NULL,
                Name TEXT NOT NULL,
                FavoritedAt TEXT NOT NULL
            );
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_FavoriteFolder_LibraryId_Path
            ON FavoriteFolder (LibraryId, Path);
            """);
    }

    private static void EnsureMediaPathKeyColumn(QplayerDbContext db)
    {
        try
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MediaFile ADD COLUMN PathKey TEXT NOT NULL DEFAULT ''");
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // Existing databases already contain the compatibility column.
        }
    }

    private static void BackfillMediaPathKey(QplayerDbContext db)
    {
        db.Database.ExecuteSqlRaw("UPDATE MediaFile SET PathKey = lower(replace(Path, '/', '\\')) WHERE PathKey = ''");
        db.Database.ExecuteSqlRaw("""
            DELETE FROM MediaFile
            WHERE PathKey <> '' AND Id NOT IN
                (SELECT MIN(Id) FROM MediaFile WHERE PathKey <> '' GROUP BY PathKey);
            """);
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_MediaFile_PathKey ON MediaFile(PathKey)");
    }

    private static void EnsureLibraryShowOnHome(QplayerDbContext db)
    {
        try
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE Library ADD COLUMN ShowOnHome INTEGER NOT NULL DEFAULT 1");
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // Column already exists.
        }
    }

    /// <summary>Fills LibraryId / Directory on rows created before those columns existed.</summary>
    private static void BackfillMediaScope(QplayerDbContext db)
    {
        var needs = db.MediaFiles.Where(m => m.LibraryId == 0 || m.Directory == string.Empty).ToList();
        if (needs.Count == 0) return;

        var folders = db.LibraryFolders.AsNoTracking().ToList();
        foreach (var media in needs)
        {
            media.Directory = System.IO.Path.GetDirectoryName(media.Path) ?? string.Empty;
            LibraryFolder? best = null;
            foreach (var folder in folders)
            {
                var root = folder.Path.TrimEnd('\\', '/');
                if (!media.Path.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                    !media.Path.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (best is null || folder.Path.Length > best.Path.Length) best = folder;
            }
            if (best is not null) media.LibraryId = best.LibraryId;
        }
        db.SaveChanges();
    }

    public static string BuildConnectionString(string dbPath) =>
        $"Data Source={dbPath};Cache=Private;Default Timeout=5";
}
