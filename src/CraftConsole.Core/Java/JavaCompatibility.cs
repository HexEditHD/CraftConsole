using CraftConsole.Core.Models;

namespace CraftConsole.Core.Java;

/// <summary>
/// The Java major versions a server runs on. <paramref name="MaxMajor"/> is null when newer
/// Java is expected to keep working.
/// </summary>
public record JavaRequirement(int MinMajor, int? MaxMajor, int RecommendedMajor)
{
    public bool Allows(int major) => major >= MinMajor && (MaxMajor is null || major <= MaxMajor);
}

/// <summary>
/// Maps a server type and version to the Java versions it runs on.
///
/// Minimums are Mojang's. Recommended versions follow PaperMC's table. No project publishes
/// firm maximums, so plugin and mod platforms are deliberately capped at the recommended
/// version, while Vanilla and Fabric accept newer Java from 1.17 on.
/// </summary>
public static class JavaCompatibility
{
    /// <returns>Null when the version string can't be interpreted, e.g. a weekly snapshot.</returns>
    public static JavaRequirement? For(ServerType type, string? version)
    {
        if (ParseMinecraftVersion(type, version) is not { } mc) return null;

        var (major, minor, patch) = mc;

        // Year-based numbering (26.1 onwards).
        if (major >= 26) return Modern(type, min: 25, recommended: 25);

        if (minor >= 21 || (minor == 20 && patch >= 5)) return Modern(type, min: 21, recommended: 21);

        // Mod loaders stay on 17 here; plugin servers are also recommended 21.
        if (minor == 20)
            return Modern(type, min: 17, recommended: type is ServerType.Forge or ServerType.NeoForge ? 17 : 21);

        if (minor >= 18) return Modern(type, min: 17, recommended: 17);
        if (minor == 17) return Modern(type, min: 16, recommended: 17);

        // Before 1.17, newer Java commonly breaks things, so every type is capped.
        if (type is ServerType.Forge or ServerType.NeoForge || minor <= 11)
            return new JavaRequirement(8, 8, 8);

        return minor == 16 && patch >= 5
            ? new JavaRequirement(8, 16, 16)
            : new JavaRequirement(8, 11, 11);
    }

    private static JavaRequirement Modern(ServerType type, int min, int recommended)
        => new(min, type is ServerType.Vanilla or ServerType.Fabric ? null : recommended, recommended);

    private static (int Major, int Minor, int Patch)? ParseMinecraftVersion(ServerType type, string? version)
    {
        // Drops "-rc1", "-pre2", "-beta" and the like.
        var parts = (version ?? "").Trim().Split('-')[0].Split('.');
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], out var first) || !int.TryParse(parts[1], out var second)) return null;
        var third = parts.Length > 2 && int.TryParse(parts[2], out var t) ? t : 0;

        if (first == 1) return (1, second, third);

        // NeoForge's own numbering drops the leading "1.": 21.1.248 is for Minecraft 1.21.1.
        if (type == ServerType.NeoForge && first is >= 20 and <= 25) return (1, first, second);

        // The upper bound keeps loader build numbers (e.g. 47.1.0) from reading as a year.
        return first is >= 26 and <= 40 ? (first, second, third) : null;
    }
}
