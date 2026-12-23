namespace AuctionRealTime.DTOs;

// Запрос на регистрацию и вход
public record AuthRequest(string Username, string Password);

// Ответ при успешном входе
public record AuthResponse(Guid UserId, string Username, decimal Balance, string Token);

// Запрос на создание нового лота
public record CreateLotRequest(
    string Title,
    string Description,
    string ImageUrl,
    decimal StartPrice,
    decimal MinBidStep,
    int DurationMinutes,
    string? Type = "English",
    decimal? MinPrice = null,
    int? DropIntervalSeconds = null
);

public record LotDto(
    Guid Id,
    string Title,
    string Description,
    string ImageUrl,
    string Type,
    decimal StartPrice,
    decimal MinBidStep,
    decimal? MinPrice,
    int? DropIntervalSeconds,
    decimal CurrentPrice,
    string Status,
    DateTime EndTime,
    string SellerUsername,
    string? WinnerUsername
);