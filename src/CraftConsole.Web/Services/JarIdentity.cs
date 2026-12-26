using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CraftConsole.Web.Services;

/// <summary>
/// The names a server knows a jar by: Fabric's mod id, Forge/NeoForge's modId, or a plugin's
/// name. Two jars sharing one are the same mod whatever their file names are or wherever they
/// came from, and a server loading both may refuse to start.
/// </summary>
internal static partial class JarIdentity
{
    [GeneratedRegex("""^\s*modId\s*=\s*["']([^"']+)["']""", RegexOptions.Multiline)]
    private static partial Regex TomlModId();

    [GeneratedRegex("""^name:\s*["']?([^"'#\r\n]+)""", RegexOptions.Multiline)]
    private static partial Regex YamlName();

    /// <summary>Empty when the file isn't a readable jar or doesn't say what it is.</summary>
    public static HashSet<string> Read(string jarPath)
    {
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);

            if (Text(zip, "fabric.mod.json") is { } fabric && FabricId(fabric) is { } fabricId) ids.Add(fabricId);

            foreach (var name in new[] { "META-INF/neoforge.mods.toml", "META-INF/mods.toml" })
            {
                // Dependencies have a modId too, so only the [[mods]] tables count.
                foreach (var table in (Text(zip, name) ?? "").Split("[[").Where(t => t.StartsWith("mods]]")))
                    if (TomlModId().Match(table) is { Success: true } m) ids.Add(m.Groups[1].Value);
            }

            foreach (var name in new[] { "paper-plugin.yml", "plugin.yml" })
                if (YamlName().Match(Text(zip, name) ?? "") is { Success: true } m) ids.Add(m.Groups[1].Value.Trim());
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Not a jar we can read — nothing to compare.
        }
        return ids;
    }

    private static string? FabricId(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return d.RootElement.ValueKind == JsonValueKind.Object
                && d.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(ZipArchive zip, string entryName)
    {
        if (zip.GetEntry(entryName) is not { } entry) return null;
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }
}
