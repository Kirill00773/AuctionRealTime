using System.Security.Claims;
using AuctionRealTime.Data;
using AuctionRealTime.Hubs;
using AuctionRealTime.Models;
using AuctionRealTime.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AuctionRealTime.Controllers;

public record PlaceBidRequest(Guid LotId, decimal Amount);
public record SetAutoBidRequest(Guid LotId, decimal MaxLimit);
public record BuyDutchRequest(Guid LotId);

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class BidsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly RedisBiddingService _redisService;
    private readonly IHubContext<AuctionHub> _hubContext;

    public BidsController(
        AppDbContext db,
        RedisBiddingService redisService,
        IHubContext<AuctionHub> hubContext)
    {
        _db = db;
        _redisService = redisService;
        _hubContext = hubContext;
    }

    // Обычная ручная ставка
    [HttpPost]
    public async Task<IActionResult> PlaceBid(PlaceBidRequest request)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var username = User.FindFirstValue(ClaimTypes.Name) ?? "Участник";

        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null)
            return Unauthorized();

        if (user.Balance < request.Amount)
            return BadRequest("Недостаточно средств на балансе для такой ставки.");

        var lot = await _db.Lots.FirstOrDefaultAsync(l => l.Id == request.LotId);
        if (lot == null)
            return NotFound("Лот не найден.");

        if (lot.Type == AuctionType.Dutch)
            return BadRequest("Для голландского аукциона используйте кнопку «Купить сейчас».");

        if (lot.Status != LotStatus.Active || lot.EndTime <= DateTime.UtcNow)
            return Conflict(new { message = "Торги по этому лоту уже завершены." });

        if (lot.SellerId == userId)
            return BadRequest("Нельзя делать ставки на собственный лот.");

        // Дублирующая проверка лидера на уровне БД (на случай перезапуска Redis)
        if (lot.WinnerId == userId)
            return Conflict(new { message = "Вы уже являетесь текущим лидером." });

        var result = await _redisService.PlaceBidAsync(lot, userId, username, request.Amount);
        if (!result.Success)
            return Conflict(new { message = result.ErrorMessage });

        await SaveAndBroadcastBidAsync(lot, userId, username, result, isAutoBid: false);

        // Проверяем, не должен ли сработать чей-то Автобиддер
        await ProcessAutoBiddersAsync(lot);

        return Ok(new
        {
            lotId = lot.Id,
            newPrice = lot.CurrentPrice,
            leaderUsername = (await _db.Users.FindAsync(lot.WinnerId))?.Username ?? username,
            endTime = lot.EndTime,
            wasExtended = result.WasExtended
        });
    }

    // Настройка/включение Автобиддера
    [HttpPost("autobid")]
    public async Task<IActionResult> SetAutoBid(SetAutoBidRequest request)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null)
            return Unauthorized();

        if (user.Balance < request.MaxLimit)
            return BadRequest("Лимит автобиддера превышает ваш баланс.");

        var lot = await _db.Lots.FirstOrDefaultAsync(l => l.Id == request.LotId);
        if (lot == null || lot.Status != LotStatus.Active || lot.EndTime <= DateTime.UtcNow)
            return BadRequest("Лот не найден или торги уже завершены.");

        if (lot.Type == AuctionType.Dutch)
            return BadRequest("Автобиддер недоступен для голландского аукциона.");

        if (lot.SellerId == userId)
            return BadRequest("Нельзя настроить автобиддер на собственный лот.");

        var minRequired = lot.CurrentPrice + lot.MinBidStep;
        if (lot.WinnerId != userId && request.MaxLimit < minRequired)
            return BadRequest($"Максимальный лимит должен быть не меньше {minRequired:N0} BYN.");

        if (lot.WinnerId == userId && request.MaxLimit <= lot.CurrentPrice)
            return BadRequest($"Максимальный лимит должен быть больше текущей цены ({lot.CurrentPrice:N0} BYN).");

        var existing = await _db.AutoBidders
            .FirstOrDefaultAsync(a => a.LotId == lot.Id && a.UserId == userId);

        if (existing != null)
        {
            existing.MaxLimit = request.MaxLimit;
            existing.IsActive = true;
            existing.CreatedAt = DateTime.UtcNow;
        }
        else
        {
            _db.AutoBidders.Add(new AutoBidder
            {
                LotId = lot.Id,
                UserId = userId,
                MaxLimit = request.MaxLimit,
                IsActive = true
            });
        }

        await _db.SaveChangesAsync();

        // Сразу проверяем борьбу ботов
        await ProcessAutoBiddersAsync(lot);

        bool isWinning = lot.WinnerId == userId;
        return Ok(new
        {
            outbid = !isWinning,
            message = isWinning
                ? $"Автобиддер активен (лимит {request.MaxLimit:N0} BYN). Вы сейчас лидируете!"
                : $"Ваш лимит {request.MaxLimit:N0} BYN сразу перебит другим автобиддером. Текущая цена: {lot.CurrentPrice:N0} BYN."
        });
    }


    // Мгновенная покупка для голландского аукциона
    [HttpPost("buy-dutch")]
    public async Task<IActionResult> BuyDutch(BuyDutchRequest request)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var username = User.FindFirstValue(ClaimTypes.Name) ?? "Участник";

        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var buyer = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (buyer == null)
            return Unauthorized();

        var lot = await _db.Lots.FirstOrDefaultAsync(l => l.Id == request.LotId);
        if (lot == null)
            return NotFound("Лот не найден.");

        if (lot.Type != AuctionType.Dutch)
            return BadRequest("Этот лот не является голландским аукционом.");

        if (lot.SellerId == userId)
            return BadRequest("Нельзя купить собственный лот.");

        var result = await _redisService.BuyDutchLotAsync(lot, userId, username, buyer.Balance);
        if (!result.Success)
            return Conflict(new { message = result.ErrorMessage });

        // Фиксируем покупку, закрываем лот и переводим виртуальный баланс
        var bid = new Bid
        {
            LotId = lot.Id,
            UserId = userId,
            Amount = result.SoldPrice,
            IsAutoBid = false,
            CreatedAt = DateTime.UtcNow
        };
        _db.Bids.Add(bid);

        lot.CurrentPrice = result.SoldPrice;
        lot.WinnerId = userId;
        lot.Status = LotStatus.Finished;

        buyer.Balance -= result.SoldPrice;
        var seller = await _db.Users.FirstOrDefaultAsync(u => u.Id == lot.SellerId);
        if (seller != null)
            seller.Balance += result.SoldPrice;

        await _db.SaveChangesAsync();

        await _hubContext.Clients.Group(lot.Id.ToString()).SendAsync("BidPlaced", new
        {
            lotId = lot.Id,
            newPrice = result.SoldPrice,
            leaderUsername = username,
            endTime = lot.EndTime,
            wasExtended = false,
            isAutoBid = false,
            createdAt = bid.CreatedAt
        });

        await _hubContext.Clients.Group(lot.Id.ToString()).SendAsync("AuctionFinished", new
        {
            lotId = lot.Id,
            finalPrice = result.SoldPrice,
            winnerUsername = username
        });

        return Ok(new { lotId = lot.Id, soldPrice = result.SoldPrice, winnerUsername = username });
    }

    // Внутренняя логика борьбы Автобиддеров (как на eBay, но с учётом равенства и некратного шага)
    private async Task ProcessAutoBiddersAsync(Lot lot)
    {
        if (lot.Status != LotStatus.Active) return;

        var challengers = await _db.AutoBidders
            .Include(a => a.User)
            .Where(a => a.LotId == lot.Id
                     && a.IsActive
                     && a.UserId != lot.WinnerId
                     && a.MaxLimit >= lot.CurrentPrice + lot.MinBidStep
                     && a.User != null
                     && a.User.Balance >= lot.CurrentPrice + lot.MinBidStep)
            .OrderByDescending(a => a.MaxLimit)
            .ThenBy(a => a.CreatedAt)
            .ToListAsync();

        if (challengers.Count == 0)
            return;

        var leaderBot = lot.WinnerId.HasValue
            ? await _db.AutoBidders
                .Include(a => a.User)
                .FirstOrDefaultAsync(a => a.LotId == lot.Id && a.IsActive && a.UserId == lot.WinnerId.Value)
            : null;

        var topChallenger = challengers[0];

        // Сценарий 1: У текущего лидера нет бота — претендент перебивает на 1 шаг
        if (leaderBot == null)
        {
            var nextAmount = lot.CurrentPrice + lot.MinBidStep;
            var res = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, nextAmount);
            if (res.Success)
                await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, res, isAutoBid: true);
        }
        // Сценарий 2: Встреча двух автобиддеров
        else
        {
            bool challengerWins = topChallenger.MaxLimit > leaderBot.MaxLimit;

            if (challengerWins)
            {
                // 1) Претендент перебивает текущую цену на 1 шаг
                var firstStep = lot.CurrentPrice + lot.MinBidStep;
                var chFirst = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, firstStep);
                if (chFirst.Success)
                {
                    await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, chFirst, isAutoBid: true);

                    // 2) Старый бот доходит до своего максимума (оставляя минимум 1 шаг победителю)
                    var oldBotCap = Math.Min(leaderBot.MaxLimit, topChallenger.MaxLimit - lot.MinBidStep);
                    if (oldBotCap >= lot.CurrentPrice + lot.MinBidStep)
                    {
                        var ldRes = await _redisService.PlaceBidAsync(lot, leaderBot.UserId, leaderBot.User!.Username, oldBotCap);
                        if (ldRes.Success)
                        {
                            await SaveAndBroadcastBidAsync(lot, leaderBot.UserId, leaderBot.User.Username, ldRes, isAutoBid: true);

                            // 3) Новый бот фиксирует победу ровно на 1 шаг выше старого
                            var winAmount = Math.Min(topChallenger.MaxLimit, lot.CurrentPrice + lot.MinBidStep);
                            var chWin = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, winAmount);
                            if (chWin.Success)
                                await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, chWin, isAutoBid: true);
                        }
                    }

                    leaderBot.IsActive = false;
                }
            }
            else
            {
                // Старый бот сильнее или лимиты равны (кто раньше включил — тот побеждает)
                var chCap = Math.Min(topChallenger.MaxLimit, leaderBot.MaxLimit - lot.MinBidStep);
                if (chCap >= lot.CurrentPrice + lot.MinBidStep)
                {
                    var chRes = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, chCap);
                    if (chRes.Success)
                    {
                        await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, chRes, isAutoBid: true);

                        var counterAmount = Math.Min(leaderBot.MaxLimit, lot.CurrentPrice + lot.MinBidStep);
                        var ldRes = await _redisService.PlaceBidAsync(lot, leaderBot.UserId, leaderBot.User!.Username, counterAmount);
                        if (ldRes.Success)
                            await SaveAndBroadcastBidAsync(lot, leaderBot.UserId, leaderBot.User.Username, ldRes, isAutoBid: true);
                    }
                }

                topChallenger.IsActive = false;
            }
        }

        // Отключаем всех ботов, у которых лимит уже меньше следующей минимальной ставки
        var outbidBots = await _db.AutoBidders
            .Where(a => a.LotId == lot.Id && a.IsActive && a.MaxLimit < lot.CurrentPrice + lot.MinBidStep)
            .ToListAsync();
        foreach (var b in outbidBots)
            b.IsActive = false;

        await _db.SaveChangesAsync();
    }

    private async Task SaveAndBroadcastBidAsync(
        Lot lot, Guid userId, string username, BidPlacementResult res, bool isAutoBid)
    {
        var bid = new Bid
        {
            LotId = lot.Id,
            UserId = userId,
            Amount = res.NewPrice,
            IsAutoBid = isAutoBid,
            CreatedAt = DateTime.UtcNow
        };
        _db.Bids.Add(bid);

        lot.CurrentPrice = res.NewPrice;
        lot.EndTime = res.EndTimeUtc;
        lot.WinnerId = userId;

        await _db.SaveChangesAsync();

        await _hubContext.Clients.Group(lot.Id.ToString()).SendAsync("BidPlaced", new
        {
            lotId = lot.Id,
            newPrice = res.NewPrice,
            leaderUsername = username,
            endTime = res.EndTimeUtc,
            wasExtended = res.WasExtended,
            isAutoBid = isAutoBid,
            createdAt = bid.CreatedAt
        });
    }
}