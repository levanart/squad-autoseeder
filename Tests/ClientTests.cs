using Autoseeder.Client.Models;
using Autoseeder.Client.Services;
using Xunit;

public class ClientTests
{
    [Theory]
    [InlineData("steam://joinlobby/393380/109775242233445566", true)]
    [InlineData("steam://joinlobby/393380/0", false)]
    [InlineData("steam://joinlobby/393380/123?run", false)]
    [InlineData("steam://joinlobby/1/123", false)]
    [InlineData("steam://run/393380", false)]
    [InlineData("https://example.com", false)]
    public void OpensOnlySquadInvites(string url, bool accepted) =>
        Assert.Equal(accepted, ReconnectStateMachine.IsSquadInvite(url));

    [Fact]
    public void RepeatedFramesRespectDelayUntilPresenceTargetChangeOrStop()
    {
        var state = new ReconnectStateMachine();
        var now = DateTimeOffset.UtcNow;
        static void Log(string _) { }
        Assert.True(state.ShouldOpen("a", false, now, Log));
        state.MarkOpened("a", now, Log);
        Assert.False(state.ShouldOpen("A", false, now.AddSeconds(19), Log));
        Assert.True(state.ShouldOpen("a", false, now.AddSeconds(20), Log));
        state.MarkOpened("a", now.AddSeconds(20), Log);
        Assert.False(state.ShouldOpen("a", false, now.AddSeconds(64), Log));
        Assert.True(state.ShouldOpen("b", false, now.AddSeconds(64), Log));
        state.MarkFailed("b", now.AddSeconds(64), Log);
        Assert.False(state.ShouldOpen("b", false, now.AddSeconds(65), Log));
        Assert.False(state.ShouldOpen("b", true, now.AddSeconds(66), Log));
        Assert.True(state.ShouldOpen("b", false, now.AddSeconds(67), Log));
        state.MarkOpened("b", now.AddSeconds(67), Log);
        state.Clear();
        Assert.True(state.ShouldOpen("b", false, now.AddSeconds(68), Log));
    }

    [Fact]
    public void StaleRosterDoesNotShowSuccess()
    {
        var server = new AutoseederServer("a", "Alpha", 1, 84, 0, 70, false, false, true, null, "stale");
        Assert.Equal("Данные устарели", server.StatusLabel);
        Assert.Equal(100d, server.Progress);
    }
}
