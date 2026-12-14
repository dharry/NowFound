using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using NowFound.Web.Security;

namespace NowFound.UnitTests;

public sealed class ForwardedHeadersSetupTests
{
    private static ForwardedHeadersOptions Apply(string?[]? proxies, string?[]? networks)
    {
        var options = new ForwardedHeadersOptions();
        ForwardedHeadersSetup.Apply(options, proxies, networks);
        return options;
    }

    [Fact]
    public void NothingConfigured_DisablesForwardedHeaders()
    {
        Assert.Equal(ForwardedHeaders.None, Apply(null, null).ForwardedHeaders);
        Assert.Equal(ForwardedHeaders.None, Apply([], []).ForwardedHeaders);
    }

    [Fact]
    public void BlankValuesOnly_DisableForwardedHeaders()
    {
        Assert.Equal(ForwardedHeaders.None, Apply(["", "  ", null], [" "]).ForwardedHeaders);
    }

    [Fact]
    public void ValidValues_EnableForwardedHeadersWithOnlyThoseSources()
    {
        var options = Apply([" 198.51.100.1 ", ""], ["10.0.0.0/8"]);

        Assert.Equal(ForwardedHeaders.All, options.ForwardedHeaders);
        Assert.Equal([System.Net.IPAddress.Parse("198.51.100.1")], options.KnownProxies);
        Assert.Equal([System.Net.IPNetwork.Parse("10.0.0.0/8")], options.KnownIPNetworks);
    }

    [Theory]
    [InlineData("not-an-ip", ForwardedHeadersSetup.ProxiesKey + ":0")]
    [InlineData("10.0.0.0/8", ForwardedHeadersSetup.ProxiesKey + ":0")]
    public void InvalidProxy_FailsAndNamesTheSetting(string value, string expectedKey)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply([value], null));

        Assert.Contains(expectedKey, ex.Message);
        Assert.Contains(value, ex.Message);
    }

    [Fact]
    public void InvalidNetwork_FailsAndNamesTheSetting()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply(null, ["10.0.0.0/99"]));

        Assert.Contains(ForwardedHeadersSetup.NetworksKey + ":0", ex.Message);
    }

    [Fact]
    public void ValidAndInvalidMixed_Fails_InsteadOfTrustingOnlyTheValidOnes()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply(["198.51.100.1", "bad"], ["10.0.0.0/8"]));

        Assert.Contains(ForwardedHeadersSetup.ProxiesKey + ":1", ex.Message);
    }
}
