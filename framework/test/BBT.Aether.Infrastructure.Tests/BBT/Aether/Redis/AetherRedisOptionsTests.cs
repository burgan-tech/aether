using System;
using System.Linq;
using BBT.Aether.Configurations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace BBT.Aether.Redis;

public class AetherRedisOptionsTests
{
    [Fact]
    public void Sentinel_connection_uses_the_sentinels_own_credentials()
    {
        var config = SentinelConfig(sentinelPassword: "sentinel-secret", sentinelUser: "sentinel-user");

        var options = AetherRedisServiceCollectionExtensions.BuildSentinelOptions(config);

        options.Password.ShouldBe("sentinel-secret");
        options.User.ShouldBe("sentinel-user");
        options.ServiceName.ShouldBe("mymaster");
        options.EndPoints.Select(HostPort).ShouldBe(["s-0:26379", "s-1:26379"], ignoreOrder: true);
    }

    [Fact]
    public void Master_connection_uses_the_data_nodes_credentials()
    {
        var config = SentinelConfig(sentinelPassword: "sentinel-secret", sentinelUser: "sentinel-user");

        var options = AetherRedisServiceCollectionExtensions.BuildSentinelMasterOptions(config);

        options.Password.ShouldBe("redis-secret");
        options.User.ShouldBe("app-user");
        options.ServiceName.ShouldBe("mymaster");
        options.DefaultDatabase.ShouldBe(2);
    }

    [Fact]
    public void Sentinel_credentials_fall_back_to_the_data_nodes_when_not_set()
    {
        // Before this change the Sentinels were always reached with Redis:Password; an unchanged
        // configuration must keep doing exactly that.
        var config = SentinelConfig(sentinelPassword: "", sentinelUser: "");

        var options = AetherRedisServiceCollectionExtensions.BuildSentinelOptions(config);

        options.Password.ShouldBe("redis-secret");
        options.User.ShouldBe("app-user");
    }

    [Fact]
    public void Empty_user_and_password_are_not_sent()
    {
        var config = new RedisConfiguration { Mode = "Standalone", Password = "", User = "" };
        config.Standalone.EndPoints.Add("localhost:6379");

        var options = AetherRedisServiceCollectionExtensions.BuildOptions(config);

        options.Password.ShouldBeNull();
        options.User.ShouldBeNull();
        HostPort(options.EndPoints.Single()).ShouldBe("localhost:6379");
    }

    [Fact]
    public void Sentinel_mode_without_a_master_name_fails_with_a_clear_message()
    {
        var config = new RedisConfiguration { Mode = "Sentinel" };
        config.Sentinel.Sentinels.Add("s-0:26379");

        var ex = Should.Throw<ArgumentException>(() => AetherRedisServiceCollectionExtensions.BuildSentinelOptions(config));

        ex.Message.ShouldContain("Redis:Sentinel:Masters");
    }

    private static string HostPort(System.Net.EndPoint endPoint) => endPoint switch
    {
        System.Net.DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
        _ => endPoint.ToString() ?? string.Empty
    };

    private static RedisConfiguration SentinelConfig(string sentinelPassword, string sentinelUser)
    {
        var config = new RedisConfiguration
        {
            Mode = "Sentinel",
            Password = "redis-secret",
            User = "app-user",
            DefaultDatabase = 2,
        };
        config.Sentinel.Masters.Add("mymaster");
        config.Sentinel.Sentinels.Add("s-0:26379");
        config.Sentinel.Sentinels.Add("s-1:26379");
        config.Sentinel.Password = sentinelPassword;
        config.Sentinel.User = sentinelUser;
        return config;
    }
}
