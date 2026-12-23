using AuctionRealTime.Models;
using Microsoft.EntityFrameworkCore;

namespace AuctionRealTime.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<Lot> Lots => Set<Lot>();
    public DbSet<Bid> Bids => Set<Bid>();
    public DbSet<AutoBidder> AutoBidders => Set<AutoBidder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Уникальное имя пользователя
        modelBuilder.Entity<User>()
            .HasIndex(u => u.Username)
            .IsUnique();

        modelBuilder.Entity<User>()
            .Property(u => u.Balance).HasPrecision(12, 2);

        // Настройка связей и точности цен для лотов
        modelBuilder.Entity<Lot>(entity =>
        {
            entity.Property(l => l.MinPrice).HasPrecision(12, 2);
            entity.Property(l => l.StartPrice).HasPrecision(12, 2);
            entity.Property(l => l.MinBidStep).HasPrecision(12, 2);
            entity.Property(l => l.CurrentPrice).HasPrecision(12, 2);

            entity.HasOne(l => l.Seller)
                .WithMany()
                .HasForeignKey(l => l.SellerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(l => l.Winner)
                .WithMany()
                .HasForeignKey(l => l.WinnerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // Настройка ставок
        modelBuilder.Entity<Bid>(entity =>
        {
            entity.Property(b => b.Amount).HasPrecision(12, 2);

            entity.HasOne(b => b.User)
                .WithMany()
                .HasForeignKey(b => b.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Один автобиддер от пользователя на конкретный лот
        modelBuilder.Entity<AutoBidder>(entity =>
        {
            entity.Property(a => a.MaxLimit).HasPrecision(12, 2);
            entity.HasIndex(a => new { a.LotId, a.UserId }).IsUnique();

            entity.HasOne(a => a.User)
                .WithMany()
                .HasForeignKey(a => a.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}