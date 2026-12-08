namespace AuctionRealTime.Models;

public class AutoBidder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid LotId { get; set; }
    public Lot? Lot { get; set; }

    public Guid UserId { get; set; }
    public User? User { get; set; }

    public decimal MaxLimit { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}