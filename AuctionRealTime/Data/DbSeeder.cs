using AuctionRealTime.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AuctionRealTime.Data;

public static class DbSeeder
{
    public static async Task SeedAsync(AppDbContext context)
    {
        // Если пользователи уже есть — ничего не добавляем
        if (await context.Users.AnyAsync())
            return;

        var hasher = new PasswordHasher<User>();

        var vasya = new User { Username = "vasya", Balance = 150000m };
        vasya.PasswordHash = hasher.HashPassword(vasya, "1234");

        var petya = new User { Username = "petya", Balance = 150000m };
        petya.PasswordHash = hasher.HashPassword(petya, "1234");

        context.Users.AddRange(vasya, petya);

        var lots = new List<Lot>
        {
            new Lot
            {
                Title = "Игровая консоль PlayStation 5",
                Description = "Новая ревизия, 2 геймпада DualSense в комплекте, состояние отличное.",
                ImageUrl = "https://placehold.co/600x400/1e293b/ffffff?text=PlayStation+5",
                StartPrice = 35000m,
                CurrentPrice = 35000m,
                MinBidStep = 1000m,
                SellerId = vasya.Id,
                EndTime = DateTime.UtcNow.AddHours(2)
            },
            new Lot
            {
                Title = "Видеокарта NVIDIA RTX 4070",
                Description = "Использовалась аккуратно 4 месяца, пломбы на месте, не греется.",
                ImageUrl = "https://placehold.co/600x400/0f766e/ffffff?text=RTX+4070",
                StartPrice = 45000m,
                CurrentPrice = 45000m,
                MinBidStep = 1500m,
                SellerId = petya.Id,
                EndTime = DateTime.UtcNow.AddHours(3)
            },
            new Lot
            {
                Title = "Смартфон iPhone 15 Pro 256GB",
                Description = "Титан, полный комплект с коробкой, аккумулятор 98%.",
                ImageUrl = "https://placehold.co/600x400/312e81/ffffff?text=iPhone+15+Pro",
                StartPrice = 60000m,
                CurrentPrice = 60000m,
                MinBidStep = 2000m,
                SellerId = vasya.Id,
                EndTime = DateTime.UtcNow.AddMinutes(45)
            }
        };

        context.Lots.AddRange(lots);
        await context.SaveChangesAsync();
    }
}