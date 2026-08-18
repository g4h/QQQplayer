using Microsoft.EntityFrameworkCore;
using QQPlayer.Data.Entities;

namespace QQPlayer.Data;

public class QplayerDbContext : DbContext
{
    public QplayerDbContext(DbContextOptions<QplayerDbContext> options) : base(options)
    {
    }

    public DbSet<MediaFile> MediaFiles => Set<MediaFile>();
    public DbSet<Library> Libraries => Set<Library>();
    public DbSet<LibraryFolder> LibraryFolders => Set<LibraryFolder>();
    public DbSet<MediaFolder> MediaFolders => Set<MediaFolder>();
    public DbSet<HiddenFolder> HiddenFolders => Set<HiddenFolder>();
    public DbSet<FavoriteFolder> FavoriteFolders => Set<FavoriteFolder>();
    public DbSet<PlaybackHistory> PlaybackHistories => Set<PlaybackHistory>();
    public DbSet<Thumbnail> Thumbnails => Set<Thumbnail>();
    public DbSet<Metadata> Metadatas => Set<Metadata>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MediaFile>(e =>
        {
            e.ToTable("MediaFile");
            e.HasIndex(x => x.Path);
            e.HasIndex(x => x.PathKey).IsUnique();
            e.HasIndex(x => new { x.LibraryId, x.Directory });
            e.HasIndex(x => x.LibraryFolderId);
            e.Property(x => x.Path).IsRequired();
            e.Property(x => x.PathKey).IsRequired();
            e.Property(x => x.Directory).IsRequired();
            e.Property(x => x.FileName).IsRequired();
            e.Property(x => x.Ext).IsRequired();
            e.HasOne(x => x.History).WithOne(x => x.Media)
                .HasForeignKey<PlaybackHistory>(x => x.MediaId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Thumbnail).WithOne(x => x.Media)
                .HasForeignKey<Thumbnail>(x => x.MediaId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Metadata).WithOne(x => x.Media)
                .HasForeignKey<Metadata>(x => x.MediaId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.LibraryFolder).WithMany(x => x.MediaFiles)
                .HasForeignKey(x => x.LibraryFolderId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Library>(e =>
        {
            e.ToTable("Library");
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).IsRequired();
            e.HasMany(x => x.Folders).WithOne(x => x.Library)
                .HasForeignKey(x => x.LibraryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LibraryFolder>(e =>
        {
            e.ToTable("LibraryFolder");
            e.HasIndex(x => new { x.LibraryId, x.Path }).IsUnique();
            e.Property(x => x.Path).IsRequired();
        });

        modelBuilder.Entity<MediaFolder>(e =>
        {
            e.ToTable("MediaFolder");
            e.HasIndex(x => new { x.LibraryId, x.Path }).IsUnique();
            e.Property(x => x.Path).IsRequired();
        });

        modelBuilder.Entity<HiddenFolder>(e =>
        {
            e.ToTable("HiddenFolder");
            e.HasIndex(x => new { x.LibraryId, x.Path }).IsUnique();
            e.Property(x => x.Path).IsRequired();
        });

        modelBuilder.Entity<FavoriteFolder>(e =>
        {
            e.ToTable("FavoriteFolder");
            e.HasIndex(x => new { x.LibraryId, x.Path }).IsUnique();
            e.Property(x => x.Path).IsRequired();
        });

        modelBuilder.Entity<PlaybackHistory>(e =>
        {
            e.ToTable("PlaybackHistory");
            e.HasIndex(x => x.MediaId).IsUnique();
            e.HasIndex(x => new { x.Completed, x.LastPlayedAt });
        });

        modelBuilder.Entity<Thumbnail>(e =>
        {
            e.ToTable("Thumbnail");
            e.HasIndex(x => x.MediaId).IsUnique();
            e.Property(x => x.Path).IsRequired();
        });

        modelBuilder.Entity<Metadata>(e =>
        {
            e.ToTable("Metadata");
            e.HasIndex(x => x.MediaId).IsUnique();
        });
    }
}
