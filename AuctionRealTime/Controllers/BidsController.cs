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

        // Атомарная ставка через Redis
        var result = await _redisService.PlaceBidAsync(lot, userId, username, request.Amount);
        if (!result.Success)
            return Conflict(new { message = result.ErrorMessage });

        // Сохраняем ставку в историю PostgreSQL
        var bid = new Bid
        {
            LotId = lot.Id,
            UserId = userId,
            Amount = result.NewPrice,
            IsAutoBid = false,
            CreatedAt = DateTime.UtcNow
        };
        _db.Bids.Add(bid);

        lot.CurrentPrice = result.NewPrice;
        lot.EndTime = result.EndTimeUtc;
        lot.WinnerId = userId;

        await _db.SaveChangesAsync();

        // Мгновенно рассылаем обновление всем зрителям этого лота через SignalR
        await _hubContext.Clients.Group(lot.Id.ToString()).SendAsync("BidPlaced", new
        {
            lotId = lot.Id,
            newPrice = result.NewPrice,
            leaderUsername = username,
            endTime = result.EndTimeUtc,
            wasExtended = result.WasExtended,
            isAutoBid = false,
            createdAt = bid.CreatedAt
        });

        return Ok(new
        {
            lotId = lot.Id,
            newPrice = result.NewPrice,
            leaderUsername = username,
            endTime = result.EndTimeUtc,
            wasExtended = result.WasExtended
        });
    }
}