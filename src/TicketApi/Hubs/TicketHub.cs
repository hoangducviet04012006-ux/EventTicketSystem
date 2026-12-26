using Microsoft.AspNetCore.SignalR;

namespace TicketApi.Hubs;

public sealed class TicketHub : Hub
{
    public Task SubscribeBooking(string bookingId)
    {
        if (string.IsNullOrWhiteSpace(bookingId))
            return Task.CompletedTask;
        return Groups.AddToGroupAsync(Context.ConnectionId, $"booking:{bookingId.Trim()}");
    }

    public Task SubscribeEvent(int eventId)
    {
        if (eventId <= 0)
            return Task.CompletedTask;
        return Groups.AddToGroupAsync(Context.ConnectionId, $"event:{eventId}");
    }
}

