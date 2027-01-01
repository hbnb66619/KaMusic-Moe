using System.Text;
using KugouAvaloniaPlayer.Services.ListenTogether;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class ListenTogetherProtocolTests
{
    [Fact]
    public void StateRoundTrip_KeepsHostAndPermission()
    {
        var message = new ListenTogetherMessage
        {
            Type = "state",
            ClientId = "kaHost123456",
            Name = "猫友甲",
            Stamp = 1234567,
            Playing = true,
            Position = 42.5,
            HostId = "kaHost123456",
            HostOnly = true
        };

        var decoded = ListenTogetherCodec.Decode(ListenTogetherCodec.Encode(message));
        Assert.NotNull(decoded);
        Assert.Equal("state", decoded!.Type);
        Assert.Equal("kaHost123456", decoded.HostId);
        Assert.True(decoded.HostOnly);
        Assert.Equal("", decoded.Target);
    }

    [Fact]
    public void KickRoundTrip_KeepsTarget()
    {
        var message = new ListenTogetherMessage
        {
            Type = "kick",
            ClientId = "kaHost123456",
            Name = "猫友甲",
            Target = "kaGuest999999",
            HostId = "kaHost123456",
            HostOnly = true
        };

        var decoded = ListenTogetherCodec.Decode(ListenTogetherCodec.Encode(message));
        Assert.NotNull(decoded);
        Assert.Equal("kick", decoded!.Type);
        Assert.Equal("kaGuest999999", decoded.Target);
        Assert.Equal("kaHost123456", decoded.HostId);
    }

    [Fact]
    public void HostAnnouncementAndAllControlFalse_RoundTrip()
    {
        var host = new ListenTogetherMessage
        {
            Type = "host", ClientId = "kaNewHost0001", Name = "猫友乙", HostId = "kaNewHost0001", HostOnly = false
        };
        var decodedHost = ListenTogetherCodec.Decode(ListenTogetherCodec.Encode(host));
        Assert.NotNull(decodedHost);
        Assert.Equal("host", decodedHost!.Type);
        Assert.Equal("kaNewHost0001", decodedHost.HostId);

        var state = new ListenTogetherMessage
        {
            Type = "state", ClientId = "kaHost123456", Name = "猫友甲", Stamp = 9,
            HostId = "kaHost123456", HostOnly = false, Playing = true
        };
        var decodedState = ListenTogetherCodec.Decode(ListenTogetherCodec.Encode(state));
        Assert.NotNull(decodedState);
        Assert.False(decodedState!.HostOnly);
    }

    [Fact]
    public void LegacyPayloadWithoutNewFields_DecodesAsAllControlAndNoTarget()
    {
        var legacy = Encoding.UTF8.GetBytes(
            "{\"v\":1,\"t\":\"state\",\"c\":\"kaOldClient01\",\"n\":\"旧版\",\"s\":5,\"pl\":true,\"p\":1.5}");
        var decoded = ListenTogetherCodec.Decode(legacy);
        Assert.NotNull(decoded);
        Assert.Equal("kaOldClient01", decoded!.ClientId);
        Assert.Equal("", decoded.HostId);
        Assert.False(decoded.HostOnly);
        Assert.Equal("", decoded.Target);
    }
}
