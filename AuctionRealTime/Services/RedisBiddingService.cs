using System.Globalization;
using AuctionRealTime.Models;
using StackExchange.Redis;

namespace AuctionRealTime.Services;

public record BidPlacementResult(
    bool Success,
    string? ErrorMessage,
    decimal NewPrice,
    DateTime EndTimeUtc,
    bool WasExtended
);

public record DutchBuyResult(
    bool Success,
    string? ErrorMessage,
    decimal SoldPrice
);

public class RedisBiddingService
{
    private readonly IDatabase _redis;

    // Lua-скрипт для обычного (английского) аукциона
    private const string BidLuaScript = @"
        local status = redis.call('HGET', KEYS[1], 'status')
        if status ~= 'Active' then
            return {0, 'Лот уже завершён или неактивен'}
        end

        local endTime = tonumber(redis.call('HGET', KEYS[1], 'endTimeUnix'))
        local now = tonumber(ARGV[4])
        if now >= endTime then
            return {0, 'Время торгов по лоту уже истекло'}
        end

        local currentLeader = redis.call('HGET', KEYS[1], 'leaderId')
        if currentLeader == ARGV[2] then
            return {0, 'Вы уже являетесь текущим лидером'}
        end

        local currentPrice = tonumber(redis.call('HGET', KEYS[1], 'price'))
        local minStep = tonumber(redis.call('HGET', KEYS[1], 'step'))
        local bidAmount = tonumber(ARGV[1])

        local minRequired = currentPrice + minStep
        if bidAmount < minRequired then
            return {0, 'Ставка должна быть не меньше ' .. tostring(minRequired)}
        end

        redis.call('HSET', KEYS[1], 'price', ARGV[1])
        redis.call('HSET', KEYS[1], 'leaderId', ARGV[2])
        redis.call('HSET', KEYS[1], 'leaderName', ARGV[3])

        local extended = 0
        if (endTime - now) < tonumber(ARGV[5]) then
            endTime = now + tonumber(ARGV[6])
            redis.call('HSET', KEYS[1], 'endTimeUnix', tostring(endTime))
            extended = 1
        end

        return {1, tostring(bidAmount), tostring(endTime), extended}
    ";

    // Lua-скрипт для мгновенной покупки в голландском аукционе
    private const string DutchBuyLuaScript = @"
        local status = redis.call('HGET', KEYS[1], 'status')
        if status ~= 'Active' then
            return {0, 'Лот уже куплен или завершён'}
        end

        local endTime = tonumber(redis.call('HGET', KEYS[1], 'endTimeUnix'))
        local now = tonumber(ARGV[3])
        if now >= endTime then
            return {0, 'Время торгов по лоту уже истекло'}
        end

        local currentPrice = tonumber(redis.call('HGET', KEYS[1], 'price'))
        local userBalance = tonumber(ARGV[4])
        if userBalance < currentPrice then
            return {0, 'Недостаточно средств на балансе для покупки'}
        end

        redis.call('HSET', KEYS[1], 'status', 'Finished')
        redis.call('HSET', KEYS[1], 'leaderId', ARGV[1])
        redis.call('HSET', KEYS[1], 'leaderName', ARGV[2])

        return {1, tostring(currentPrice)}
    ";

    public RedisBiddingService(IConnectionMultiplexer redis)
    {
        _redis = redis.GetDatabase();
    }

    public async Task EnsureLotInitializedAsync(Lot lot)
    {
        var key = $"lot:{lot.Id}";
        if (await _redis.KeyExistsAsync(key))
            return;

        var endUnix = new DateTimeOffset(DateTime.SpecifyKind(lot.EndTime, DateTimeKind.Utc)).ToUnixTimeSeconds();

        await _redis.HashSetAsync(key, new HashEntry[]
        {
            new("price", lot.CurrentPrice.ToString(CultureInfo.InvariantCulture)),
            new("step", lot.MinBidStep.ToString(CultureInfo.InvariantCulture)),
            new("leaderId", lot.WinnerId?.ToString() ?? string.Empty),
            new("leaderName", string.Empty),
            new("endTimeUnix", endUnix.ToString()),
            new("status", lot.Status.ToString())
        });
    }

    public async Task<BidPlacementResult> PlaceBidAsync(Lot lot, Guid userId, string username, decimal amount)
    {
        await EnsureLotInitializedAsync(lot);

        var key = $"lot:{lot.Id}";
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var result = await _redis.ScriptEvaluateAsync(
            BidLuaScript,
            new RedisKey[] { key },
            new RedisValue[]
            {
                amount.ToString(CultureInfo.InvariantCulture),
                userId.ToString(),
                username,
                nowUnix,
                30,
                30
            });

        var arr = (RedisResult[]?)result;
        if (arr == null || arr.Length < 2)
            return new BidPlacementResult(false, "Внутренняя ошибка Redis", lot.CurrentPrice, lot.EndTime, false);

        if ((int)arr[0] == 0)
            return new BidPlacementResult(false, (string?)arr[1] ?? "Ошибка при размещении ставки", lot.CurrentPrice, lot.EndTime, false);

        decimal newPrice = decimal.Parse((string)arr[1]!, CultureInfo.InvariantCulture);
        long newEndUnix = long.Parse((string)arr[2]!);
        bool wasExtended = (int)arr[3] == 1;
        DateTime newEndTimeUtc = DateTimeOffset.FromUnixTimeSeconds(newEndUnix).UtcDateTime;

        return new BidPlacementResult(true, null, newPrice, newEndTimeUtc, wasExtended);
    }

    // Атомарная покупка голландского лота
    public async Task<DutchBuyResult> BuyDutchLotAsync(Lot lot, Guid userId, string username, decimal userBalance)
    {
        await EnsureLotInitializedAsync(lot);

        var key = $"lot:{lot.Id}";
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var result = await _redis.ScriptEvaluateAsync(
            DutchBuyLuaScript,
            new RedisKey[] { key },
            new RedisValue[]
            {
                userId.ToString(),
                username,
                nowUnix,
                userBalance.ToString(CultureInfo.InvariantCulture)
            });

        var arr = (RedisResult[]?)result;
        if (arr == null || arr.Length < 2)
            return new DutchBuyResult(false, "Внутренняя ошибка Redis", lot.CurrentPrice);

        if ((int)arr[0] == 0)
            return new DutchBuyResult(false, (string?)arr[1] ?? "Не удалось купить лот", lot.CurrentPrice);

        decimal soldPrice = decimal.Parse((string)arr[1]!, CultureInfo.InvariantCulture);
        return new DutchBuyResult(true, null, soldPrice);
    }

    // Обновление сниженной цены голландского лота в Redis
    public async Task SetLotPriceAsync(Lot lot, decimal newPrice)
    {
        await EnsureLotInitializedAsync(lot);
        await _redis.HashSetAsync($"lot:{lot.Id}", "price", newPrice.ToString(CultureInfo.InvariantCulture));
    }

    public async Task<(decimal Price, string? LeaderId, string? LeaderName, DateTime? EndTime)> GetLotStateAsync(Guid lotId)
    {
        var key = $"lot:{lotId}";
        if (!await _redis.KeyExistsAsync(key))
            return (0, null, null, null);

        var entries = await _redis.HashGetAllAsync(key);
        var dict = entries.ToStringDictionary();

        decimal price = dict.TryGetValue("price", out var p) ? decimal.Parse(p, CultureInfo.InvariantCulture) : 0;
        dict.TryGetValue("leaderId", out var leaderId);
        dict.TryGetValue("leaderName", out var leaderName);
        DateTime? endTime = dict.TryGetValue("endTimeUnix", out var et)
            ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(et)).UtcDateTime
            : null;

        return (price, leaderId, leaderName, endTime);
    }

    public async Task MarkLotFinishedAsync(Guid lotId)
    {
        var key = $"lot:{lotId}";
        if (await _redis.KeyExistsAsync(key))
            await _redis.HashSetAsync(key, "status", "Finished");
    }
}