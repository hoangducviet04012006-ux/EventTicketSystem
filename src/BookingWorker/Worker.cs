using System.Text;
using System.Text.Json;
using Contracts;
using Contracts.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace BookingWorker;

public class Worker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RabbitMqOptions _options;
    private readonly ILogger<Worker> _logger;

    public Worker(
        IServiceScopeFactory scopeFactory,
        IOptions<RabbitMqOptions> options,
        ILogger<Worker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _options.Validate();
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password
        };

        IConnection? connection = null;
        IChannel? channel = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    _logger.LogInformation(
                        "Đang kết nối tới RabbitMQ tại {HostName}:{Port}...",
                        _options.HostName,
                        _options.Port);

                    connection = await factory.CreateConnectionAsync(stoppingToken);
                    channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                    await channel.QueueDeclareAsync(
                        queue: _options.QueueName,
                        durable: true,
                        exclusive: false,
                        autoDelete: false,
                        arguments: null,
                        cancellationToken: stoppingToken);

                    await channel.BasicQosAsync(
                        prefetchSize: 0,
                        prefetchCount: 1,
                        global: false,
                        cancellationToken: stoppingToken);

                    _logger.LogInformation(
                        "Kết nối RabbitMQ thành công. BookingWorker đang lắng nghe queue '{QueueName}' (manual ack)...",
                        _options.QueueName);
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Chưa thể kết nối RabbitMQ tại {HostName}:{Port}. Thử lại sau 3 giây...",
                        _options.HostName,
                        _options.Port);

                    await DisposeQuietlyAsync(channel);
                    await DisposeQuietlyAsync(connection);
                    channel = null;
                    connection = null;

                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                }
            }

            if (channel is null || stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, ea) =>
            {
                await ProcessMessageAsync(channel, ea, stoppingToken);
            };

            await channel.BasicConsumeAsync(
                queue: _options.QueueName,
                autoAck: false,
                consumer: consumer,
                cancellationToken: stoppingToken);

            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("BookingWorker đang dừng...");
            }
        }
        finally
        {
            await DisposeQuietlyAsync(channel);
            await DisposeQuietlyAsync(connection);
        }
    }

    private async Task ProcessMessageAsync(
        IChannel channel,
        BasicDeliverEventArgs ea,
        CancellationToken stoppingToken)
    {
        var rawPayload = Encoding.UTF8.GetString(ea.Body.Span);
        BookingRequestedMessage? message;

        try
        {
            message = JsonSerializer.Deserialize<BookingRequestedMessage>(rawPayload, MessagingJsonOptions.Default);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogError(
                jsonEx,
                "Message DeliveryTag={DeliveryTag} có JSON không hợp lệ, bỏ qua và BasicAck. Payload={Payload}",
                ea.DeliveryTag,
                rawPayload);
            await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
            return;
        }

        if (message is null || message.BookingId == Guid.Empty)
        {
            _logger.LogWarning(
                "Message DeliveryTag={DeliveryTag} không hợp lệ hoặc thiếu BookingId, bỏ qua và BasicAck.",
                ea.DeliveryTag);
            await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
            return;
        }

        _logger.LogInformation(
            "Nhận message xử lý đặt vé: DeliveryTag={DeliveryTag}, BookingId={BookingId}, EventId={EventId}, UserId={UserId}, Quantity={Quantity}",
            ea.DeliveryTag,
            message.BookingId,
            message.EventId,
            message.UserId,
            message.Quantity);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<TicketDbContext>();

            await using var transaction = await dbContext.Database.BeginTransactionAsync(stoppingToken);

            var bookings = await dbContext.Bookings
                .FromSqlInterpolated(
                    $"""
                    SELECT "Id", "EventId", "UserId", "Quantity", "Status", "Note", "CreatedAt", "UpdatedAt"
                    FROM "Bookings"
                    WHERE "Id" = {message.BookingId}
                    FOR UPDATE
                    """)
                .ToListAsync(stoppingToken);
            var booking = bookings.FirstOrDefault();

            if (booking is null)
            {
                _logger.LogWarning(
                    "Không tìm thấy BookingId={BookingId} trong PostgreSQL. Bỏ qua và BasicAck.",
                    message.BookingId);
                await transaction.RollbackAsync(stoppingToken);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            if (booking.Status != BookingStatus.Pending)
            {
                _logger.LogInformation(
                    "BookingId={BookingId} đang ở trạng thái {Status} (không phải Pending). Bỏ qua xử lý lặp (idempotent) và BasicAck.",
                    message.BookingId,
                    booking.Status);
                await transaction.RollbackAsync(stoppingToken);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            if (message.Quantity <= 0)
            {
                booking.Status = BookingStatus.Rejected;
                booking.Note = "Số lượng vé không hợp lệ";
                booking.UpdatedAt = DateTime.UtcNow;

                _logger.LogWarning(
                    "BookingId={BookingId} có Quantity={Quantity} không hợp lệ -> Rejected.",
                    message.BookingId,
                    message.Quantity);
            }
            else
            {
                var affectedRows = await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "Events"
                    SET "AvailableTickets" = "AvailableTickets" - {message.Quantity}
                    WHERE "Id" = {message.EventId} AND "AvailableTickets" >= {message.Quantity}
                    """,
                    stoppingToken);

                if (affectedRows == 1)
                {
                    booking.Status = BookingStatus.Confirmed;
                    booking.Note = "Đặt vé thành công";
                    booking.UpdatedAt = DateTime.UtcNow;

                    _logger.LogInformation(
                        "Trừ vé thành công: BookingId={BookingId}, EventId={EventId}, Quantity={Quantity} -> Confirmed.",
                        message.BookingId,
                        message.EventId,
                        message.Quantity);
                }
                else
                {
                    booking.Status = BookingStatus.Rejected;
                    booking.Note = "Không đủ số lượng vé";
                    booking.UpdatedAt = DateTime.UtcNow;

                    _logger.LogWarning(
                        "Hết vé hoặc không đủ vé: BookingId={BookingId}, EventId={EventId}, Quantity={Quantity} -> Rejected.",
                        message.BookingId,
                        message.EventId,
                        message.Quantity);
                }
            }

            await dbContext.SaveChangesAsync(stoppingToken);
            await transaction.CommitAsync(stoppingToken);

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);

            _logger.LogInformation(
                "Đã commit transaction và BasicAck cho BookingId={BookingId} (Status={Status}).",
                message.BookingId,
                booking.Status);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Worker đang dừng khi xử lý BookingId={BookingId}. Message sẽ được RabbitMQ requeue.",
                message.BookingId);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Lỗi khi xử lý BookingId={BookingId} (DeliveryTag={DeliveryTag}). Thực hiện BasicNack với requeue=true.",
                message.BookingId,
                ea.DeliveryTag);
            await SafeNackRequeueAsync(channel, ea.DeliveryTag);
        }
    }

    private async Task SafeAckAsync(IChannel channel, ulong deliveryTag, CancellationToken cancellationToken)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken: cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể gửi BasicAck cho DeliveryTag={DeliveryTag}.", deliveryTag);
        }
    }

    private async Task SafeNackRequeueAsync(IChannel channel, ulong deliveryTag)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: true, cancellationToken: CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể gửi BasicNack cho DeliveryTag={DeliveryTag}.", deliveryTag);
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable? resource)
    {
        if (resource is null)
            return;

        try
        {
            await resource.DisposeAsync();
        }
        catch
        {
            // Ignore disposal errors during shutdown or reconnect retry.
        }
    }
}
