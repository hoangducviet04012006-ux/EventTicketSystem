using System.Globalization;
using System.Text;
using System.Text.Json;
using Contracts;
using Contracts.Data;
using Contracts.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace BookingWorker;

public class Worker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RabbitMqOptions _options;
    private readonly string _workerId;
    private readonly ILogger<Worker> _logger;

    public Worker(
        IServiceScopeFactory scopeFactory,
        IOptions<RabbitMqOptions> options,
        IOptions<WorkerOptions> workerOptions,
        ILogger<Worker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _options.Validate();
        _workerId = workerOptions.Value.ResolveWorkerId();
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

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;
            var disconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                _logger.LogInformation(
                    "Đang kết nối tới RabbitMQ tại {HostName}:{Port}...",
                    _options.HostName,
                    _options.Port);

                connection = await factory.CreateConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                connection.ConnectionShutdownAsync += (_, args) =>
                {
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("Kết nối RabbitMQ bị ngắt ({ReplyText}). Sẽ tự kết nối lại...", args.ReplyText);
                        disconnectedTcs.TrySetResult();
                    }
                    return Task.CompletedTask;
                };

                channel.ChannelShutdownAsync += (_, args) =>
                {
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("Channel RabbitMQ bị đóng ({ReplyText}). Sẽ tự kết nối lại...", args.ReplyText);
                        disconnectedTcs.TrySetResult();
                    }
                    return Task.CompletedTask;
                };

                await RabbitMqTopology.DeclareBookingQueuesAsync(channel, _options, stoppingToken);

                await channel.BasicQosAsync(
                    prefetchSize: 0,
                    prefetchCount: 1,
                    global: false,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "Kết nối RabbitMQ thành công. BookingWorker [{WorkerId}] đang lắng nghe queue '{QueueName}' (DLQ='{DeadLetterQueue}', MaxRetryCount={MaxRetryCount})...",
                    _workerId,
                    _options.QueueName,
                    _options.DeadLetterQueue,
                    _options.MaxRetryCount);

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

                using var cancelReg = stoppingToken.Register(() => disconnectedTcs.TrySetResult());
                await disconnectedTcs.Task;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("BookingWorker đang dừng...");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Chưa thể kết nối hoặc bị mất kết nối RabbitMQ tại {HostName}:{Port}. Thử lại sau 3 giây...",
                    _options.HostName,
                    _options.Port);
            }
            finally
            {
                await DisposeQuietlyAsync(channel);
                await DisposeQuietlyAsync(connection);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private async Task ProcessMessageAsync(
        IChannel channel,
        BasicDeliverEventArgs ea,
        CancellationToken stoppingToken)
    {
        var correlationId = ExtractCorrelationId(ea.BasicProperties);
        using var initialScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId ?? "none",
            ["DeliveryTag"] = ea.DeliveryTag
        });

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
                "Lỗi không thể phục hồi: Message DeliveryTag={DeliveryTag} có JSON không hợp lệ. Gửi BasicNack(requeue: false) để chuyển sang DLQ '{DeadLetterQueue}'. Payload={Payload}",
                ea.DeliveryTag,
                _options.DeadLetterQueue,
                rawPayload);
            await SafeNackAsync(channel, ea.DeliveryTag, requeue: false);
            return;
        }

        if (message is null
            || message.BookingId == Guid.Empty
            || message.EventId <= 0
            || string.IsNullOrWhiteSpace(message.UserId))
        {
            _logger.LogError(
                "Lỗi không thể phục hồi: Payload không hợp lệ (DeliveryTag={DeliveryTag}). Gửi BasicNack(requeue: false) để chuyển sang DLQ '{DeadLetterQueue}'. Payload={Payload}",
                ea.DeliveryTag,
                _options.DeadLetterQueue,
                rawPayload);
            await SafeNackAsync(channel, ea.DeliveryTag, requeue: false);
            return;
        }

        var effectiveCorrelationId = !string.IsNullOrWhiteSpace(correlationId)
            ? correlationId
            : message.CorrelationId;

        using var messageScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = effectiveCorrelationId ?? "none",
            ["BookingId"] = message.BookingId,
            ["WorkerId"] = _workerId
        });

        var retryCount = GetRetryCount(ea.BasicProperties);
        _logger.LogInformation(
            "Worker [{WorkerId}] nhận message xử lý đặt vé: DeliveryTag={DeliveryTag}, BookingId={BookingId}, EventId={EventId}, UserId={UserId}, Quantity={Quantity}, CorrelationId={CorrelationId}, RetryCount={RetryCount}",
            _workerId,
            ea.DeliveryTag,
            message.BookingId,
            message.EventId,
            message.UserId,
            message.Quantity,
            effectiveCorrelationId,
            retryCount);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<TicketDbContext>();

            await using var transaction = await dbContext.Database.BeginTransactionAsync(stoppingToken);

            var bookings = await dbContext.Bookings
                .FromSqlInterpolated(
                    $"""
                    SELECT "Id", "EventId", "UserId", "Quantity", "Status", "Note", "IdempotencyKey", "CorrelationId", "ProcessedByWorker", "CreatedAt", "UpdatedAt"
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
                await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
                return;
            }

            if (booking.Status != BookingStatus.Pending)
            {
                _logger.LogInformation(
                    "BookingId={BookingId} đang ở trạng thái {Status} (không phải Pending). Bỏ qua xử lý lặp (idempotent) và BasicAck.",
                    message.BookingId,
                    booking.Status);
                await transaction.RollbackAsync(stoppingToken);
                await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
                return;
            }

            if (string.IsNullOrWhiteSpace(booking.CorrelationId) && !string.IsNullOrWhiteSpace(effectiveCorrelationId))
            {
                booking.CorrelationId = effectiveCorrelationId;
            }

            booking.ProcessedByWorker = _workerId;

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
                "Worker [{WorkerId}] đã commit transaction và BasicAck cho BookingId={BookingId} (Status={Status}, CorrelationId={CorrelationId}).",
                _workerId,
                message.BookingId,
                booking.Status,
                effectiveCorrelationId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Worker đang dừng khi xử lý BookingId={BookingId}. Message sẽ được RabbitMQ requeue.",
                message.BookingId);
        }
        catch (Exception ex)
        {
            await HandleTransientFailureAsync(channel, ea, message, effectiveCorrelationId, retryCount, ex, stoppingToken);
        }
    }

    private async Task HandleTransientFailureAsync(
        IChannel channel,
        BasicDeliverEventArgs ea,
        BookingRequestedMessage message,
        string? correlationId,
        int retryCount,
        Exception ex,
        CancellationToken stoppingToken)
    {
        if (retryCount < _options.MaxRetryCount)
        {
            var nextRetry = retryCount + 1;
            var delay = TimeSpan.FromSeconds(nextRetry);

            _logger.LogWarning(
                ex,
                "Lỗi tạm thời khi xử lý BookingId={BookingId} (CorrelationId={CorrelationId}). Thử lại lần {NextRetry}/{MaxRetryCount} sau {DelaySeconds}s...",
                message.BookingId,
                correlationId,
                nextRetry,
                _options.MaxRetryCount,
                delay.TotalSeconds);

            try
            {
                await Task.Delay(delay, stoppingToken);

                var headers = new Dictionary<string, object?>();
                if (ea.BasicProperties?.Headers is not null)
                {
                    foreach (var kv in ea.BasicProperties.Headers)
                    {
                        headers[kv.Key] = kv.Value;
                    }
                }

                headers[RabbitMqTopology.RetryCountHeader] = nextRetry;
                headers[RabbitMqTopology.LastErrorHeader] = Truncate($"{ex.GetType().Name}: {ex.Message}", 200);
                if (!string.IsNullOrWhiteSpace(correlationId))
                {
                    headers[RabbitMqTopology.CorrelationIdHeader] = correlationId;
                }

                var retryProperties = new BasicProperties
                {
                    DeliveryMode = DeliveryModes.Persistent,
                    ContentType = ea.BasicProperties?.ContentType ?? "application/json",
                    MessageId = ea.BasicProperties?.MessageId ?? message.BookingId.ToString(),
                    CorrelationId = correlationId,
                    Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                    Headers = headers
                };

                await channel.BasicPublishAsync(
                    exchange: string.Empty,
                    routingKey: _options.QueueName,
                    mandatory: false,
                    basicProperties: retryProperties,
                    body: ea.Body,
                    cancellationToken: stoppingToken);

                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "Đã publish lại BookingId={BookingId} với x-retry-count={NextRetry} và BasicAck message cũ.",
                    message.BookingId,
                    nextRetry);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Worker đang dừng trong lúc chờ retry BookingId={BookingId}. Message sẽ được requeue khi kết nối đóng.",
                    message.BookingId);
                return;
            }
            catch (Exception retryEx)
            {
                _logger.LogError(
                    retryEx,
                    "Không thể publish lại message retry cho BookingId={BookingId}. Thực hiện BasicNack(requeue: true).",
                    message.BookingId);
                await SafeNackAsync(channel, ea.DeliveryTag, requeue: true);
                return;
            }
        }

        _logger.LogCritical(
            ex,
            "CẢNH BÁO NGHIÊM TRỌNG: BookingId={BookingId} (CorrelationId={CorrelationId}) đã vượt quá MaxRetryCount={MaxRetryCount} (RetryCount={RetryCount}). Gửi BasicNack(requeue: false) để đẩy vào DLQ '{DeadLetterQueue}'.",
            message.BookingId,
            correlationId,
            _options.MaxRetryCount,
            retryCount,
            _options.DeadLetterQueue);

        await SafeNackAsync(channel, ea.DeliveryTag, requeue: false);
    }

    private static string? ExtractCorrelationId(IReadOnlyBasicProperties? properties)
    {
        if (properties is null)
            return null;

        if (!string.IsNullOrWhiteSpace(properties.CorrelationId))
            return properties.CorrelationId.Trim();

        if (properties.Headers is null)
            return null;

        foreach (var key in new[] { RabbitMqTopology.CorrelationIdHeader, "x-correlation-id" })
        {
            if (properties.Headers.TryGetValue(key, out var raw) && raw is not null)
            {
                var decoded = DecodeHeaderValue(raw);
                if (!string.IsNullOrWhiteSpace(decoded))
                    return decoded.Trim();
            }
        }

        return null;
    }

    private static int GetRetryCount(IReadOnlyBasicProperties? properties)
    {
        if (properties?.Headers is null)
            return 0;

        if (!properties.Headers.TryGetValue(RabbitMqTopology.RetryCountHeader, out var raw) || raw is null)
            return 0;

        return raw switch
        {
            int i => Math.Max(0, i),
            long l => (int)Math.Clamp(l, 0, int.MaxValue),
            short s => Math.Max(0, (int)s),
            byte b => b,
            sbyte sb => Math.Max(0, (int)sb),
            uint ui => (int)Math.Min(ui, int.MaxValue),
            ulong ul => (int)Math.Min(ul, int.MaxValue),
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => Math.Max(0, parsed),
            string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => Math.Max(0, parsed),
            _ => 0
        };
    }

    private static string? DecodeHeaderValue(object raw) => raw switch
    {
        string s => s,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        ReadOnlyMemory<byte> mem => Encoding.UTF8.GetString(mem.Span),
        _ => raw.ToString()
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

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

    private async Task SafeNackAsync(IChannel channel, ulong deliveryTag, bool requeue)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: requeue, cancellationToken: CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể gửi BasicNack(requeue={Requeue}) cho DeliveryTag={DeliveryTag}.", requeue, deliveryTag);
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
