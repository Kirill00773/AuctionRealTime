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

public class RedisBiddingService
{
    private readonly IDatabase _redis;

    // Lua-скрипт для атомарной проверки и фиксации ставки внутри Redis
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

        -- Фиксируем новую ставку и лидера
        redis.call('HSET', KEYS[1], 'price', ARGV[1])
        redis.call('HSET', KEYS[1], 'leaderId', ARGV[2])
        redis.call('HSET', KEYS[1], 'leaderName', ARGV[3])

        -- Анти-снайпинг: если до конца меньше 30 сек, продлеваем на 30 сек
        local extended = 0
        if (endTime - now) < tonumber(ARGV[5]) then
            endTime = now + tonumber(ARGV[6])
            redis.call('HSET', KEYS[1], 'endTimeUnix', tostring(endTime))
            extended = 1
        end

        return {1, tostring(bidAmount), tostring(endTime), extended}
    ";

    public RedisBiddingService(IConnectionMultiplexer redis)
    {
        _redis = redis.GetDatabase();
    }

    // Загружаем данные лота в оперативную память Redis, если их там ещё нет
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

    // Попытка сделать ставку через атомарный Lua-скрипт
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
                30, // Порог анти-снайпинга: 30 секунд
                30  // Продление: +30 секунд
            });

        var arr = (RedisResult[]?)result;
        if (arr == null || arr.Length < 2)
            return new BidPlacementResult(false, "Внутренняя ошибка Redis", lot.CurrentPrice, lot.EndTime, false);

        int success = (int)arr[0];
        if (success == 0)
        {
            string errorMsg = (string?)arr[1] ?? "Ошибка при размещении ставки";
            return new BidPlacementResult(false, errorMsg, lot.CurrentPrice, lot.EndTime, false);
        }

        decimal newPrice = decimal.Parse((string)arr[1]!, CultureInfo.InvariantCulture);
        long newEndUnix = long.Parse((string)arr[2]!);
        bool wasExtended = (int)arr[3] == 1;
        DateTime newEndTimeUtc = DateTimeOffset.FromUnixTimeSeconds(newEndUnix).UtcDateTime;

        return new BidPlacementResult(true, null, newPrice, newEndTimeUtc, wasExtended);
    }

    // Получить актуального лидера и состояние из Redis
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

    // Закрыть лот в Redis
    public async Task MarkLotFinishedAsync(Guid lotId)
    {
        var key = $"lot:{lotId}";
        if (await _redis.KeyExistsAsync(key))
        {
            await _redis.HashSetAsync(key, "status", "Finished");
        }
    }
}