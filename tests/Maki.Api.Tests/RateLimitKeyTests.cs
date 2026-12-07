using System.Net;
using Maki.Api.Auth;

namespace Maki.Api.Tests;

public class RateLimitKeyTests
{
    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("::ffff:192.168.1.20", "192.168.1.20")]
    [InlineData("::1", "::1")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    public void Buckets_addresses(string? address, string expected) =>
        Assert.Equal(expected, AuthServiceCollectionExtensions.RateLimitKey(address is null ? null : IPAddress.Parse(address)));
}
