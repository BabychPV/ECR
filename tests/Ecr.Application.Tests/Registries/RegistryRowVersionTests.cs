// tests/Ecr.Application.Tests/Registries/RegistryRowVersionTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Registries.Rows;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>The version of a record (<c>D-166</c>, F405): what a page was given has to be read back as the same version.</summary>
public sealed class RegistryRowVersionTests
{
    private static readonly DateTime Since = new(2026, 9, 27, 14, 3, 11, 457, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void A_version_is_read_back_and_only_its_number_tells_it_from_another()
    {
        var version = new RegistryRowStamp(2001, Since);

        Assert.True(RegistryRowVersion.TryDecode(RegistryRowVersion.Encode(version), out var decoded));

        Assert.Equal(2001, decoded.Number);
        Assert.Equal(Since, decoded.SinceUtc);
        Assert.Equal(DateTimeKind.Utc, decoded.SinceUtc.Kind);
        Assert.Equal(version, decoded);
        Assert.NotEqual(version, new RegistryRowStamp(2002, Since));
        Assert.Equal(version, new RegistryRowStamp(2001, Since.AddMilliseconds(1)));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    [InlineData("AAAAAAAAAAAAAAAA")]
    [InlineData("//////////8=")]
    [InlineData("CN6KEFvzwAA=")]
    [InlineData("AAAAAAAAAAAI3ooQW/PAAA==")]
    [InlineData("AAAAAAAAB9F//////////w==")]
    public void Чужий_рядок_не_є_версією(string? version)
        => Assert.False(RegistryRowVersion.TryDecode(version, out _));
}
