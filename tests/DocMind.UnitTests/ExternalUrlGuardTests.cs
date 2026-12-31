using System.Net;
using DocMind.Application.Services;

namespace DocMind.UnitTests;

public sealed class ExternalUrlGuardTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("93.184.216.34", false)]
    [InlineData("1.1.1.1", false)]
    public void IsBlockedIpAddress_ClassifiesInternalAndPublicIpsAccurately(string ip, bool expectedBlocked)
    {
        var parsed = IPAddress.Parse(ip);
        Assert.Equal(expectedBlocked, ExternalUrlGuard.IsBlockedIpAddress(parsed));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("api.localhost", true)]
    [InlineData("printer.local", true)]
    [InlineData("metadata.google.internal", true)]
    [InlineData("docs.example.com", false)]
    public void IsForbiddenHostName_BlocksInternalHostnames(string host, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, ExternalUrlGuard.IsForbiddenHostName(host));
    }
}
