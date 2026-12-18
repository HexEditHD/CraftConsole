using CraftConsole.Core.Java;
using CraftConsole.Core.Models;
using Xunit;

namespace CraftConsole.Tests.Java;

public class JavaCompatibilityTests
{
    [Theory]
    [InlineData(ServerType.Paper, "26.1", 25, 25)]
    [InlineData(ServerType.Paper, "1.21.4", 21, 21)]
    [InlineData(ServerType.Paper, "1.20.6", 21, 21)]
    [InlineData(ServerType.Paper, "1.20.4", 17, 21)]
    [InlineData(ServerType.Forge, "1.20.1", 17, 17)]
    [InlineData(ServerType.Paper, "1.18.2", 17, 17)]
    [InlineData(ServerType.Paper, "1.17.1", 16, 17)]
    [InlineData(ServerType.Paper, "1.16.5", 8, 16)]
    [InlineData(ServerType.Paper, "1.16.4", 8, 11)]
    [InlineData(ServerType.Paper, "1.8.8", 8, 8)]
    [InlineData(ServerType.Forge, "1.16.5", 8, 8)]
    [InlineData(ServerType.Paper, "1.21.4-rc1", 21, 21)]
    [InlineData(ServerType.NeoForge, "21.1.248", 21, 21)]
    [InlineData(ServerType.NeoForge, "20.4.237", 17, 17)]
    [InlineData(ServerType.NeoForge, "26.2.0.45-beta", 25, 25)]
    public void Returns_the_supported_range(ServerType type, string version, int min, int max)
    {
        var requirement = JavaCompatibility.For(type, version);

        Assert.NotNull(requirement);
        Assert.Equal(min, requirement.MinMajor);
        Assert.Equal(max, requirement.MaxMajor);
        Assert.True(requirement.Allows(requirement.RecommendedMajor));
    }

    [Theory]
    [InlineData(ServerType.Vanilla)]
    [InlineData(ServerType.Fabric)]
    public void Vanilla_and_Fabric_accept_newer_Java_from_1_17(ServerType type)
    {
        var requirement = JavaCompatibility.For(type, "1.18.2")!;

        Assert.False(requirement.Allows(16));
        Assert.True(requirement.Allows(25));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("24w14a")]
    [InlineData("latest")]
    [InlineData("47.1.0")]
    public void Unreadable_versions_have_no_requirement(string? version)
        => Assert.Null(JavaCompatibility.For(ServerType.Paper, version));
}
