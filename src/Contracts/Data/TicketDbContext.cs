using Microsoft.EntityFrameworkCore;

namespace Contracts.Data;

public class TicketDbContext(DbContextOptions<TicketDbContext> options) : DbContext(options)
{
    public DbSet<EventItem> Events => Set<EventItem>();
    public DbSet<Booking> Bookings => Set<Booking>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<EventItem>(entity =>
        {
            entity.ToTable("Events", table =>
            {
                table.HasCheckConstraint("CK_Events_AvailableTickets_NonNegative", "\"AvailableTickets\" >= 0");
                table.HasCheckConstraint("CK_Events_TotalTickets_NonNegative", "\"TotalTickets\" >= 0");
            });

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(1000).IsRequired();
            entity.Property(e => e.Venue).HasMaxLength(300).IsRequired();
            entity.Property(e => e.EventDate).IsRequired();
            entity.Property(e => e.TotalTickets).IsRequired();
            entity.Property(e => e.AvailableTickets).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<Booking>(entity =>
        {
            entity.ToTable("Bookings", table =>
            {
                table.HasCheckConstraint("CK_Bookings_Quantity_Positive", "\"Quantity\" > 0");
            });

            entity.HasKey(b => b.Id);
            entity.Property(b => b.UserId).HasMaxLength(100).IsRequired();
            entity.Property(b => b.Quantity).IsRequired();
            entity.Property(b => b.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            entity.Property(b => b.Note).HasMaxLength(500);
            entity.Property(b => b.IdempotencyKey).HasMaxLength(128);
            entity.Property(b => b.CorrelationId).HasMaxLength(128);
            entity.Property(b => b.ProcessedByWorker).HasMaxLength(150);
            entity.Property(b => b.CreatedAt).IsRequired();

            entity.HasIndex(b => b.UserId);
            entity.HasIndex(b => b.EventId);
            entity.HasIndex(b => b.Status);
            entity.HasIndex(b => b.CorrelationId);
            entity.HasIndex(b => b.IdempotencyKey)
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");

            entity.HasOne(b => b.Event)
                .WithMany()
                .HasForeignKey(b => b.EventId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

