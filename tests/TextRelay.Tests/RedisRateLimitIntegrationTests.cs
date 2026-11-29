using StackExchange.Redis;
using Sms.Api.RateLimiting;

namespace Sms.Infrastructure.Tests;

public sealed class RedisIntegrationFactAttribute : FactAttribute
{
    public RedisIntegrationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SMS_TEST_REDIS")))
            Skip = "Set SMS_TEST_REDIS to an isolated Redis test server.";
    }
}

[Trait("Category", "RedisIntegration")]
public sealed class RedisRateLimitIntegrationTests
{
    [RedisIntegrationFact]
    public async Task ConcurrentIncrements_AreAtomicAcrossConnections()
    {
        var endpoint = Environment.GetEnvironmentVariable("SMS_TEST_REDIS")!;
        using var first = await ConnectionMultiplexer.ConnectAsync(endpoint);
        using var second = await ConnectionMultiplexer.ConnectAsync(endpoint);
        var counters = new[] { new RedisRateLimitCounter(first), new RedisRateLimitCounter(second) };
        var database = first.GetDatabase();
        var key = $"integration:rate-limit:{Guid.NewGuid():N}";
        var other = key + ":other";
        var window = TimeSpan.FromSeconds(60);
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 64)
                .Select(i => counters[i % 2].IncrementAsync(key, window)));
            Assert.Equal(Enumerable.Range(1, 64).Select(i => (long)i), results.OrderBy(x => x));
            Assert.Equal(1L, await counters[1].IncrementAsync(other, window));
            Assert.Equal(65L, await counters[0].IncrementAsync(key, window));
            var ttl = await database.KeyTimeToLiveAsync(key);
            Assert.NotNull(ttl);
            Assert.InRange(ttl!.Value, TimeSpan.Zero, window);
            Assert.Equal(66L, await counters[1].IncrementAsync(key, TimeSpan.FromMinutes(5)));
            var nextTtl = await database.KeyTimeToLiveAsync(key);
            Assert.NotNull(nextTtl);
            Assert.True(nextTtl!.Value <= ttl.Value);
        }
        finally
        {
            await database.KeyDeleteAsync(new RedisKey[] { key, other });
        }
    }

    [RedisIntegrationFact]
    public async Task ExpiredCounter_StartsNewWindow()
    {
        using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("SMS_TEST_REDIS")!);
        var database = redis.GetDatabase();
        var counter = new RedisRateLimitCounter(redis);
        var key = $"integration:rate-limit:{Guid.NewGuid():N}";
        try
        {
            Assert.Equal(1L, await counter.IncrementAsync(key, TimeSpan.FromMilliseconds(250)));
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (await database.KeyExistsAsync(key))
            {
                Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(10), "Redis counter did not expire.");
                await Task.Delay(50);
            }
            Assert.Equal(1L, await counter.IncrementAsync(key, TimeSpan.FromSeconds(30)));
        }
        finally
        {
            await database.KeyDeleteAsync(key);
        }
    }
}
