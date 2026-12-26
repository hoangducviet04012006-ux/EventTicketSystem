using System.Text;
using System.Text.Json;
using Contracts;
using Contracts.Messaging;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TicketApi.Hubs;

namespace TicketApi.Services;

public sealed class BookingStatusConsumer(
    IOptions<RabbitMqOptions> options,
    IHubContext<TicketHub> hubContext,
    ILogger<BookingStatusConsumer> logger) : BackgroundService
{
    private readonly RabbitMqOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5)
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                connection = await factory.CreateConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                connection.ConnectionShutdownAsync += (_, _) =>
                {
                    disconnected.TrySetResult();
                    return Task.CompletedTask;
                };
                channel.ChannelShutdownAsync += (_, _) =>
                {
                    disconnected.TrySetResult();
                    return Task.CompletedTask;
                };

                await RabbitMqTopology.DeclareStatusExchangeAsync(channel, _options, stoppingToken);

                var queueDeclare = await channel.QueueDeclareAsync(
                    queue: string.Empty,
                    durable: false,
                    exclusive: true,
                    autoDelete: true,
                    arguments: null,
                    cancellationToken: stoppingToken);

                await channel.QueueBindAsync(
                    queue: queueDeclare.QueueName,
                    exchange: _options.StatusExchange,
                    routingKey: string.Empty,
                    arguments: null,
                    cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    try
                    {
                        var json = Encoding.UTF8.GetString(ea.Body.Span);
                        var update = JsonSerializer.Deserialize<BookingStatusChangedMessage>(json, MessagingJsonOptions.Default);
                        if (update is not null)
                        {
                            var clientPayload = new
                            {
                                bookingId = update.BookingId,
                                eventId = update.EventId,
                                userId = update.UserId,
                                status = update.Status.ToString(),
                                note = update.Note,
                                seatCodes = update.SeatCodes,
                                totalAmount = update.TotalAmount,
                                paymentMethod = update.PaymentMethod,
                                paymentStatus = update.PaymentStatus,
                                updatedAt = update.UpdatedAt,
                                eventAvailableTickets = update.EventAvailableTickets
                            };

                            await hubContext.Clients.All.SendAsync("BookingUpdated", clientPayload, stoppingToken);
                            await hubContext.Clients.All.SendAsync("EventSeatsUpdated", new
                            {
                                eventId = update.EventId,
                                availableTickets = update.EventAvailableTickets
                            }, stoppingToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Lỗi xử lý sự kiện cập nhật trạng thái từ StatusExchange.");
                    }
                };

                await channel.BasicConsumeAsync(
                    queue: queueDeclare.QueueName,
                    autoAck: true,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                logger.LogInformation("Đã kết nối StatusExchange '{StatusExchange}' để đẩy cập nhật realtime.", _options.StatusExchange);

                using var reg = stoppingToken.Register(() => disconnected.TrySetResult());
                await disconnected.Task;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Chưa thể lắng nghe StatusExchange '{StatusExchange}'. Thử lại sau 3s...", _options.StatusExchange);
            }
            finally
            {
                if (channel is not null)
                {
                    try { await channel.DisposeAsync(); } catch { }
                }
                if (connection is not null)
                {
                    try { await connection.DisposeAsync(); } catch { }
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}

