using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Data;

public sealed class HubDbContext(DbContextOptions<HubDbContext> options) : IdentityDbContext<HubUser>(options)
{
    public DbSet<InviteCode> InviteCodes => Set<InviteCode>();
    public DbSet<Server> Servers => Set<Server>();
    public DbSet<EnrollmentToken> EnrollmentTokens => Set<EnrollmentToken>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<HubKey> HubKeys => Set<HubKey>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<ImageUpdate> ImageUpdates => Set<ImageUpdate>();
    public DbSet<HubSetting> Settings => Set<HubSetting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<HubUser>(e => e.Property(u => u.DisplayName).HasMaxLength(100));

        b.Entity<InviteCode>(e =>
        {
            e.ToTable("invite_codes");
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.Property(x => x.CodeHash).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Server>(e =>
        {
            e.ToTable("servers");
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(63);
            e.Property(x => x.AgentUrl).HasMaxLength(255);
        });

        b.Entity<EnrollmentToken>(e =>
        {
            e.ToTable("enrollment_tokens");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasOne(x => x.Server).WithMany().HasForeignKey(x => x.ServerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("audit");
            e.HasIndex(x => x.At);
            e.Property(x => x.Action).HasMaxLength(64);
        });

        b.Entity<HubKey>(e => e.ToTable("hub_keys"));

        b.Entity<HubSetting>(e =>
        {
            e.ToTable("settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.UpdatedBy).HasMaxLength(128);
        });

        b.Entity<ApiToken>(e =>
        {
            e.ToTable("api_tokens");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.Prefix).HasMaxLength(16);
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.Scopes).HasMaxLength(500);
            e.Property(x => x.LastUsedIp).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ImageUpdate>(e =>
        {
            e.ToTable("image_updates");
            e.HasIndex(x => new { x.ServerId, x.Unit, x.StartedAt });
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.Result);
            e.Property(x => x.Server).HasMaxLength(63);
            e.Property(x => x.Kind).HasMaxLength(16).HasDefaultValue("dockerweb");
            e.Property(x => x.Unit).HasMaxLength(128);
            e.Property(x => x.Container).HasMaxLength(160);
            e.Property(x => x.Reference).HasMaxLength(255);
            e.Property(x => x.FromVersion).HasMaxLength(128);
            e.Property(x => x.ToVersion).HasMaxLength(128);
            e.Property(x => x.FromDigest).HasMaxLength(80);
            e.Property(x => x.ToDigest).HasMaxLength(80);
            e.Property(x => x.Result).HasMaxLength(16);
            e.Property(x => x.Trigger).HasMaxLength(16);
            e.Property(x => x.User).HasMaxLength(128);
            e.Property(x => x.JobId).HasMaxLength(32);
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.Ignore(x => x.Success);
        });
    }
}
