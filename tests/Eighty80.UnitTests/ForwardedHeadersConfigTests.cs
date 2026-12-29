using System.Net;
using Eighty80.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eighty80.UnitTests;

public sealed class ForwardedHeadersConfigTests
{
    private static async Task<DefaultHttpContext> RunMiddlewareAsync(
        string? trustedProxyNetworks,
        IPAddress remoteIp,
        string forwardedFor,
        string forwardedProto)
    {
        var options = new ForwardedHeadersOptions();
        ForwardedHeadersConfigurator.Configure(options, trustedProxyNetworks);

        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask,
            NullLoggerFactory.Instance,
            Options.Create(options));

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;

        await middleware.Invoke(context);
        return context;
    }

    [Fact]
    public async Task ConfiguredCidr_AcceptsForwardedForAndProto_FromMatchingProxy()
    {
        var ctx = await RunMiddlewareAsync(
            "172.16.0.0/12",
            IPAddress.Parse("172.18.0.1"),
            "203.0.113.42",
            "https");

        Assert.Equal(IPAddress.Parse("203.0.113.42"), ctx.Connection.RemoteIpAddress);
        Assert.Equal("https", ctx.Request.Scheme);
    }

    [Fact]
    public async Task ConfiguredCidr_IgnoresSpoofedHeaders_FromUntrustedRemoteIp()
    {
        var ctx = await RunMiddlewareAsync(
            "172.16.0.0/12",
            IPAddress.Parse("198.51.100.9"),
            "203.0.113.42",
            "https");

        Assert.Equal(IPAddress.Parse("198.51.100.9"), ctx.Connection.RemoteIpAddress);
        Assert.Equal("http", ctx.Request.Scheme);
    }

    [Fact]
    public async Task UnsetTrustedProxyNetworks_IgnoresBridgeIp_AndAcceptsLoopback()
    {
        var fromBridge = await RunMiddlewareAsync(
            null,
            IPAddress.Parse("172.18.0.1"),
            "203.0.113.42",
            "https");

        Assert.Equal(IPAddress.Parse("172.18.0.1"), fromBridge.Connection.RemoteIpAddress);
        Assert.Equal("http", fromBridge.Request.Scheme);

        var fromLoopback = await RunMiddlewareAsync(
            "",
            IPAddress.Loopback,
            "203.0.113.42",
            "https");

        Assert.Equal(IPAddress.Parse("203.0.113.42"), fromLoopback.Connection.RemoteIpAddress);
        Assert.Equal("https", fromLoopback.Request.Scheme);
    }

    [Fact]
    public async Task SingleIpEntry_PopulatesKnownProxies_AndParsesHeaders()
    {
        var ctx = await RunMiddlewareAsync(
            "172.18.0.1",
            IPAddress.Parse("172.18.0.1"),
            "203.0.113.77",
            "https");

        Assert.Equal(IPAddress.Parse("203.0.113.77"), ctx.Connection.RemoteIpAddress);
        Assert.Equal("https", ctx.Request.Scheme);
    }

    [Fact]
    public void InvalidEntry_ThrowsInvalidOperationException()
    {
        var options = new ForwardedHeadersOptions();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ForwardedHeadersConfigurator.Configure(options, "not-a-cidr"));

        Assert.Contains("not-a-cidr", ex.Message);
    }

    [Fact]
    public async Task DefaultDualStackCidrs_AcceptIpv4MappedIpv6DockerBridgeProxy()
    {
        const string dualStack = "172.16.0.0/12,10.0.0.0/8,192.168.0.0/16,::ffff:172.16.0.0/108,::ffff:10.0.0.0/104,::ffff:192.168.0.0/112";
        var ctx = await RunMiddlewareAsync(
            dualStack,
            IPAddress.Parse("::ffff:172.18.0.1"),
            "203.0.113.55",
            "https");

        Assert.Equal(IPAddress.Parse("203.0.113.55"), ctx.Connection.RemoteIpAddress);
        Assert.Equal("https", ctx.Request.Scheme);
    }
}
