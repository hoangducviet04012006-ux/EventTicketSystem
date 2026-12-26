using System.Text.Json;
using System.Text.Json.Serialization;

namespace Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BookingStatus
{
    Pending = 0,
    Confirmed = 1,
    Rejected = 2
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SeatStatus
{
    Available = 0,
    Sold = 1
}

public class EventItem
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Venue { get; set; } = string.Empty;
    public string Category { get; set; } = "Âm nhạc";
    public string ImageUrl { get; set; } = "/images/cover-acoustic.svg";
    public decimal MinPrice { get; set; }
    public DateTime EventDate { get; set; }
    public int TotalTickets { get; set; }
    public int AvailableTickets { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<EventSeat> Seats { get; set; } = new List<EventSeat>();
}

public class EventSeat
{
    public int Id { get; set; }
    public int EventId { get; set; }
    public EventItem? Event { get; set; }
    public string SeatCode { get; set; } = string.Empty;
    public string RowLabel { get; set; } = string.Empty;
    public string Zone { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public SeatStatus Status { get; set; } = SeatStatus.Available;
}

public class UserAccount
{
    public int Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? PasswordHash { get; set; }
    public string? GoogleSubjectId { get; set; }
    public string Role { get; set; } = "Customer";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Coupon
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DiscountType { get; set; } = "Percent"; // "Percent" | "Fixed"
    public decimal DiscountValue { get; set; }
    public decimal MinOrderAmount { get; set; }
    public decimal? MaxDiscountAmount { get; set; }
    public bool IsActive { get; set; } = true;
    public int UsageCount { get; set; }
    public int? MaxUsage { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Booking
{
    public Guid Id { get; set; }
    public int EventId { get; set; }
    public EventItem? Event { get; set; }
    public string UserId { get; set; } = string.Empty;
    public int? UserAccountId { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerEmail { get; set; }
    public int Quantity { get; set; }
    public string? SeatCodes { get; set; }
    public string? SeatIdsJson { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal SubtotalAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public string? CouponCode { get; set; }
    public string? PaymentMethod { get; set; }
    public string PaymentStatus { get; set; } = "Unpaid";
    public BookingStatus Status { get; set; } = BookingStatus.Pending;
    public string? Note { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? CorrelationId { get; set; }
    public string? ProcessedByWorker { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public record TicketTierInput(string Zone, decimal Price, int Quantity);

public record TicketTierSummaryDto(string Zone, decimal Price, int TotalCount, int AvailableCount);

public record EventSeatDto(
    int Id,
    int EventId,
    string SeatCode,
    string RowLabel,
    string Zone,
    decimal Price,
    SeatStatus Status);

public record EventSeatsResponse(
    int EventId,
    string EventName,
    string Venue,
    DateTime EventDate,
    int TotalTickets,
    int AvailableTickets,
    List<TicketTierSummaryDto> Tiers,
    List<EventSeatDto> Seats);

public record CreateBookingRequest(
    int EventId,
    string? UserId = null,
    int Quantity = 0,
    List<int>? SeatIds = null,
    List<string>? SeatCodes = null,
    string? CouponCode = null,
    string? PaymentMethod = null,
    string? CustomerName = null,
    string? CustomerEmail = null);

public record BookingRequestedMessage(
    Guid BookingId,
    int EventId,
    string UserId,
    int Quantity,
    string? CorrelationId = null,
    List<int>? SeatIds = null,
    string? CouponCode = null);

public record BookingStatusChangedMessage(
    Guid BookingId,
    int EventId,
    string UserId,
    BookingStatus Status,
    string? Note,
    string? SeatCodes,
    decimal TotalAmount,
    string? PaymentMethod,
    string PaymentStatus,
    string? ProcessedByWorker,
    DateTime UpdatedAt,
    int EventAvailableTickets,
    string? CorrelationId = null);

public record CreateBookingResponse(
    Guid BookingId,
    BookingStatus Status,
    string Message,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    bool IsDuplicate = false,
    string? SeatCodes = null,
    decimal SubtotalAmount = 0,
    decimal DiscountAmount = 0,
    decimal TotalAmount = 0);

public record CreateEventRequest(
    string Name,
    string? Description,
    string? Venue,
    string? Location,
    DateTime EventDate,
    int TotalTickets = 0,
    string? Category = null,
    string? ImageUrl = null,
    decimal? DefaultPrice = null,
    List<TicketTierInput>? Tiers = null);

public record UpdateEventRequest(
    string? Name = null,
    string? Description = null,
    string? Venue = null,
    string? Location = null,
    DateTime? EventDate = null,
    int? TotalTickets = null,
    int? AvailableTickets = null,
    int? AddTickets = null,
    string? Category = null,
    string? ImageUrl = null,
    decimal? DefaultPrice = null,
    List<TicketTierInput>? Tiers = null);

public record EventDto(
    int Id,
    string Name,
    string Description,
    string Venue,
    string Category,
    string ImageUrl,
    decimal MinPrice,
    DateTime EventDate,
    int TotalTickets,
    int AvailableTickets,
    DateTime CreatedAt,
    List<TicketTierSummaryDto>? Tiers = null);

public record BookingDto(
    Guid BookingId,
    int EventId,
    string EventName,
    string EventVenue,
    DateTime EventDate,
    string UserId,
    string? CustomerName,
    string? CustomerEmail,
    int Quantity,
    string? SeatCodes,
    decimal UnitPrice,
    decimal SubtotalAmount,
    decimal DiscountAmount,
    decimal TotalAmount,
    string? CouponCode,
    string? PaymentMethod,
    string PaymentStatus,
    BookingStatus Status,
    string? Note,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    string? ProcessedByWorker = null);

public record RegisterRequest(string Email, string Password, string FullName);

public record LoginRequest(string Email, string Password);

public record GoogleAuthRequest(
    string? IdToken = null,
    string? Email = null,
    string? FullName = null,
    string? AvatarUrl = null);

public record UserDto(
    int Id,
    string Email,
    string FullName,
    string? AvatarUrl,
    string Role);

public record AuthResponse(string Token, UserDto User);

public record ValidateCouponRequest(string Code, decimal SubtotalAmount);

public record ValidateCouponResponse(
    bool Valid,
    string Code,
    string Message,
    decimal DiscountAmount,
    decimal FinalAmount,
    string? Description = null);

public record CouponDto(
    int Id,
    string Code,
    string Description,
    string DiscountType,
    decimal DiscountValue,
    decimal MinOrderAmount,
    decimal? MaxDiscountAmount,
    bool IsActive,
    int UsageCount,
    int? MaxUsage,
    DateTime? ExpiresAt,
    DateTime CreatedAt);

public record CreateCouponRequest(
    string Code,
    string Description,
    string DiscountType,
    decimal DiscountValue,
    decimal MinOrderAmount = 0,
    decimal? MaxDiscountAmount = null,
    int? MaxUsage = null,
    DateTime? ExpiresAt = null);

public record HealthCheckDetails(
    bool DatabaseConnected,
    bool RabbitmqConnected,
    string QueueName,
    string DeadLetterQueue,
    string? Error = null);

public record HealthCheckResponse(
    string Status,
    string Database,
    string Rabbitmq,
    DateTime Timestamp,
    HealthCheckDetails? Details = null);

public class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = string.Empty;
    public int Port { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string QueueName { get; set; } = string.Empty;
    public string DeadLetterExchange { get; set; } = string.Empty;
    public string DeadLetterQueue { get; set; } = string.Empty;
    public string StatusExchange { get; set; } = "booking-status-exchange";
    public int MaxRetryCount { get; set; } = -1;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(HostName))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:HostName' chưa được thiết lập.");
        if (Port is <= 0 or > 65535)
            throw new InvalidOperationException("Cấu hình 'RabbitMq:Port' không hợp lệ.");
        if (string.IsNullOrWhiteSpace(UserName))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:UserName' chưa được thiết lập.");
        if (string.IsNullOrWhiteSpace(Password))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:Password' chưa được thiết lập.");
        if (string.IsNullOrWhiteSpace(QueueName))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:QueueName' chưa được thiết lập.");
        if (string.IsNullOrWhiteSpace(DeadLetterExchange))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:DeadLetterExchange' chưa được thiết lập.");
        if (string.IsNullOrWhiteSpace(DeadLetterQueue))
            throw new InvalidOperationException("Cấu hình 'RabbitMq:DeadLetterQueue' chưa được thiết lập.");
        if (string.IsNullOrWhiteSpace(StatusExchange))
            StatusExchange = "booking-status-exchange";
        if (MaxRetryCount < 0)
            throw new InvalidOperationException("Cấu hình 'RabbitMq:MaxRetryCount' phải >= 0.");
    }
}

public class WorkerOptions
{
    public const string SectionName = "Worker";

    public string? InstanceName { get; set; }

    public string ResolveWorkerId()
    {
        var raw = string.IsNullOrWhiteSpace(InstanceName)
            ? $"{Environment.MachineName}-PID{Environment.ProcessId}"
            : $"{InstanceName.Trim()}@{Environment.MachineName}";

        return raw.Length <= 150 ? raw : raw[..150];
    }
}

public static class MessagingJsonOptions
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web);
}
