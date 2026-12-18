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
}
