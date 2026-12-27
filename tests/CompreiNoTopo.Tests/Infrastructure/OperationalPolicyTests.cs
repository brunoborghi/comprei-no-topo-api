using System.Net;
using System.Text;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class OperationalPolicyTests
{
    [Theory]
    [InlineData("127.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.2")]
    [InlineData("192.168.0.8")]
    [InlineData("172.16.10.10")]
    [InlineData("192.0.2.5")]
    [InlineData("198.51.100.5")]
    [InlineData("203.0.113.1")]
    [InlineData("100.64.1.1")]
    [InlineData("224.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002::1")]
    [InlineData("3fff::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    public void RejectsLocalAddresses(string ip) =>
        Assert.False(LogoPolicy.Public(IPAddress.Parse(ip)));

    [Fact]
    public void LogoTransportIsBoundToKnownHttpsDestinations()
    {
        using var handler = LogoPolicy.Transport();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
        Assert.True(LogoPolicy.Allowed(new Uri("https://icons.brapi.dev/icons/a.svg")));
        Assert.False(LogoPolicy.Allowed(new Uri("http://icons.brapi.dev/a")));
        Assert.False(LogoPolicy.Allowed(new Uri("https://icons.brapi.dev.evil.example/a")));
        Assert.False(LogoPolicy.Allowed(new Uri("https://user@icons.brapi.dev/a")));
        Assert.False(LogoPolicy.Allowed(new Uri("https://icons.brapi.dev:8443/a")));
        Assert.False(LogoPolicy.Allowed(new Uri("https://169.254.169.254/")));
        Assert.True(LogoPolicy.Public(IPAddress.Parse("8.8.8.8")));
        Assert.True(LogoPolicy.Public(IPAddress.Parse("2001:4860:4860::8888")));
    }

    [Theory]
    [InlineData("<script/>")]
    [InlineData("<g oNLoad='x'/>")]
    [InlineData("<foreignObject/>")]
    [InlineData("<use href='java&#115;cript:x'/>")]
    [InlineData("<animate attributeName='href'/>")]
    [InlineData("<image href='https://example.org'/>")]
    [InlineData("<path style='fill:url(https://example.org)'/>")]
    [InlineData("<g xml:base='https://example.org/'><use href='#local'/></g>")]
    [InlineData("<path style='background-image:image-set(&quot;https://example.org/x&quot; 1x)'/>")]
    [InlineData("<use xmlns:xlink='http://www.w3.org/1999/xlink' xlink:href='//example.org/a'/>")]
    public void ActiveSvgIsRejected(string input) =>
        Assert.Null(LogoPolicy.Svg(Encoding.UTF8.GetBytes($"<svg>{input}</svg>")));

    [Fact]
    public void StaticSvgPreservesArtworkAndAddsViewBox()
    {
        var bytes = LogoPolicy.Svg("<svg width='12' height='24'><path fill='#fff' d='M0 0'/></svg>"u8.ToArray());
        Assert.NotNull(bytes);
        Assert.Contains("viewBox=\"0 0 12 24\"", Encoding.UTF8.GetString(bytes));
        Assert.Null(LogoPolicy.Svg("<!DOCTYPE svg><svg/>"u8.ToArray()));
    }

    [Fact]
    public void BoundedCacheAccountsForEachEntry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1 });
        cache.Store("one", 1, TimeSpan.FromMinutes(1));
        cache.Store("two", 2, DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.False(cache.TryGetValue("two", out _));
        Assert.InRange(cache.Count, 0, 1);
    }
}
