using HSKaraoke.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Data;

public class KaraokeDbContext(DbContextOptions<KaraokeDbContext> options) : DbContext(options)
{
    /// <summary>Clock used for automatic timestamps; replaceable in tests.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    public DbSet<Provider> Providers => Set<Provider>();
    public DbSet<Artist> Artists => Set<Artist>();
    public DbSet<Song> Songs => Set<Song>();
    public DbSet<SongArtist> SongArtists => Set<SongArtist>();
    public DbSet<ViewSnapshot> ViewSnapshots => Set<ViewSnapshot>();
    public DbSet<SongStats> SongStats => Set<SongStats>();
    public DbSet<QueueEntry> QueueEntries => Set<QueueEntry>();
    public DbSet<PlayHistory> PlayHistory => Set<PlayHistory>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<ImportItem> ImportItems => Set<ImportItem>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        var b = configurationBuilder;
        // Enums as readable text, so the database stays understandable with any SQLite tool.
        b.Properties<MediaStatus>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<MetadataStatus>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<ArtistRole>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<QueueStatus>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<ImportKind>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<ImportJobStatus>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<ImportItemAction>().HaveConversion<string>().HaveMaxLength(20);
        b.Properties<ImportItemStatus>().HaveConversion<string>().HaveMaxLength(20);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var b = modelBuilder;
        b.Entity<Provider>(e =>
        {
            e.ToTable("providers");
            e.Property(x => x.Name).HasMaxLength(200);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.YoutubeChannelId).HasMaxLength(64);
            e.HasIndex(x => x.YoutubeChannelId);
            e.Property(x => x.DefaultLanguage).HasMaxLength(20);
        });

        b.Entity<Artist>(e =>
        {
            e.ToTable("artists");
            e.Property(x => x.NameNative).HasMaxLength(300);
            e.HasIndex(x => x.NameNative).IsUnique();
            e.Property(x => x.NameLatin).HasMaxLength(300);
            e.HasIndex(x => x.NameLatin);
            e.Property(x => x.SortName).HasMaxLength(300);
        });

        b.Entity<Song>(e =>
        {
            e.ToTable("songs");
            e.Property(x => x.TitleNative).HasMaxLength(500);
            e.Property(x => x.TitleLatin).HasMaxLength(500);
            e.Property(x => x.TitleEnglish).HasMaxLength(500);
            e.Property(x => x.Language).HasMaxLength(20);
            e.Property(x => x.YoutubeVideoId).HasMaxLength(16);
            e.HasIndex(x => x.YoutubeVideoId).IsUnique();
            e.Property(x => x.YoutubeTitleRaw).HasMaxLength(500);
            e.Property(x => x.ThumbnailUrl).HasMaxLength(1024);
            e.Property(x => x.Genre).HasMaxLength(100);
            e.Property(x => x.MediaPath).HasMaxLength(1024);
            e.Property(x => x.MediaError).HasMaxLength(1000);
            e.Property(x => x.SpectrumPath).HasMaxLength(1024);
            e.HasIndex(x => x.Language);
            e.HasIndex(x => x.ProviderId);
            e.HasIndex(x => x.MediaStatus);
            e.HasIndex(x => x.MetadataStatus);
            e.HasIndex(x => x.CreatedAt);
            e.HasOne(x => x.Provider).WithMany(p => p.Songs).HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<SongArtist>(e =>
        {
            e.ToTable("song_artists");
            e.HasKey(x => new { x.SongId, x.ArtistId, x.Role });
            e.HasIndex(x => x.ArtistId);
            e.HasOne(x => x.Song).WithMany(s => s.Artists).HasForeignKey(x => x.SongId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Artist).WithMany(a => a.Songs).HasForeignKey(x => x.ArtistId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ViewSnapshot>(e =>
        {
            e.ToTable("view_snapshots");
            e.HasKey(x => new { x.SongId, x.CapturedAt });
            e.HasIndex(x => x.CapturedAt);
            e.HasOne(x => x.Song).WithMany().HasForeignKey(x => x.SongId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SongStats>(e =>
        {
            e.ToTable("song_stats");
            e.HasKey(x => x.SongId);
            e.HasIndex(x => x.HotRank);
            e.HasOne(x => x.Song).WithOne(s => s.Stats).HasForeignKey<SongStats>(x => x.SongId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<QueueEntry>(e =>
        {
            e.ToTable("queue_entries");
            e.Property(x => x.Nickname).HasMaxLength(100);
            e.Property(x => x.GuestToken).HasMaxLength(64);
            e.HasIndex(x => new { x.Status, x.Position });
            e.HasOne(x => x.Song).WithMany().HasForeignKey(x => x.SongId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PlayHistory>(e =>
        {
            e.ToTable("play_history");
            e.Property(x => x.Nickname).HasMaxLength(100);
            e.HasIndex(x => new { x.SongId, x.PlayedAt });
            e.HasIndex(x => x.PlayedAt);
            e.HasOne(x => x.Song).WithMany().HasForeignKey(x => x.SongId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ImportJob>(e =>
        {
            e.ToTable("import_jobs");
            e.Property(x => x.SourceUrl).HasMaxLength(1024);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.Message).HasMaxLength(2000);
            e.HasIndex(x => x.CreatedAt);
            e.HasOne(x => x.Provider).WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<ImportItem>(e =>
        {
            e.ToTable("import_items");
            e.Property(x => x.YoutubeVideoId).HasMaxLength(16);
            e.Property(x => x.RawTitle).HasMaxLength(500);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasIndex(x => new { x.JobId, x.YoutubeVideoId }).IsUnique();
            e.HasOne(x => x.Job).WithMany(j => j.Items).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Setting>(e =>
        {
            e.ToTable("settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTimes();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StampTimes();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void StampTimes()
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        foreach (var entry in ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case ITimestamped t when entry.State == EntityState.Added:
                    if (t.CreatedAt == default) t.CreatedAt = now;
                    t.UpdatedAt = now;
                    break;
                case ITimestamped t when entry.State == EntityState.Modified:
                    t.UpdatedAt = now;
                    break;
                case QueueEntry q when entry.State == EntityState.Added && q.CreatedAt == default:
                    q.CreatedAt = now;
                    break;
                case ImportJob j when entry.State == EntityState.Added && j.CreatedAt == default:
                    j.CreatedAt = now;
                    break;
                case Setting s when entry.State is EntityState.Added or EntityState.Modified:
                    s.UpdatedAt = now;
                    break;
            }
        }
    }
}
