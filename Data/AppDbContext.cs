using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Management.Api.Features.Users;
using Management.Api.Models;
using Management.Api.Notifier;
using Management.Api.Plugins.Loading;
using Management.Api.Plugins.Runtime;
using Management.Api.Plugins.Storage;

namespace Management.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<ContainerMetric> ContainerMetrics { get; set; }
    public DbSet<HostMetric> HostMetrics { get; set; }

    // Plugin events (docs/plugins.md, section 7.3)
    public DbSet<Occurrence> Events { get; set; }
    public DbSet<State> States { get; set; }
    public DbSet<PendingCheck> PendingChecks { get; set; }
    public DbSet<OutgoingNotification> Notifications { get; set; }

    // Logins (docs/api.md, section 3)
    public DbSet<User> Users { get; set; }
    public DbSet<Session> Sessions { get; set; }

    // Enums as lowercase text, so the tables read like the plugin files
    private static readonly ValueConverter<Severity, string> SeverityConverter =
        new(severity => severity.ToString().ToLower(), text => Enum.Parse<Severity>(text, true));

    private static readonly ValueConverter<CheckKind, string> CheckKindConverter =
        new(kind => kind.ToString().ToLower(), text => Enum.Parse<CheckKind>(text, true));

    private static ValueConverter<T, string> Lowercase<T>() where T : struct, Enum =>
        new(value => value.ToString().ToLower(), text => Enum.Parse<T>(text, true));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasIndex(u => u.Name).IsUnique();
            entity.Property(u => u.Role).HasConversion(Lowercase<Role>());
        });

        modelBuilder.Entity<Session>(entity =>
        {
            entity.HasOne(s => s.User).WithMany().OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(s => s.UserId);
        });

        // TimescaleDB requires the time column in every unique index of a hypertable; create_hypertable
        // adds its own index on RecordedAt.
        modelBuilder.Entity<ContainerMetric>()
            .HasKey(m => new { m.ContainerName, m.RecordedAt });

        modelBuilder.Entity<HostMetric>()
            .HasKey(m => new { m.Metric, m.RecordedAt });

        modelBuilder.Entity<Occurrence>(entity =>
        {
            entity.ToTable("Events");
            entity.HasKey(o => o.Id);
            entity.Property(o => o.Severity).HasConversion(SeverityConverter);
            entity.Property(o => o.Data).HasColumnType("jsonb")
                .HasConversion(ValueJson.FieldsConverter, ValueJson.FieldsComparer);
            entity.HasIndex(o => new { o.Plugin, o.Event, o.Time });
            entity.HasIndex(o => o.Time);
            entity.HasIndex(o => o.StateId);
        });

        modelBuilder.Entity<State>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Severity).HasConversion(SeverityConverter);
            entity.Property(s => s.Data).HasColumnType("jsonb")
                .HasConversion(ValueJson.FieldsConverter, ValueJson.FieldsComparer);
            // At most one open state per event and key; a null key counts as a key too
            entity.HasIndex(s => new { s.Plugin, s.Event, s.Key })
                .IsUnique()
                .HasFilter("\"EndedAt\" IS NULL")
                .AreNullsDistinct(false);
            entity.HasIndex(s => s.OpenedAt);
        });

        modelBuilder.Entity<PendingCheck>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Kind).HasConversion(CheckKindConverter);
            entity.Property(c => c.Trigger).HasColumnType("jsonb")
                .HasConversion(ValueJson.FiringConverter, ValueJson.FiringComparer);
            entity.HasIndex(c => c.DueAt);
        });

        modelBuilder.Entity<OutgoingNotification>(entity =>
        {
            entity.ToTable("Notifications");
            entity.HasKey(n => n.Id);
            entity.Property(n => n.Severity).HasConversion(SeverityConverter);
            entity.Property(n => n.Kind).HasConversion(Lowercase<NotificationKind>());
            entity.Property(n => n.Channel).HasConversion(Lowercase<NotificationChannel>());
            entity.Property(n => n.Status).HasConversion(Lowercase<NotificationStatus>());
            entity.Property(n => n.Priority).HasConversion(Lowercase<NtfyPriority>());
            entity.HasIndex(n => new { n.Status, n.DueAt });
            entity.HasIndex(n => n.StateId);
            entity.HasIndex(n => new { n.Plugin, n.Event, n.Key, n.Channel, n.SentAt });
        });
    }
}
