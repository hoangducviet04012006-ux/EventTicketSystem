using Contracts;
using Contracts.Data;
using Contracts.Helpers;
using Microsoft.EntityFrameworkCore;

namespace TicketApi.Data;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(
        IServiceProvider serviceProvider,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        const int maxRetries = 5;
        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                await using var scope = serviceProvider.CreateAsyncScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<TicketDbContext>();

                var created = await dbContext.Database.EnsureCreatedAsync(cancellationToken);
                logger.LogInformation(
                    created
                        ? "Đã khởi tạo mới lược đồ bảng PostgreSQL qua EnsureCreated()."
                        : "Lược đồ bảng PostgreSQL đã tồn tại.");

                if (!created)
                {
                    await EnsureSchemaUpgradedAsync(dbContext, cancellationToken);
                }

                await SeedUsersAsync(dbContext, logger, cancellationToken);
                await SeedCouponsAsync(dbContext, logger, cancellationToken);
                await SeedEventsAndSeatsAsync(dbContext, logger, cancellationToken);

                return;
            }
            catch (Exception ex) when (attempt < maxRetries && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    ex,
                    "Chưa thể kết nối/khởi tạo PostgreSQL (lần {Attempt}/{MaxRetries}). Thử lại sau 2 giây...",
                    attempt,
                    maxRetries);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
    }

    private static async Task SeedUsersAsync(TicketDbContext db, ILogger logger, CancellationToken ct)
    {
        if (await db.Users.AnyAsync(ct))
            return;

        var now = DateTime.UtcNow;
        var users = new List<UserAccount>
        {
            new()
            {
                Email = "admin@ticketflow.vn",
                FullName = "Quản trị viên TicketFlow",
                PasswordHash = PasswordHasher.Hash("Admin@123"),
                Role = "Admin",
                CreatedAt = now
            },
            new()
            {
                Email = "khachhang@ticketflow.vn",
                FullName = "Nguyễn Minh Anh",
                PasswordHash = PasswordHasher.Hash("123456"),
                Role = "Customer",
                CreatedAt = now
            }
        };

        db.Users.AddRange(users);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Đã seed {Count} tài khoản mẫu vào bảng Users.", users.Count);
    }

    private static async Task SeedCouponsAsync(TicketDbContext db, ILogger logger, CancellationToken ct)
    {
        if (await db.Coupons.AnyAsync(ct))
            return;

        var now = DateTime.UtcNow;
        var coupons = new List<Coupon>
        {
            new()
            {
                Code = "CHAOMUNG10",
                Description = "Giảm 10% tổng giá trị đơn vé cho thành viên TicketFlow",
                DiscountType = "Percent",
                DiscountValue = 10,
                MinOrderAmount = 0,
                IsActive = true,
                CreatedAt = now
            },
            new()
            {
                Code = "TICKETFLOW50",
                Description = "Giảm ngay 50.000đ cho đơn đặt vé từ 500.000đ",
                DiscountType = "Fixed",
                DiscountValue = 50_000,
                MinOrderAmount = 500_000,
                IsActive = true,
                CreatedAt = now
            }
        };

        db.Coupons.AddRange(coupons);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Đã seed {Count} mã giảm giá mẫu vào bảng Coupons.", coupons.Count);
    }

    private static async Task SeedEventsAndSeatsAsync(TicketDbContext db, ILogger logger, CancellationToken ct)
    {
        if (await db.Events.AnyAsync(ct))
            return;

        var now = DateTime.UtcNow;

        var seedSpecs = new[]
        {
            new
            {
                Name = "Đêm Nhạc Acoustic: Những Mùa Mưa Đi Qua",
                Description = "Không gian âm nhạc mộc mạc đầy lắng đọng giữa lòng Thủ đô, quy tụ những giọng ca trữ tình và ban nhạc sống đẳng cấp tại thánh đường nghệ thuật Nhà hát Lớn.",
                Venue = "Nhà hát Lớn Hà Nội, 1 Tràng Tiền, Hoàn Kiếm",
                Category = "Âm nhạc",
                ImageUrl = "/images/cover-acoustic.svg",
                EventDate = new DateTimeOffset(2027, 1, 16, 20, 0, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("VIP", 1_200_000m, 8),
                    new("Hạng A", 750_000m, 12),
                    new("Phổ thông", 450_000m, 16)
                },
                MarkAllSold = false,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VIP-2", "VIP-3", "A-4", "PT-5" }
            },
            new
            {
                Name = "Live Concert: Thanh Âm Đại Ngàn 2026",
                Description = "Siêu đêm nhạc giao hòa giữa âm hưởng núi rừng Tây Nguyên và dàn nhạc đương đại, hệ thống ánh sáng sân khấu 360 độ hoành tráng bậc nhất dịp cuối năm.",
                Venue = "Cung Văn hóa Hữu nghị Việt Xô, 91 Trần Hưng Đạo, Hà Nội",
                Category = "Âm nhạc",
                ImageUrl = "/images/cover-concert.svg",
                EventDate = new DateTimeOffset(2026, 12, 30, 20, 0, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("VIP", 1_800_000m, 12),
                    new("Tiêu chuẩn", 900_000m, 20)
                },
                MarkAllSold = false,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VIP-1", "VIP-4", "TC-3", "TC-6" }
            },
            new
            {
                Name = "Hài Kịch: Chuyện Nhà Phố Cổ",
                Description = "Vở hài kịch duyên dáng tái hiện nhịp sống 36 phố phường với những tình huống dở khóc dở cười, mang đến tiếng cười sảng khoái và thông điệp gia đình ấm áp.",
                Venue = "Nhà hát Tuổi Trẻ, 11 Ngô Thì Nhậm, Hai Bà Trưng, Hà Nội",
                Category = "Sân khấu",
                ImageUrl = "/images/cover-theater.svg",
                EventDate = new DateTimeOffset(2027, 1, 9, 20, 0, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("Hàng đầu", 550_000m, 10),
                    new("Phổ thông", 300_000m, 20)
                },
                MarkAllSold = false,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "HD-5", "PT-8" }
            },
            new
            {
                Name = "Lễ Hội Âm Nhạc Mùa Đông: Winter Vibes",
                Description = "Đại tiệc âm nhạc ngoài trời quy tụ dàn nghệ sĩ trẻ đình đám, khu ẩm thực mùa đông và trải nghiệm ánh sáng tương tác bên bờ sông Sài Gòn.",
                Venue = "Công viên Sáng tạo, TP. Thủ Đức, TP.HCM",
                Category = "Âm nhạc",
                ImageUrl = "/images/cover-festival.svg",
                EventDate = new DateTimeOffset(2027, 1, 23, 17, 30, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("SVIP", 1_500_000m, 12),
                    new("GA", 650_000m, 24)
                },
                MarkAllSold = false,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SVIP-1", "SVIP-2", "GA-1", "GA-2", "GA-7" }
            },
            new
            {
                Name = "Triển Lãm Nghệ Thuật Ánh Sáng: Sắc Màu Phương Đông",
                Description = "Hành trình thị giác đa giác quan kết hợp trình chiếu 3D Mapping và nghệ thuật sắp đặt ánh sáng đương đại tôn vinh văn hóa Á Đông.",
                Venue = "Trung tâm Nghệ thuật Đương đại VCCA, 72A Nguyễn Trãi, Hà Nội",
                Category = "Triển lãm",
                ImageUrl = "/images/cover-exhibition.svg",
                EventDate = new DateTimeOffset(2027, 1, 3, 9, 0, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("Vé người lớn", 250_000m, 16),
                    new("Sinh viên", 150_000m, 12)
                },
                MarkAllSold = false,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "NL-1", "SV-1" }
            },
            new
            {
                Name = "Giải Chạy Marathon: Bước Chân Di Sản",
                Description = "Cung đường chạy di sản vòng quanh Hồ Hoàn Kiếm và phố cổ Hà Nội vào sáng sớm, nơi hàng nghìn vận động viên cùng chinh phục giới hạn bản thân.",
                Venue = "Khu vực Hồ Hoàn Kiếm, Hoàn Kiếm, Hà Nội",
                Category = "Thể thao",
                ImageUrl = "/images/cover-marathon.svg",
                EventDate = new DateTimeOffset(2027, 2, 7, 5, 30, 0, TimeSpan.FromHours(7)).UtcDateTime,
                Tiers = new List<TicketTierInput>
                {
                    new("BIB Tiêu chuẩn", 450_000m, 24)
                },
                MarkAllSold = true,
                PreSold = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            }
        };

        foreach (var spec in seedSpecs)
        {
            var seats = SeatMapGenerator.GenerateSeats(spec.Tiers, spec.MarkAllSold, spec.PreSold);
            var total = seats.Count;
            var available = seats.Count(s => s.Status == SeatStatus.Available);
            var minPrice = seats.Count > 0 ? seats.Min(s => s.Price) : 0m;

            var ev = new EventItem
            {
                Name = spec.Name,
                Description = spec.Description,
                Venue = spec.Venue,
                Category = spec.Category,
                ImageUrl = spec.ImageUrl,
                MinPrice = minPrice,
                EventDate = spec.EventDate,
                TotalTickets = total,
                AvailableTickets = available,
                CreatedAt = now,
                Seats = seats
            };

            db.Events.Add(ev);
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Đã seed {Count} sự kiện tiếng Việt kèm sơ đồ ghế thực tế.", seedSpecs.Length);
    }

    private static async Task EnsureSchemaUpgradedAsync(TicketDbContext db, CancellationToken ct)
    {
        const string sql = """
            ALTER TABLE "Events" ADD COLUMN IF NOT EXISTS "Category" character varying(60) NOT NULL DEFAULT 'Âm nhạc';
            ALTER TABLE "Events" ADD COLUMN IF NOT EXISTS "ImageUrl" character varying(500) NOT NULL DEFAULT '/images/cover-acoustic.svg';
            ALTER TABLE "Events" ADD COLUMN IF NOT EXISTS "MinPrice" numeric(18,0) NOT NULL DEFAULT 0;

            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "UserAccountId" integer NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "CustomerName" character varying(150) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "CustomerEmail" character varying(200) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "SeatCodes" character varying(1000) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "SeatIdsJson" character varying(2000) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "UnitPrice" numeric(18,0) NOT NULL DEFAULT 0;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "SubtotalAmount" numeric(18,0) NOT NULL DEFAULT 0;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "DiscountAmount" numeric(18,0) NOT NULL DEFAULT 0;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "TotalAmount" numeric(18,0) NOT NULL DEFAULT 0;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "CouponCode" character varying(50) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "PaymentMethod" character varying(40) NULL;
            ALTER TABLE "Bookings" ADD COLUMN IF NOT EXISTS "PaymentStatus" character varying(20) NOT NULL DEFAULT 'Unpaid';

            CREATE TABLE IF NOT EXISTS "EventSeats" (
                "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                "EventId" integer NOT NULL REFERENCES "Events"("Id") ON DELETE CASCADE,
                "SeatCode" character varying(30) NOT NULL,
                "RowLabel" character varying(20) NOT NULL,
                "Zone" character varying(60) NOT NULL,
                "Price" numeric(18,0) NOT NULL CHECK ("Price" >= 0),
                "Status" character varying(20) NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_EventSeats_EventId_SeatCode" ON "EventSeats" ("EventId", "SeatCode");
            CREATE INDEX IF NOT EXISTS "IX_EventSeats_EventId_Status" ON "EventSeats" ("EventId", "Status");

            CREATE TABLE IF NOT EXISTS "Users" (
                "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                "Email" character varying(200) NOT NULL,
                "FullName" character varying(150) NOT NULL,
                "AvatarUrl" character varying(500) NULL,
                "PasswordHash" character varying(300) NULL,
                "GoogleSubjectId" character varying(200) NULL,
                "Role" character varying(20) NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_Email" ON "Users" ("Email");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Users_GoogleSubjectId" ON "Users" ("GoogleSubjectId") WHERE "GoogleSubjectId" IS NOT NULL;

            CREATE TABLE IF NOT EXISTS "Coupons" (
                "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                "Code" character varying(50) NOT NULL,
                "Description" character varying(300) NOT NULL,
                "DiscountType" character varying(20) NOT NULL,
                "DiscountValue" numeric(18,0) NOT NULL CHECK ("DiscountValue" >= 0),
                "MinOrderAmount" numeric(18,0) NOT NULL CHECK ("MinOrderAmount" >= 0),
                "MaxDiscountAmount" numeric(18,0) NULL,
                "IsActive" boolean NOT NULL,
                "UsageCount" integer NOT NULL,
                "MaxUsage" integer NULL,
                "ExpiresAt" timestamp with time zone NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Coupons_Code" ON "Coupons" ("Code");
            """;

        await db.Database.ExecuteSqlRawAsync(sql, ct);
    }
}
