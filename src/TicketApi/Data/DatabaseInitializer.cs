using Contracts;
using Contracts.Data;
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

                if (!await dbContext.Events.AnyAsync(cancellationToken))
                {
                    var now = DateTime.UtcNow;
                    var seedEvents = new List<EventItem>
                    {
                        new()
                        {
                            Name = "Distributed Systems & Cloud Native Summit 2026",
                            Description = "Hội thảo kiến trúc hệ thống phân tán, RabbitMQ và PostgreSQL hiệu năng cao.",
                            Venue = "Trung tâm Hội nghị White Palace, TP.HCM",
                            EventDate = now.AddDays(14),
                            TotalTickets = 10,
                            AvailableTickets = 10,
                            CreatedAt = now
                        },
                        new()
                        {
                            Name = "Midnight Symphony Acoustic Concert",
                            Description = "Đêm nhạc giao hưởng kết hợp acoustic giới hạn số lượng ghế VIP.",
                            Venue = "Nhà hát Thành phố Hồ Chí Minh",
                            EventDate = now.AddDays(21),
                            TotalTickets = 5,
                            AvailableTickets = 5,
                            CreatedAt = now
                        },
                        new()
                        {
                            Name = "AI Systems Engineering Workshop (Hết vé)",
                            Description = "Workshop thực hành xây dựng hệ thống AI phân tán (dùng để test kịch bản hết vé).",
                            Venue = "Khu Công nghệ cao Quận 9, TP.HCM",
                            EventDate = now.AddDays(7),
                            TotalTickets = 20,
                            AvailableTickets = 0,
                            CreatedAt = now
                        }
                    };

                    dbContext.Events.AddRange(seedEvents);
                    await dbContext.SaveChangesAsync(cancellationToken);
                    logger.LogInformation("Đã seed sẵn {Count} sự kiện mẫu vào bảng Events.", seedEvents.Count);
                }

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
}

