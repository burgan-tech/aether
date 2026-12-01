using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace BBT.Aether.DistributedCache.Redis;

public class RedisDistributedCacheServiceTests
{
    private const string Key = "product:1";

    private readonly IConnectionMultiplexer _redis = Substitute.For<IConnectionMultiplexer>();
    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly RedisDistributedCacheService _sut;

    public RedisDistributedCacheServiceTests()
    {
        _redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(_database);
        _sut = new RedisDistributedCacheService(_redis, Substitute.For<ILogger<RedisDistributedCacheService>>());
    }

    [Fact]
    public async Task SetAsync_AbsoluteExpirationInThePast_SkipsTheWrite()
    {
        await _sut.SetAsync(Key, new CachedPayload("v"),
            DistributedCacheEntryOptions.WithAbsoluteExpiration(DateTimeOffset.UtcNow.AddSeconds(-5)));

        await _database.DidNotReceiveWithAnyArgs().StringSetAsync(default, default, default(TimeSpan?), default, default, default);
    }

    [Fact]
    public async Task SetAsync_ZeroSlidingExpiration_SkipsTheWrite()
    {
        await _sut.SetAsync(Key, new CachedPayload("v"),
            DistributedCacheEntryOptions.WithSlidingExpiration(TimeSpan.Zero));

        await _database.DidNotReceiveWithAnyArgs().StringSetAsync(default, default, default(TimeSpan?), default, default, default);
    }

    [Fact]
    public async Task SetAsync_FutureAbsoluteExpiration_WritesWithAPositiveExpiry()
    {
        await _sut.SetAsync(Key, new CachedPayload("v"),
            DistributedCacheEntryOptions.WithAbsoluteExpiration(DateTimeOffset.UtcNow.AddMinutes(5)));

        await _database.Received(1).StringSetAsync(
            Key,
            Arg.Any<RedisValue>(),
            Arg.Is<TimeSpan?>(e => e.HasValue && e.Value > TimeSpan.Zero),
            false,
            Arg.Any<When>(),
            Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task SetAsync_NoOptions_WritesWithoutExpiry()
    {
        await _sut.SetAsync(Key, new CachedPayload("v"));

        await _database.Received(1).StringSetAsync(
            Key, Arg.Any<RedisValue>(), null, false, Arg.Any<When>(), Arg.Any<CommandFlags>());
    }

    public sealed record CachedPayload(string Value);
}
