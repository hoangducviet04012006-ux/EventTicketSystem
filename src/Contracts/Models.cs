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

public class EventItem
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Venue { get; set; } = string.Empty;
    public DateTime EventDate { get; set; }
    public int TotalTickets { get; set; }
    public int AvailableTickets { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Booking
{
    public Guid Id { get; set; }
    public int EventId { get; set; }
    public EventItem? Event { get; set; }
    public string UserId { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public BookingStatus Status { get; set; } = BookingStatus.Pending;
    public string? Note { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? CorrelationId { get; set; }
    public string? ProcessedByWorker { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
}

public record CreateBookingRequest(int EventId, string UserId, int Quantity);

public record BookingRequestedMessage(
    Guid BookingId,
    int EventId,
    string UserId,
    int Quantity,
    string? CorrelationId = null);

public record CreateBookingResponse(
    Guid BookingId,
    BookingStatus Status,
    string Message,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    bool IsDuplicate = false);

public record CreateEventRequest(
    string Name,
    string? Description,
    string? Venue,
    string? Location,
    DateTime EventDate,
    int TotalTickets);

public record UpdateEventRequest(
    string? Name = null,
    string? Description = null,
    string? Venue = null,
    string? Location = null,
    DateTime? EventDate = null,
    int? TotalTickets = null,
    int? AvailableTickets = null,
    int? AddTickets = null);

public record EventDto(
    int Id,
    string Name,
    string Description,
    string Venue,
    DateTime EventDate,
    int TotalTickets,
    int AvailableTickets,
    DateTime CreatedAt);

public record BookingDto(
    Guid BookingId,
    int EventId,
    string EventName,
    string UserId,
    int Quantity,
    BookingStatus Status,
    string? Note,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    string? ProcessedByWorker = null);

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
