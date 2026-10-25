using CoralBridge.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CoralBridge.Service.Tests;

public class ServiceConfigurationTests
{
    [Fact]
    public void DefaultDeploymentRemainsCompatible()
    {
        var options = new ServiceOptions();
        options.Validate();
        Assert.Equal("0.0.0.0", options.BindAddress);
        Assert.Equal(5555, options.Port);
        Assert.False(options.RequireEdgeTpu);
        Assert.Equal(0.45f, options.DefaultConfidence);
    }

    [Fact]
    public void CommandLineOverridesDeploymentForStagedService()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CoralBridge:Port"] = "5555",
                ["CoralBridge:BindAddress"] = "0.0.0.0",
                ["CoralBridge:RequireEdgeTpu"] = "false"
            })
            .AddCommandLine(["--CoralBridge:Port=5556", "--CoralBridge:BindAddress=127.0.0.1", "--CoralBridge:RequireEdgeTpu=true"])
            .Build();
        var options = config.GetSection("CoralBridge").Get<ServiceOptions>()!;
        options.Validate();
        Assert.Equal(5556, options.Port);
        Assert.Equal("127.0.0.1", options.BindAddress);
        Assert.True(options.RequireEdgeTpu);
    }

    [Fact]
    public void UnsafeResourceConfigurationFailsAtStartup()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { MaxConcurrentRequests = 5 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { QueueTimeoutMs = 251 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { MaxImagePixels = 16_000_001 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { DefaultConfidence = float.NaN }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { BindAddress = "https://example.com" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { Port = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServiceOptions { BodyReadTimeoutMs = 0 }.Validate());
    }
}
