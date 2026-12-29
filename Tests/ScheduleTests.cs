using Autoseeder.Client.Services;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ScheduleTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _actions = [];
    private string Settings => Path.Combine(_dir.FullName, "settings.json");
    private ClientRuntimeService Open() => new(Settings, _clock, action =>
    {
        _actions.Add(action);
        return Task.CompletedTask;
    });

    [Fact]
    public void MissingWindowsTaskCanBeCancelledTwice()
    {
        var name = $"5thMR-Test-{Guid.NewGuid():N}";
        ScheduledStartService.Remove(name);
        ScheduledStartService.Remove(name);
        Assert.Null(ScheduledStartService.NextRun(name));
    }

    [Fact]
    public void ScheduledWindowsTaskCanBeReadAndCancelledTwice()
    {
        var name = $"5thMR-Test-{Guid.NewGuid():N}";
        var start = DateTime.Today.AddDays(7).AddHours(12);
        try
        {
            ScheduledStartService.Schedule(name, start, wakeToRun: false);
            Assert.Equal(start, ScheduledStartService.NextRun(name));
        }
        finally { ScheduledStartService.Remove(name); }
        ScheduledStartService.Remove(name);
        Assert.Null(ScheduledStartService.NextRun(name));
    }

    [Theory]
    [InlineData("close_squad")]
    [InlineData("shutdown_pc")]
    public void ReplacementSurvivesRestartAndFiresOnlyOnce(string action)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        using (var runtime = Open())
        {
            runtime.SetShutdown(now.AddMinutes(1));
            runtime.SetShutdown(now.AddDays(2), action);
            _clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Empty(_actions);
        }
        using (var restored = Open())
        {
            _clock.Advance(TimeSpan.FromDays(1));
            Assert.Empty(_actions);
            _clock.Advance(TimeSpan.FromDays(1));
            Assert.Null(restored.ShutdownAtUtc);
        }
        using var after = Open();
        Assert.Null(after.ShutdownAtUtc);
        Assert.Equal([action], _actions);
    }

    [Fact]
    public void CancellationSurvivesRestart()
    {
        using (var runtime = Open())
        {
            runtime.SetShutdown(_clock.GetUtcNow().UtcDateTime.AddMinutes(1));
            runtime.CancelShutdown();
            runtime.CancelShutdown();
        }
        using var after = Open();
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(_actions);
        Assert.Null(after.ShutdownAtUtc);
    }

    [Fact]
    public void InvalidActionAndFailedWritesCannotArmShutdown()
    {
        using var runtime = Open();
        var target = _clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        Assert.Throws<ArgumentException>(() => runtime.SetShutdown(target, "unknown"));
        runtime.SetShutdown(target, "close_squad");
        using var file = File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(Record.Exception(() => runtime.SetShutdown(target)) is IOException or UnauthorizedAccessException);
        Assert.Equal("close_squad", runtime.ScheduledAction);
        Assert.True(Record.Exception(runtime.CancelShutdown) is IOException or UnauthorizedAccessException);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(_actions);
    }

    public void Dispose() => _dir.Delete(true);
}
