using Microsoft.EntityFrameworkCore;

namespace Aiflow.Server.Data;

public class AiflowDbContext(DbContextOptions<AiflowDbContext> options) : DbContext(options)
{
    public DbSet<Node> Nodes => Set<Node>();

    public DbSet<Snapshot> Snapshots => Set<Snapshot>();

    public DbSet<Command> Commands => Set<Command>();

    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    public DbSet<PushMark> PushMarks => Set<PushMark>();

    public DbSet<PushDevice> PushDevices => Set<PushDevice>();

    public DbSet<PushMessage> PushMessages => Set<PushMessage>();

    public DbSet<PushShown> PushShown => Set<PushShown>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Node>(e =>
        {
            e.ToTable("Nodes");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(43);
            e.Property(x => x.Name).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<Snapshot>(e =>
        {
            e.ToTable("Snapshots");
            e.HasKey(x => x.NodeId);
            e.Property(x => x.NodeId).HasMaxLength(43);
            e.HasOne(x => x.Node).WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Command>(e =>
        {
            e.ToTable("Commands");
            e.HasKey(x => x.Id);
            e.Property(x => x.NodeId).HasMaxLength(43);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasOne(x => x.Node).WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.NodeId, x.Status });
        });

        modelBuilder.Entity<AuditEntry>(e =>
        {
            e.ToTable("Audit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasIndex(x => x.At);
        });

        modelBuilder.Entity<PushMark>(e =>
        {
            e.ToTable("PushMarks");
            e.HasKey(x => new { x.NodeId, x.Project });
            e.Property(x => x.NodeId).HasMaxLength(43);
            e.Property(x => x.Project).HasMaxLength(64);
            e.HasOne(x => x.Node).WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PushDevice>(e =>
        {
            e.ToTable("PushDevices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.HasIndex(x => x.User);
        });

        modelBuilder.Entity<PushMessage>(e =>
        {
            e.ToTable("PushMessages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PushShown>(e =>
        {
            e.ToTable("PushShown");
            e.HasKey(x => new { x.DeviceId, x.Tag });
            e.Property(x => x.NodeId).HasMaxLength(43);
            e.Property(x => x.Project).HasMaxLength(64);
            e.HasIndex(x => x.NodeId);
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
