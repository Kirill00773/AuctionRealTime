namespace AuctionRealTime.Models;

public class Bid
{
    public long Id { get; set; }
    public Guid LotId { get; set; }
    public Lot? Lot { get; set; }

    public Guid UserId { get; set; }
    public User? User { get; set; }

    public decimal Amount { get; set; }
    public bool IsAutoBid { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}