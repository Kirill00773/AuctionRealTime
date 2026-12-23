namespace AuctionRealTime.Models;

public enum LotStatus
{
    Active,
    Finished
}


public enum AuctionType
{
    English, 
    Dutch    
}

public class Lot
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;

    public AuctionType Type { get; set; } = AuctionType.English;
    public decimal StartPrice { get; set; }
    public decimal MinBidStep { get; set; }          
    public decimal? MinPrice { get; set; }          
    public int? DropIntervalSeconds { get; set; }   
    public decimal CurrentPrice { get; set; }

    public LotStatus Status { get; set; } = LotStatus.Active;
    public DateTime StartTime { get; set; } = DateTime.UtcNow;
    public DateTime EndTime { get; set; }

    public Guid SellerId { get; set; }
    public User? Seller { get; set; }

    public Guid? WinnerId { get; set; }
    public User? Winner { get; set; }

    public List<Bid> Bids { get; set; } = new();
}