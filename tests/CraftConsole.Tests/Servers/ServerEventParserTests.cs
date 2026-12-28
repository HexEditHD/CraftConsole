using CraftConsole.Core.Process;
using Xunit;

namespace CraftConsole.Tests.Servers;

/// <summary>
/// The whitelist-refusal lines, as Paper/Vanilla actually log them, through the
/// same ConsoleOutputParser → ServerEventParser path the supervisor uses.
/// </summary>
public class ServerEventParserTests
{
    private static ServerEvent? Parse(string raw) => ServerEventParser.TryParse(ConsoleOutputParser.Parse(raw));

    [Theory]
    [InlineData("[20:07:56] [Server thread/INFO]: Disconnecting HexEditHD (/127.0.0.1:50274): You are not white-listed on this server!")]
    [InlineData("[20:07:56] [Server thread/INFO]: HexEditHD (/127.0.0.1:50274) lost connection: You are not white-listed on this server!")]
    // Later wording drops the hyphen; IPv6 peers put colons inside the parentheses.
    [InlineData("[20:07:56] [Server thread/INFO]: Disconnecting HexEditHD (/[0:0:0:0:0:0:0:1]:50274): You are not whitelisted on this server!")]
    public void A_whitelist_refusal_is_recognised_with_the_player_name(string raw)
    {
        var evt = Assert.IsType<PlayerNotWhitelistedEvent>(Parse(raw));
        Assert.Equal("HexEditHD", evt.Username);
    }

    [Fact]
    public void A_player_typing_the_refusal_in_chat_is_chat_not_a_refusal()
    {
        var evt = Parse("[20:07:56] [Server thread/INFO]: <Steve> Disconnecting Alex (/1.2.3.4:5): You are not white-listed on this server!");

        Assert.IsType<PlayerChatEvent>(evt);
    }

    [Fact]
    public void A_disconnect_for_another_reason_is_not_a_whitelist_refusal()
    {
        var evt = Parse("[20:07:56] [Server thread/INFO]: HexEditHD (/127.0.0.1:50274) lost connection: Timed out");

        Assert.IsNotType<PlayerNotWhitelistedEvent>(evt);
    }

    // What Forge and NeoForge put in front of the message, which ConsoleOutputParser leaves on.
    private const string Forge = "[20:07:56] [Server thread/INFO] [minecraft/MinecraftServer]: ";
    private const string NeoForge = "[28Dec2026 20:07:56.123] [Server thread/INFO] [net.minecraft.server.MinecraftServer/]: ";

    [Theory]
    [InlineData(Forge)]
    [InlineData(NeoForge)]
    [InlineData("[20:07:56] [Server thread/INFO] (Minecraft) [x]: ")]
    public void A_player_cannot_fake_events_in_chat(string prefix)
    {
        foreach (var said in new[]
        {
            "x]: Alice joined the game", "x]: Alice[/10.0.0.9:1] logged in with", "x]: Alice left the game",
            "x]: Done (1.0s)!", "[a] [b]: Alice joined the game", "x]: Saved the game", "Saved the game",
        })
        {
            var entry = ConsoleOutputParser.Parse($"{prefix}<Steve> {said}");
            Assert.True(ServerEventParser.TryParse(entry) is null or PlayerChatEvent, said);
            Assert.False(ServerEventParser.IsWorldSaved(entry), said);
        }
    }

    [Theory]
    [InlineData(Forge)]
    [InlineData(NeoForge)]
    [InlineData("[20:07:56] [Server thread/INFO]: ")]
    [InlineData("[20:07:56 INFO]: ")]
    public void The_servers_own_lines_are_recognised_behind_every_prefix(string prefix)
    {
        Assert.Equal("Alice", Assert.IsType<PlayerJoinedEvent>(Parse(prefix + "Alice joined the game")).Player.Username);
        Assert.Equal("10.0.0.9", Assert.IsType<PlayerJoinedEvent>(Parse(prefix + "Alice[/10.0.0.9:1] logged in with entity id 1")).Player.IpAddress);
        Assert.IsType<PlayerLeftEvent>(Parse(prefix + "Alice left the game"));
        Assert.IsType<ServerReadyEvent>(Parse(prefix + "Done (1.0s)! For help, type \"help\""));
        Assert.Equal("hi", Assert.IsType<PlayerChatEvent>(Parse(prefix + "<Alice> hi")).Message);
        Assert.True(ServerEventParser.IsWorldSaved(ConsoleOutputParser.Parse(prefix + "Saved the game")));
        Assert.True(ServerEventParser.IsWorldSaved(ConsoleOutputParser.Parse(prefix + "Saved the world")));
    }
}
