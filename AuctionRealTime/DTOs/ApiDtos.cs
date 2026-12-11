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
    int DurationMinutes
);

// Краткая карточка лота для каталога
public record LotDto(
    Guid Id,
    string Title,
    string Description,
    string ImageUrl,
    decimal StartPrice,
    decimal MinBidStep,
    decimal CurrentPrice,
    string Status,
    DateTime EndTime,
    string SellerUsername,
    string? WinnerUsername
);