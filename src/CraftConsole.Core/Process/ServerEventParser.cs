using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using CraftConsole.Core.Models;
using CraftConsole.Core.Players;

namespace CraftConsole.Core.Process;

/// <summary>
/// Extracts typed server events from parsed console entries.
/// </summary>
public static class ServerEventParser
{
    // Paper/Spigot: "Steve[/192.168.1.5:51234] logged in with entity id …"
    // ip group uses .+ to handle both IPv4 (127.0.0.1) and IPv6 (::1 / 0:0:0:0:0:0:0:1)
    private static readonly Regex PlayerLogin = new(
        @"^(?<name>\w+)\[/(?<ip>.+):\d+\] logged in", RegexOptions.Compiled);
    // \s*$ instead of $ so trailing \r or spaces don't break the match
    // Minecraft 26.x prefixes these two with "System chat: ".
    private static readonly Regex PlayerJoin  = new(@"^(?:System chat: )?(?<name>\w+) joined the game\s*$", RegexOptions.Compiled);
    private static readonly Regex PlayerLeave = new(@"^(?:System chat: )?(?<name>\w+) left the game\s*$",  RegexOptions.Compiled);
    private static readonly Regex PlayerChat  = new(@"^<(?<name>\w+)> (?<msg>.+)$", RegexOptions.Compiled);
    // Anchored. Unanchored, a player chatting "Done (1.0s)!" flipped a Starting
    // server to Running; the same trick faked overload warnings.
    private static readonly Regex ServerReady = new(@"^Done \(\d+[.,]\d+s\)!", RegexOptions.Compiled);
    // A join refused by the whitelist. Paper/Vanilla log it twice, as
    // "Disconnecting Steve (/1.2.3.4:5): You are not white-listed on this server!"
    // and "Steve (/1.2.3.4:5) lost connection: <same reason>" — both are matched so
    // either alone is enough; ServerSupervisor collapses the pair into one. Anchored,
    // and checked after chat, so a player typing the sentence can't fake it.
    private static readonly Regex NotWhitelisted = new(
        @"^(?:Disconnecting (?<name>\w+) \([^)]*\)|(?<name>\w+) \([^)]*\) lost connection): You are not white-?listed on this server!?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Overloaded  = new(@"^Can't keep up! Is the server overloaded\? Running (?<ms>[\d.,]+)ms", RegexOptions.Compiled);

    // The bracketed groups a line starts with. Forge and NeoForge have more of them than
    // ConsoleOutputParser knows. Only at the start: what follows can be a player's chat, and
    // looking for the last "]: " let them write "x]: Alice joined the game".
    private static readonly Regex LinePrefix = new(@"^[\d:.,TZ -]*(?:\[[^\]]*\]+\s*)+:\s", RegexOptions.Compiled);

    private static readonly Regex WorldSaved = new(@"^(?:System chat: )?Saved the (?:game|world)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>What was logged, without the time, thread and logger in front.</summary>
    private static string MessageOf(ConsoleEntry entry)
        => (entry.Level == ConsoleEntryLevel.Unknown ? LinePrefix.Replace(entry.Message, "") : entry.Message).Trim();

    /// <summary>The server confirming a save, as opposed to a player saying so in chat.</summary>
    public static bool IsWorldSaved(ConsoleEntry entry) => WorldSaved.IsMatch(MessageOf(entry));

    public static ServerEvent? TryParse(ConsoleEntry entry)
    {
        var msg = MessageOf(entry);

        if (PlayerLogin.Match(msg) is { Success: true } login)
        {
            var capturedIp = login.Groups["ip"].Value;
            return new PlayerJoinedEvent(new Player
            {
                Username  = login.Groups["name"].Value,
                // Not just a format nicety: this value flows straight into an
                // outbound geo-lookup URL, so an unparsable capture must not
                // pass through as if it were a real address.
                IpAddress = IPAddress.TryParse(capturedIp, out _) ? capturedIp : null,
            });
        }

        if (PlayerJoin.Match(msg) is { Success: true } join)
            return new PlayerJoinedEvent(new Player { Username = join.Groups["name"].Value });

        if (PlayerLeave.Match(msg) is { Success: true } leave)
            return new PlayerLeftEvent(leave.Groups["name"].Value);

        // Checked before the server-state patterns below so a chat line can never be
        // mistaken for server output.
        if (PlayerChat.Match(msg) is { Success: true } chat)
            return new PlayerChatEvent(chat.Groups["name"].Value, chat.Groups["msg"].Value);

        if (ServerReady.IsMatch(msg))
            return new ServerReadyEvent();

        if (NotWhitelisted.Match(msg) is { Success: true } rejected)
            return new PlayerNotWhitelistedEvent(rejected.Groups["name"].Value);

        // InvariantCulture: a server logging "2043,5ms" under a comma-decimal locale
        // silently failed to parse, dropping the event entirely.
        if (Overloaded.Match(msg) is { Success: true } ov
            && double.TryParse(
                ov.Groups["ms"].Value.Replace(',', '.'),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var ms))
            return new ServerOverloadedEvent(ms);

        return null;
    }
}
