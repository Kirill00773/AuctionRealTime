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

        if (lot.SellerId == userId)
            return BadRequest("Нельзя делать ставки на собственный лот.");

        var result = await _redisService.PlaceBidAsync(lot, userId, username, request.Amount);
        if (!result.Success)
            return Conflict(new { message = result.ErrorMessage });

        await SaveAndBroadcastBidAsync(lot, userId, username, result, isAutoBid: false);

        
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

        if (lot.SellerId == userId)
            return BadRequest("Нельзя настроить автобиддер на собственный лот.");

        if (request.MaxLimit < lot.CurrentPrice + lot.MinBidStep)
            return BadRequest($"Максимальный лимит должен быть не меньше {lot.CurrentPrice + lot.MinBidStep}.");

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

        // Если пользователь сейчас не лидер — бот сразу делает первую ставку
        await ProcessAutoBiddersAsync(lot);

        return Ok(new { message = $"Автобиддер включен с лимитом {request.MaxLimit}" });
    }

    // Внутренняя логика работы Автобиддера
    private async Task ProcessAutoBiddersAsync(Lot lot)
    {
        if (lot.Status != LotStatus.Active) return;

        // Находим активных ботов, готовых перебить текущую цену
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

        // Проверяем, есть ли активный бот у текущего лидера
        var leaderBot = lot.WinnerId.HasValue
            ? await _db.AutoBidders
                .Include(a => a.User)
                .FirstOrDefaultAsync(a => a.LotId == lot.Id && a.IsActive && a.UserId == lot.WinnerId.Value)
            : null;

        var topChallenger = challengers[0];

        // Сценарий 1: У текущего лидера нет бота — претендент перебивает ровно на 1 шаг
        if (leaderBot == null)
        {
            var nextAmount = lot.CurrentPrice + lot.MinBidStep;
            var res = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, nextAmount);
            if (res.Success)
                await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, res, isAutoBid: true);
        }
        // Сценарий 2: Битва двух ботов! Победит тот, у кого больше лимит 
        else
        {
            bool challengerWins = topChallenger.MaxLimit > leaderBot.MaxLimit
                || (topChallenger.MaxLimit == leaderBot.MaxLimit && topChallenger.CreatedAt < leaderBot.CreatedAt);

            if (challengerWins)
            {
                
                var winningAmount = Math.Min(topChallenger.MaxLimit, leaderBot.MaxLimit + lot.MinBidStep);
                if (winningAmount < lot.CurrentPrice + lot.MinBidStep)
                    winningAmount = lot.CurrentPrice + lot.MinBidStep;

                var res = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, winningAmount);
                if (res.Success)
                {
                    leaderBot.IsActive = false; 
                    await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, res, isAutoBid: true);
                }
            }
            else
            {
                
                var chRes = await _redisService.PlaceBidAsync(lot, topChallenger.UserId, topChallenger.User!.Username, topChallenger.MaxLimit);
                if (chRes.Success)
                {
                    await SaveAndBroadcastBidAsync(lot, topChallenger.UserId, topChallenger.User.Username, chRes, isAutoBid: true);

                    var counterAmount = Math.Min(leaderBot.MaxLimit, topChallenger.MaxLimit + lot.MinBidStep);
                    var ldRes = await _redisService.PlaceBidAsync(lot, leaderBot.UserId, leaderBot.User!.Username, counterAmount);
                    if (ldRes.Success)
                    {
                        topChallenger.IsActive = false; 
                        await SaveAndBroadcastBidAsync(lot, leaderBot.UserId, leaderBot.User.Username, ldRes, isAutoBid: true);
                    }
                }
            }
        }

        // Отключаем всех ботов, чей лимит уже меньше следующей минимальной ставки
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