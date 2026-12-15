using Microsoft.AspNetCore.SignalR;

namespace AuctionRealTime.Hubs;

public class AuctionHub : Hub
{
    // Браузер вызывает этот метод при открытии страницы лота
    public async Task JoinLotRoom(string lotId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, lotId);
    }

    // Браузер вызывает при уходе со страницы лота
    public async Task LeaveLotRoom(string lotId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, lotId);
    }
}