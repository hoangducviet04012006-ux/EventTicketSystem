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
                    "Kết nối RabbitMQ thành công. BookingWorker [{WorkerId}] đang lắng nghe queue '{QueueName}' (StatusExchange='{StatusExchange}', DLQ='{DeadLetterQueue}', MaxRetryCount={MaxRetryCount})...",
                    _workerId,
                    _options.QueueName,
                    _options.StatusExchange,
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
                "Lỗi không thể phục hồi: Message DeliveryTag={DeliveryTag} có JSON không hợp lệ. Gửi BasicNack(requeue: false) để chuyển sang DLQ '{DeadLetterQueue}'.",
                ea.DeliveryTag,
                _options.DeadLetterQueue);
            await SafeNackAsync(channel, ea.DeliveryTag, requeue: false);
            return;
        }

        if (message is null
            || message.BookingId == Guid.Empty
            || message.EventId <= 0
            || string.IsNullOrWhiteSpace(message.UserId))
        {
            _logger.LogError(
                "Lỗi không thể phục hồi: Payload không hợp lệ (DeliveryTag={DeliveryTag}). Gửi BasicNack(requeue: false) để chuyển sang DLQ '{DeadLetterQueue}'.",
                ea.DeliveryTag,
                _options.DeadLetterQueue);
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

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<TicketDbContext>();

            await using var transaction = await dbContext.Database.BeginTransactionAsync(stoppingToken);

            var bookings = await dbContext.Bookings
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM "Bookings"
                    WHERE "Id" = {message.BookingId}
                    FOR UPDATE
                    """)
                .ToListAsync(stoppingToken);
            var booking = bookings.FirstOrDefault();

            if (booking is null)
            {
                _logger.LogWarning("Không tìm thấy BookingId={BookingId} trong PostgreSQL. Bỏ qua và BasicAck.", message.BookingId);
                await transaction.RollbackAsync(stoppingToken);
                await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
                return;
            }

            if (booking.Status != BookingStatus.Pending)
            {
                _logger.LogInformation("BookingId={BookingId} đã ở trạng thái {Status}. Bỏ qua idempotent và BasicAck.", message.BookingId, booking.Status);
                await transaction.RollbackAsync(stoppingToken);
                await SafeAckAsync(channel, ea.DeliveryTag, stoppingToken);
                return;
            }

            if (string.IsNullOrWhiteSpace(booking.CorrelationId) && !string.IsNullOrWhiteSpace(effectiveCorrelationId))
                booking.CorrelationId = effectiveCorrelationId;

            booking.ProcessedByWorker = _workerId;

            var lockedEvents = await dbContext.Events
                .FromSqlInterpolated(
                    $"""
                    SELECT *
                    FROM "Events"
                    WHERE "Id" = {message.EventId}
                    FOR UPDATE
                    """)
                .ToListAsync(stoppingToken);
            var lockedEvent = lockedEvents.FirstOrDefault();

            var requestedSeatIds = ResolveSeatIds(message, booking);

            if (lockedEvent is null)
            {
                booking.Status = BookingStatus.Rejected;
                booking.PaymentStatus = "Unpaid";
                booking.Note = "Sự kiện không còn tồn tại trên hệ thống.";
                booking.UpdatedAt = DateTime.UtcNow;
            }
            else if (requestedSeatIds.Count > 0)
            {
                var seatIdArray = requestedSeatIds.ToArray();
                var lockedSeats = await dbContext.EventSeats
                    .FromSqlInterpolated(
                        $"""
                        SELECT *
                        FROM "EventSeats"
                        WHERE "EventId" = {message.EventId} AND "Id" = ANY({seatIdArray})
                        ORDER BY "Id"
                        FOR UPDATE
                        """)
                    .ToListAsync(stoppingToken);

                var allSeatsFound = lockedSeats.Count == requestedSeatIds.Count;
                var allSeatsAvailable = allSeatsFound && lockedSeats.All(s => s.Status == SeatStatus.Available);

                if (allSeatsAvailable && lockedEvent.AvailableTickets >= lockedSeats.Count)
                {
                    foreach (var seat in lockedSeats)
                    {
                        seat.Status = SeatStatus.Sold;
                    }

                    lockedEvent.AvailableTickets -= lockedSeats.Count;

                    if (!string.IsNullOrWhiteSpace(booking.CouponCode))
                    {
                        await dbContext.Database.ExecuteSqlInterpolatedAsync(
                            $"""
                            UPDATE "Coupons"
                            SET "UsageCount" = "UsageCount" + 1
                            WHERE "Code" = {booking.CouponCode}
                            """,
                            stoppingToken);
                    }

                    booking.Status = BookingStatus.Confirmed;
                    booking.PaymentStatus = "Paid";
                    booking.SeatCodes = string.Join(", ", lockedSeats.Select(s => s.SeatCode));
                    booking.Note = "Đặt vé thành công";
                    booking.UpdatedAt = DateTime.UtcNow;

                    _logger.LogInformation(
                        "Xác nhận ghế thành công: BookingId={BookingId}, EventId={EventId}, Seats=[{Seats}] -> Confirmed.",
                        message.BookingId,
                        message.EventId,
                        booking.SeatCodes);
                }
                else
                {
                    booking.Status = BookingStatus.Rejected;
                    booking.PaymentStatus = "Unpaid";
                    booking.Note = "Một hoặc nhiều ghế bạn chọn vừa có người đặt trước. Vui lòng chọn ghế khác.";
                    booking.UpdatedAt = DateTime.UtcNow;

                    _logger.LogWarning(
                        "Trùng ghế hoặc ghế đã bán: BookingId={BookingId}, EventId={EventId} -> Rejected.",
                        message.BookingId,
                        message.EventId);
                }
            }
            else if (message.Quantity <= 0)
            {
                booking.Status = BookingStatus.Rejected;
                booking.PaymentStatus = "Unpaid";
                booking.Note = "Số lượng vé không hợp lệ";
                booking.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                // Legacy / load-test mode (no specific seatIds supplied)
                var hasAnySeats = await dbContext.EventSeats
                    .AnyAsync(s => s.EventId == message.EventId, stoppingToken);

                if (hasAnySeats)
                {
                    var allocatedSeats = await dbContext.EventSeats
                        .FromSqlInterpolated(
                            $"""
                            SELECT *
                            FROM "EventSeats"
                            WHERE "EventId" = {message.EventId} AND "Status" = 'Available'
                            ORDER BY "Id"
                            LIMIT {message.Quantity}
                            FOR UPDATE
                            """)
                        .ToListAsync(stoppingToken);

                    if (allocatedSeats.Count == message.Quantity && lockedEvent.AvailableTickets >= message.Quantity)
                    {
                        foreach (var seat in allocatedSeats)
                            seat.Status = SeatStatus.Sold;

                        lockedEvent.AvailableTickets -= message.Quantity;
                        booking.SeatCodes = string.Join(", ", allocatedSeats.Select(s => s.SeatCode));
                        booking.SeatIdsJson = JsonSerializer.Serialize(allocatedSeats.Select(s => s.Id).ToList());
                        if (booking.SubtotalAmount <= 0)
                        {
                            booking.SubtotalAmount = allocatedSeats.Sum(s => s.Price);
                            booking.TotalAmount = Math.Max(0, booking.SubtotalAmount - booking.DiscountAmount);
                        }
                        booking.Status = BookingStatus.Confirmed;
                        booking.PaymentStatus = "Paid";
                        booking.Note = "Đặt vé thành công";
                        booking.UpdatedAt = DateTime.UtcNow;
                    }
                    else
                    {
                        booking.Status = BookingStatus.Rejected;
                        booking.PaymentStatus = "Unpaid";
                        booking.Note = "Không đủ số lượng vé";
                        booking.UpdatedAt = DateTime.UtcNow;
                    }
                }
                else if (lockedEvent.AvailableTickets >= message.Quantity)
                {
                    lockedEvent.AvailableTickets -= message.Quantity;
                    booking.Status = BookingStatus.Confirmed;
                    booking.PaymentStatus = "Paid";
                    booking.Note = "Đặt vé thành công";
                    booking.UpdatedAt = DateTime.UtcNow;
                }
                else
                {
                    booking.Status = BookingStatus.Rejected;
                    booking.PaymentStatus = "Unpaid";
                    booking.Note = "Không đủ số lượng vé";
                    booking.UpdatedAt = DateTime.UtcNow;
                }
            }

            await dbContext.SaveChangesAsync(stoppingToken);
            await transaction.CommitAsync(stoppingToken);

            await PublishStatusUpdateAsync(
                channel,
                new BookingStatusChangedMessage(
                    booking.Id,
                    booking.EventId,
                    booking.UserId,
                    booking.Status,
                    booking.Note,
                    booking.SeatCodes,
                    booking.TotalAmount,
                    booking.PaymentMethod,
                    booking.PaymentStatus,
                    booking.ProcessedByWorker,
                    booking.UpdatedAt ?? DateTime.UtcNow,
                    lockedEvent?.AvailableTickets ?? 0,
                    effectiveCorrelationId),
                stoppingToken);

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);

            _logger.LogInformation(
                "Worker [{WorkerId}] đã commit & phát sự kiện StatusExchange cho BookingId={BookingId} (Status={Status}, RetryCount={RetryCount}).",
                _workerId,
                message.BookingId,
                booking.Status,
                retryCount);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning("Worker đang dừng khi xử lý BookingId={BookingId}. Message sẽ được RabbitMQ requeue.", message.BookingId);
        }
        catch (Exception ex)
        {
            await HandleTransientFailureAsync(channel, ea, message, effectiveCorrelationId, retryCount, ex, stoppingToken);
        }
    }

    private static List<int> ResolveSeatIds(BookingRequestedMessage message, Booking booking)
    {
        if (message.SeatIds is { Count: > 0 })
            return message.SeatIds.Where(id => id > 0).Distinct().ToList();

        if (!string.IsNullOrWhiteSpace(booking.SeatIdsJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<int>>(booking.SeatIdsJson);
                if (parsed is { Count: > 0 })
                    return parsed.Where(id => id > 0).Distinct().ToList();
            }
            catch
            {
                // Ignore malformed SeatIdsJson and fall back to quantity.
            }
        }

        return [];
    }

    private async Task PublishStatusUpdateAsync(
        IChannel channel,
        BookingStatusChangedMessage statusMsg,
        CancellationToken stoppingToken)
    {
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(statusMsg, MessagingJsonOptions.Default);
            var props = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Transient,
                CorrelationId = statusMsg.CorrelationId
            };

            await channel.BasicPublishAsync(
                exchange: _options.StatusExchange,
                routingKey: string.Empty,
                mandatory: false,
                basicProperties: props,
                body: body,
                cancellationToken: stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể phát thông báo cập nhật trạng thái lên StatusExchange cho BookingId={BookingId}.", statusMsg.BookingId);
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
                        headers[kv.Key] = kv.Value;
                }

                headers[RabbitMqTopology.RetryCountHeader] = nextRetry;
                headers[RabbitMqTopology.LastErrorHeader] = Truncate($"{ex.GetType().Name}: {ex.Message}", 200);
                if (!string.IsNullOrWhiteSpace(correlationId))
                    headers[RabbitMqTopology.CorrelationIdHeader] = correlationId;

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
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception retryEx)
            {
                _logger.LogError(retryEx, "Không thể publish lại message retry cho BookingId={BookingId}.", message.BookingId);
                await SafeNackAsync(channel, ea.DeliveryTag, requeue: true);
                return;
            }
        }

        _logger.LogCritical(
            ex,
            "CẢNH BÁO NGHIÊM TRỌNG: BookingId={BookingId} đã vượt quá MaxRetryCount={MaxRetryCount}. Đẩy vào DLQ '{DeadLetterQueue}'.",
            message.BookingId,
            _options.MaxRetryCount,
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
                await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken: cancellationToken);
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
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: requeue, cancellationToken: CancellationToken.None);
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

        try { await resource.DisposeAsync(); }
        catch { }
    }
}
