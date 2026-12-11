using System.Security.Claims;
using AuctionRealTime.Data;
using AuctionRealTime.DTOs;
using AuctionRealTime.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuctionRealTime.Controllers;

[ApiController]
[Route("api/[controller]")]
public class LotsController : ControllerBase
{
    private readonly AppDbContext _db;

    public LotsController(AppDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<ActionResult<List<LotDto>>> GetAll([FromQuery] string? status = null)
    {
        var query = _db.Lots
            .Include(l => l.Seller)
            .Include(l => l.Winner)
            .AsQueryable();

        if (Enum.TryParse<LotStatus>(status, true, out var parsedStatus))
            query = query.Where(l => l.Status == parsedStatus);

        var lots = await query
            .OrderByDescending(l => l.StartTime)
            .Select(l => new LotDto(
                l.Id,
                l.Title,
                l.Description,
                l.ImageUrl,
                l.StartPrice,
                l.MinBidStep,
                l.CurrentPrice,
                l.Status.ToString(),
                l.EndTime,
                l.Seller != null ? l.Seller.Username : "Неизвестно",
                l.Winner != null ? l.Winner.Username : null
            ))
            .ToListAsync();

        return Ok(lots);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
    {
        var lot = await _db.Lots
            .Include(l => l.Seller)
            .Include(l => l.Winner)
            .Include(l => l.Bids.OrderByDescending(b => b.CreatedAt).Take(20))
                .ThenInclude(b => b.User)
            .FirstOrDefaultAsync(l => l.Id == id);

        if (lot == null) return NotFound();

        return Ok(new
        {
            lot.Id,
            lot.Title,
            lot.Description,
            lot.ImageUrl,
            lot.StartPrice,
            lot.MinBidStep,
            lot.CurrentPrice,
            Status = lot.Status.ToString(),
            lot.EndTime,
            SellerUsername = lot.Seller?.Username,
            WinnerUsername = lot.Winner?.Username,
            Bids = lot.Bids.Select(b => new
            {
                b.Amount,
                b.IsAutoBid,
                b.CreatedAt,
                Username = b.User?.Username
            })
        });
    }

    [Authorize]
    [HttpPost]
    public async Task<IActionResult> Create(CreateLotRequest request)
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        if (request.StartPrice <= 0 || request.MinBidStep <= 0 || request.DurationMinutes <= 0)
            return BadRequest("Цена, шаг ставки и длительность должны быть больше нуля.");

        var lot = new Lot
        {
            Title = request.Title,
            Description = request.Description,
            ImageUrl = string.IsNullOrWhiteSpace(request.ImageUrl)
                ? "https://placehold.co/600x400/334155/ffffff?text=Lot"
                : request.ImageUrl,
            StartPrice = request.StartPrice,
            CurrentPrice = request.StartPrice,
            MinBidStep = request.MinBidStep,
            SellerId = userId,
            StartTime = DateTime.UtcNow,
            EndTime = DateTime.UtcNow.AddMinutes(request.DurationMinutes)
        };

        _db.Lots.Add(lot);
        await _db.SaveChangesAsync();

        return Ok(new { lot.Id, lot.Title });
    }
}