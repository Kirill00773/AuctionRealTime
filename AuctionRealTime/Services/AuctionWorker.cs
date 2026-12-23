using AuctionRealTime.Data;
using AuctionRealTime.Hubs;
using AuctionRealTime.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AuctionRealTime.Services;

public class AuctionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AuctionWorker> _logger;

    public AuctionWorker(IServiceScopeFactory scopeFactory, ILogger<AuctionWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckExpiredLotsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка в фоновой службе закрытия аукционов.");
            }

            await Task.Delay(1000, stoppingToken);
        }
    }

    private async Task CheckExpiredLotsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var redisService = scope.ServiceProvider.GetRequiredService<RedisBiddingService>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<AuctionHub>>();

        var activeLots = await db.Lots
            .Where(l => l.Status == LotStatus.Active)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        foreach (var lot in activeLots)
        {
            // Берём точное время окончания из Redis 
            var redisState = await redisService.GetLotStateAsync(lot.Id);
            var actualEndTime = redisState.EndTime ?? lot.EndTime;

            // Если это голландский аукцион и торги ещё идут — снижаем цену по расписанию
            if (now < actualEndTime && lot.Type == AuctionType.Dutch && lot.MinPrice.HasValue && lot.DropIntervalSeconds is > 0)
            {
                var elapsedSeconds = (now - DateTime.SpecifyKind(lot.StartTime, DateTimeKind.Utc)).TotalSeconds;
                var stepsPassed = Math.Max(0, (int)Math.Floor(elapsedSeconds / lot.DropIntervalSeconds.Value));
                var targetPrice = Math.Max(lot.MinPrice.Value, lot.StartPrice - stepsPassed * lot.MinBidStep);

                if (targetPrice < lot.CurrentPrice)
                {
                    lot.CurrentPrice = targetPrice;
                    await db.SaveChangesAsync(ct);
                    await redisService.SetLotPriceAsync(lot, targetPrice);

                    await hubContext.Clients.Group(lot.Id.ToString()).SendAsync("PriceDropped", new
                    {
                        lotId = lot.Id,
                        newPrice = targetPrice
                    }, ct);

                    _logger.LogInformation("Голландский лот {Title}: цена снижена до {Price}", lot.Title, targetPrice);
                }
            }

            if (now >= actualEndTime)
            {
                lot.Status = LotStatus.Finished;
                lot.EndTime = actualEndTime;

                string? winnerUsername = null;

                // Если был победитель — переводим виртуальные деньги от покупателя продавцу
                if (lot.WinnerId.HasValue)
                {
                    var winner = await db.Users.FirstOrDefaultAsync(u => u.Id == lot.WinnerId.Value, ct);
                    var seller = await db.Users.FirstOrDefaultAsync(u => u.Id == lot.SellerId, ct);

                    if (winner != null)
                    {
                        winner.Balance -= lot.CurrentPrice;
                        winnerUsername = winner.Username;
                    }
                    if (seller != null)
                    {
                        seller.Balance += lot.CurrentPrice;
                    }
                }

                // Деактивируем всех автобиддеров этого лота
                var bots = await db.AutoBidders
                    .Where(a => a.LotId == lot.Id && a.IsActive)
                    .ToListAsync(ct);
                foreach (var bot in bots)
                    bot.IsActive = false;

                await db.SaveChangesAsync(ct);
                await redisService.MarkLotFinishedAsync(lot.Id);

                // Оповещаем всех в комнате лота через SignalR
                await hubContext.Clients.Group(lot.Id.ToString()).SendAsync("AuctionFinished", new
                {
                    lotId = lot.Id,
                    finalPrice = lot.CurrentPrice,
                    winnerUsername = winnerUsername
                }, ct);

                _logger.LogInformation("Лот {Title} завершен. Победитель: {Winner}, Цена: {Price}",
                    lot.Title, winnerUsername ?? "Нет ставок", lot.CurrentPrice);
            }
        }
    }
}