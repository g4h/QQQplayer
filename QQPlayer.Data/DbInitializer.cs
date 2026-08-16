using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QQPlayer.Data.Entities;

namespace QQPlayer.Data;

/// <summary>Applies pending migrations, migrates legacy data, and creates the database.</summary>
public static class DbInitializer
{
    public static void Initialize(string connectionString, ILogger? logger = null)
    {
        var options = new DbContextOptionsBuilder<QplayerDbContext>()
            .UseSqlite(connectionString)
            .Options;

        using var db = new QplayerDbContext(options);
        db.Database.Migrate();

        // Ensure a writable WAL file exists next to the db (SQLite PRAGMA).
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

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

        logger?.LogInformation("Database ready at {ConnectionString}", connectionString);
    }

    public static string BuildConnectionString(string dbPath) =>
        $"Data Source={dbPath}";
}
