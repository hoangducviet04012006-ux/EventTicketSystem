using System.Text.Json;
using Contracts;
using Contracts.Messaging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace TicketApi.Services;

public interface IRabbitMqPublisher
{
    Task InitializeQueueAsync(CancellationToken cancellationToken = default);
    Task PublishBookingRequestedAsync(BookingRequestedMessage message, CancellationToken cancellationToken = default);
    Task<(bool IsHealthy, string? Error)> CheckHealthAsync(CancellationToken cancellationToken = default);
}

public sealed class RabbitMqPublisher : IRabbitMqPublisher, IAsyncDisposable
{
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly ConnectionFactory _connectionFactory;
    private readonly SemaphoreSlim _channelLock = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;
    private bool _disposed;

    public RabbitMqPublisher(IOptions<RabbitMqOptions> options, ILogger<RabbitMqPublisher> logger)
    {
        _options = options.Value;
        _options.Validate();
        _logger = logger;

        _connectionFactory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
        };
    }

    public async Task InitializeQueueAsync(CancellationToken cancellationToken = default)
    {
        await _channelLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureChannelAsync(cancellationToken);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    public async Task<(bool IsHealthy, string? Error)> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return (false, "RabbitMqPublisher has been disposed.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            if (!await _channelLock.WaitAsync(TimeSpan.FromSeconds(2), timeoutCts.Token))
            {
                return (false, "Timeout acquiring RabbitMQ connection lock.");
            }

            try
            {
                var channel = await EnsureChannelAsync(timeoutCts.Token);
                return channel.IsOpen && _connection is { IsOpen: true }
                    ? (true, null)
                    : (false, "RabbitMQ connection or channel is not open.");
            }
            finally
            {
                _channelLock.Release();
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task PublishBookingRequestedAsync(
        BookingRequestedMessage message,
        CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message, MessagingJsonOptions.Default);
        var properties = new BasicProperties
        {
            DeliveryMode = DeliveryModes.Persistent,
            ContentType = "application/json",
            MessageId = message.BookingId.ToString(),
            CorrelationId = message.CorrelationId,
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        };

        if (!string.IsNullOrWhiteSpace(message.CorrelationId))
        {
            properties.Headers = new Dictionary<string, object?>
            {
                [RabbitMqTopology.CorrelationIdHeader] = message.CorrelationId
            };
        }

        await _channelLock.WaitAsync(cancellationToken);
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            await channel.BasicPublishAsync(
                exchange: string.Empty,
                routingKey: _options.QueueName,
                mandatory: false,
                basicProperties: properties,
                body: body,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Đã publish message lên RabbitMQ queue '{QueueName}': BookingId={BookingId}, EventId={EventId}, UserId={UserId}, Quantity={Quantity}, CorrelationId={CorrelationId}",
                _options.QueueName,
                message.BookingId,
                message.EventId,
                message.UserId,
                message.Quantity,
                message.CorrelationId);
        }
        finally
        {
            _channelLock.Release();
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_connection is not { IsOpen: true })
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync();
                _channel = null;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            _logger.LogInformation(
                "Đang kết nối tới RabbitMQ tại {HostName}:{Port}...",
                _options.HostName,
                _options.Port);

            _connection = await _connectionFactory.CreateConnectionAsync(cancellationToken);
        }

        if (_channel is not { IsOpen: true })
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync();
                _channel = null;
            }

            _channel = await _connection.CreateChannelAsync(cancellationToken: cancellationToken);
            await RabbitMqTopology.DeclareBookingQueuesAsync(_channel, _options, cancellationToken);

            _logger.LogInformation(
                "Đã khai báo RabbitMQ queue '{QueueName}' (durable: true, DLX='{DeadLetterExchange}', DLQ='{DeadLetterQueue}').",
                _options.QueueName,
                _options.DeadLetterExchange,
                _options.DeadLetterQueue);
        }

        return _channel;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        await _channelLock.WaitAsync();
        try
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync();
                _channel = null;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
        finally
        {
            _channelLock.Release();
            _channelLock.Dispose();
        }
    }
}
