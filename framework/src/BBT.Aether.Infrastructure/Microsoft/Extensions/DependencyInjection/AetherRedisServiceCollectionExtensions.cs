using System;
using System.Collections.Generic;
using BBT.Aether.Configurations;
using Microsoft.Extensions.Configuration;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

public static class AetherRedisServiceCollectionExtensions
{
    public static IServiceCollection AddRedis(this IServiceCollection services)
    {
        var configuration = services.GetConfiguration();
        var redisConfig = configuration.GetSection("Redis").Get<RedisConfiguration>();

        if (redisConfig == null)
        {
            throw new ArgumentNullException($"{nameof(RedisConfiguration)} not found in configuration.");
        }

        if (string.Equals(redisConfig.Mode, "sentinel", StringComparison.OrdinalIgnoreCase))
        {
            // Two steps, so the Sentinels and the data nodes can each carry their own credentials:
            // connect to the Sentinels with theirs, then ask them for the master and connect to it with
            // the data nodes'. The single-step form (ServiceName on one ConfigurationOptions) sends the
            // same password to both, which fails wherever the Sentinels have a requirepass of their own.
            var sentinel = ConnectionMultiplexer.SentinelConnect(BuildSentinelOptions(redisConfig));
            var master = sentinel.GetSentinelMasterConnection(BuildSentinelMasterOptions(redisConfig));

            // The Sentinel connection follows failovers for the master connection; it must live as long
            // as the master connection does, and be disposed with the container.
            services.AddSingleton(new RedisSentinelConnection(sentinel));
            services.AddSingleton<IConnectionMultiplexer>(master);
            return services;
        }

        var multiplexer = ConnectionMultiplexer.Connect(BuildOptions(redisConfig));
        services.AddSingleton<IConnectionMultiplexer>(multiplexer);
        return services;
    }

    /// <summary>
    /// Options for the Standalone and Cluster modes.
    /// </summary>
    internal static ConfigurationOptions BuildOptions(RedisConfiguration redisConfig)
    {
        var configurationOptions = BuildCommonOptions(redisConfig);

        switch (redisConfig.Mode.ToLower())
        {
            case "standalone":
                foreach (var endpoint in redisConfig.Standalone.EndPoints)
                {
                    configurationOptions.EndPoints.Add(endpoint);
                }

                break;

            case "cluster":
                configurationOptions.CommandMap = CommandMap.Create(new HashSet<string> { "PING" }, false);
                foreach (var endpoint in redisConfig.Cluster.EndPoints)
                {
                    configurationOptions.EndPoints.Add(endpoint);
                }

                break;

            default:
                throw new ArgumentException($"Unsupported Redis mode: {redisConfig.Mode}");
        }

        return configurationOptions;
    }

    /// <summary>
    /// Options for the connection to the Sentinel processes: their endpoints and their own credentials
    /// (<see cref="SentinelConfig.Password"/> / <see cref="SentinelConfig.User"/>, falling back to the data
    /// nodes' when empty).
    /// </summary>
    internal static ConfigurationOptions BuildSentinelOptions(RedisConfiguration redisConfig)
    {
        if (redisConfig.Sentinel.Masters.Count == 0)
        {
            throw new ArgumentException("Redis Sentinel mode requires at least one entry in Redis:Sentinel:Masters.");
        }

        var options = new ConfigurationOptions
        {
            ServiceName = redisConfig.Sentinel.Masters[0],
            CommandMap = CommandMap.Sentinel,
            TieBreaker = "",
            Password = FirstNonEmpty(redisConfig.Sentinel.Password, redisConfig.Password),
            User = FirstNonEmpty(redisConfig.Sentinel.User, redisConfig.User),
            Ssl = redisConfig.Ssl,
            ConnectTimeout = redisConfig.ConnectionTimeout,
            AbortOnConnectFail = false
        };

        foreach (var sentinel in redisConfig.Sentinel.Sentinels)
        {
            options.EndPoints.Add(sentinel);
        }

        return options;
    }

    /// <summary>
    /// Options for the master the Sentinels report: the service name and the data nodes' credentials.
    /// </summary>
    internal static ConfigurationOptions BuildSentinelMasterOptions(RedisConfiguration redisConfig)
    {
        var options = BuildCommonOptions(redisConfig);
        options.ServiceName = redisConfig.Sentinel.Masters[0];
        options.TieBreaker = "";
        return options;
    }

    private static ConfigurationOptions BuildCommonOptions(RedisConfiguration redisConfig) => new()
    {
        DefaultDatabase = redisConfig.DefaultDatabase,
        Password = NullIfEmpty(redisConfig.Password),
        User = NullIfEmpty(redisConfig.User),
        Ssl = redisConfig.Ssl,
        ConnectTimeout = redisConfig.ConnectionTimeout,
        AbortOnConnectFail = false
    };

    private static string? FirstNonEmpty(string? preferred, string? fallback) =>
        !string.IsNullOrEmpty(preferred) ? preferred : NullIfEmpty(fallback);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

/// <summary>
/// Holds the Sentinel connection behind a Sentinel-mode <see cref="IConnectionMultiplexer"/>, so it lives
/// (and keeps following failovers) as long as the container and is disposed with it.
/// </summary>
public sealed class RedisSentinelConnection(IConnectionMultiplexer connection) : IDisposable
{
    /// <summary>The connection to the Sentinel processes.</summary>
    public IConnectionMultiplexer Connection { get; } = connection;

    /// <inheritdoc />
    public void Dispose() => Connection.Dispose();
}
