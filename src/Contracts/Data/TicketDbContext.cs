using Microsoft.EntityFrameworkCore;

namespace Contracts.Data;

public class TicketDbContext(DbContextOptions<TicketDbContext> options) : DbContext(options)
{
    public DbSet<EventItem> Events => Set<EventItem>();
    public DbSet<EventSeat> EventSeats => Set<EventSeat>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<UserAccount> Users => Set<UserAccount>();
    public DbSet<Coupon> Coupons => Set<Coupon>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<EventItem>(entity =>
        {
            entity.ToTable("Events", table =>
            {
                table.HasCheckConstraint("CK_Events_AvailableTickets_NonNegative", "\"AvailableTickets\" >= 0");
                table.HasCheckConstraint("CK_Events_TotalTickets_NonNegative", "\"TotalTickets\" >= 0");
                table.HasCheckConstraint("CK_Events_MinPrice_NonNegative", "\"MinPrice\" >= 0");
            });

            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(1000).IsRequired();
            entity.Property(e => e.Venue).HasMaxLength(300).IsRequired();
            entity.Property(e => e.Category).HasMaxLength(60).IsRequired();
            entity.Property(e => e.ImageUrl).HasMaxLength(500).IsRequired();
            entity.Property(e => e.MinPrice).HasPrecision(18, 0).IsRequired();
            entity.Property(e => e.EventDate).IsRequired();
            entity.Property(e => e.TotalTickets).IsRequired();
            entity.Property(e => e.AvailableTickets).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired();
        });

        modelBuilder.Entity<EventSeat>(entity =>
        {
            entity.ToTable("EventSeats", table =>
            {
                table.HasCheckConstraint("CK_EventSeats_Price_NonNegative", "\"Price\" >= 0");
            });

            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedOnAdd();
            entity.Property(s => s.SeatCode).HasMaxLength(30).IsRequired();
            entity.Property(s => s.RowLabel).HasMaxLength(20).IsRequired();
            entity.Property(s => s.Zone).HasMaxLength(60).IsRequired();
            entity.Property(s => s.Price).HasPrecision(18, 0).IsRequired();
            entity.Property(s => s.Status)
                .HasConversion<string>()
                .HasMaxLength(20)
                .IsRequired();

            entity.HasIndex(s => new { s.EventId, s.SeatCode }).IsUnique();
            entity.HasIndex(s => new { s.EventId, s.Status });

            entity.HasOne(s => s.Event)
                .WithMany(e => e.Seats)
                .HasForeignKey(s => s.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserAccount>(entity =>
        {
            entity.ToTable("Users");

            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).ValueGeneratedOnAdd();
            entity.Property(u => u.Email).HasMaxLength(200).IsRequired();
            entity.Property(u => u.FullName).HasMaxLength(150).IsRequired();
            entity.Property(u => u.AvatarUrl).HasMaxLength(500);
            entity.Property(u => u.PasswordHash).HasMaxLength(300);
            entity.Property(u => u.GoogleSubjectId).HasMaxLength(200);
            entity.Property(u => u.Role).HasMaxLength(20).IsRequired();
            entity.Property(u => u.CreatedAt).IsRequired();

            entity.HasIndex(u => u.Email).IsUnique();
            entity.HasIndex(u => u.GoogleSubjectId)
                .IsUnique()
                .HasFilter("\"GoogleSubjectId\" IS NOT NULL");
        });

        modelBuilder.Entity<Coupon>(entity =>
        {
            entity.ToTable("Coupons", table =>
            {
                table.HasCheckConstraint("CK_Coupons_DiscountValue_NonNegative", "\"DiscountValue\" >= 0");
                table.HasCheckConstraint("CK_Coupons_MinOrderAmount_NonNegative", "\"MinOrderAmount\" >= 0");
            });

            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).ValueGeneratedOnAdd();
            entity.Property(c => c.Code).HasMaxLength(50).IsRequired();
            entity.Property(c => c.Description).HasMaxLength(300).IsRequired();
            entity.Property(c => c.DiscountType).HasMaxLength(20).IsRequired();
            entity.Property(c => c.DiscountValue).HasPrecision(18, 0).IsRequired();
            entity.Property(c => c.MinOrderAmount).HasPrecision(18, 0).IsRequired();
            entity.Property(c => c.MaxDiscountAmount).HasPrecision(18, 0);
            entity.Property(c => c.IsActive).IsRequired();
            entity.Property(c => c.UsageCount).IsRequired();
            entity.Property(c => c.CreatedAt).IsRequired();

            entity.HasIndex(c => c.Code).IsUnique();
        });

        modelBuilder.Entity<Booking>(entity =>
        {
            entity.ToTable("Bookings", table =>
            {
                table.HasCheckConstraint("CK_Bookings_Quantity_Positive", "\"Quantity\" > 0");
                table.HasCheckConstraint("CK_Bookings_TotalAmount_NonNegative", "\"TotalAmount\" >= 0");
            });

            entity.HasKey(b => b.Id);
            entity.Property(b => b.UserId).HasMaxLength(200).IsRequired();
            entity.Property(b => b.CustomerName).HasMaxLength(150);
            entity.Property(b => b.CustomerEmail).HasMaxLength(200);
            entity.Property(b => b.Quantity).IsRequired();
            entity.Property(b => b.SeatCodes).HasMaxLength(1000);
            entity.Property(b => b.SeatIdsJson).HasMaxLength(2000);
            entity.Property(b => b.UnitPrice).HasPrecision(18, 0).IsRequired();
            entity.Property(b => b.SubtotalAmount).HasPrecision(18, 0).IsRequired();
            entity.Property(b => b.DiscountAmount).HasPrecision(18, 0).IsRequired();
            entity.Property(b => b.TotalAmount).HasPrecision(18, 0).IsRequired();
            entity.Property(b => b.CouponCode).HasMaxLength(50);
            entity.Property(b => b.PaymentMethod).HasMaxLength(40);
            entity.Property(b => b.PaymentStatus).HasMaxLength(20).IsRequired();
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
            entity.HasIndex(b => b.CustomerEmail);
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
