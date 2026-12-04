using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

/// <summary>
/// VIBE-316: the remote password budget belongs to the computer, not to one session. Each tab is
/// its own process; two lockouts over one file stand for two of them.
/// </summary>
public sealed class RemotePinLockoutTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "remote-pin-lockout-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    public RemotePinLockoutTests() => Directory.CreateDirectory(_directory);

    private string FilePath => Path.Combine(_directory, RemotePinLockout.FileName);

    private RemotePinLockout Process() => new(FilePath, () => _now);

    private static void Wrong(RemotePinLockout lockout, int times = 1)
    {
        for (var i = 0; i < times; i++) Assert.True(lockout.TryBeginGuess().Allowed);
    }

    [Fact]
    public void ThreeWrongGuessesLockRemoteUnlockingForFifteenMinutes()
    {
        var lockout = Process();
        Assert.Equal(new RemotePinLockout.Guess(true, TimeSpan.Zero), lockout.TryBeginGuess());
        Assert.Equal(new RemotePinLockout.Guess(true, TimeSpan.Zero), lockout.TryBeginGuess());
        // The third is still checked; it says what a wrong answer costs.
        Assert.Equal(new RemotePinLockout.Guess(true, TimeSpan.FromMinutes(15)), lockout.TryBeginGuess());

        _now += TimeSpan.FromMinutes(5);
        Assert.Equal(new RemotePinLockout.Guess(false, TimeSpan.FromMinutes(10)), lockout.TryBeginGuess());

        _now += TimeSpan.FromMinutes(10);
        Assert.True(lockout.TryBeginGuess().Allowed);
    }

    [Fact]
    public void EachLockoutDoublesUpToADay()
    {
        var lockout = Process();
        var expected = new[] { 15, 30, 60, 120, 240, 480, 960, 1440, 1440 };
        foreach (var minutes in expected)
        {
            Wrong(lockout, 2);
            Assert.Equal(TimeSpan.FromMinutes(minutes), lockout.TryBeginGuess().LockedFor);
            _now += TimeSpan.FromMinutes(minutes);
        }
    }

    [Fact]
    public void ARightGuessOrAPasswordSetAtTheDesktopStartsOver()
    {
        var lockout = Process();
        Wrong(lockout, 2);
        lockout.Succeeded();
        Wrong(lockout, 2);
        Assert.Equal(TimeSpan.Zero, lockout.RemainingLockout);

        Wrong(lockout);
        Assert.True(lockout.RemainingLockout > TimeSpan.Zero);
        lockout.Reset();
        Assert.Equal(TimeSpan.Zero, lockout.RemainingLockout);
        Assert.Equal(new RemotePinLockout.Guess(true, TimeSpan.Zero), lockout.TryBeginGuess());
    }

    // Charged before it is checked: three checks in flight at once spend the whole budget, so
    // processes checking together get no more guesses than one process alone.
    [Fact]
    public void GuessesBeingCheckedAlreadyCount()
    {
        var first = Process();
        var second = Process();
        var third = Process();
        Assert.True(first.TryBeginGuess().Allowed);
        Assert.True(second.TryBeginGuess().Allowed);
        Assert.True(third.TryBeginGuess().Allowed);
        Assert.False(first.TryBeginGuess().Allowed);
        Assert.False(Process().TryBeginGuess().Allowed);
    }

    [Fact]
    public void WaitingOutALockoutDoesNotRefillTheBudget_ButAWeekWithoutAWrongGuessDoes()
    {
        var lockout = Process();
        Wrong(lockout, 3);
        _now += RemotePinLockout.State.FirstLockout;
        Wrong(lockout, 2);
        Assert.Equal(TimeSpan.FromMinutes(30), lockout.TryBeginGuess().LockedFor);

        _now += RemotePinLockout.State.ForgetAfter + TimeSpan.FromMinutes(1);
        Wrong(lockout, 2);
        Assert.Equal(TimeSpan.FromMinutes(15), lockout.TryBeginGuess().LockedFor);
    }

    [Fact]
    public void AClockThatMovedBackCannotLockForLongerThanADay()
    {
        var lockout = Process();
        Wrong(lockout, 3);
        _now -= TimeSpan.FromDays(30);
        var guess = lockout.TryBeginGuess();
        Assert.False(guess.Allowed);
        Assert.Equal(RemotePinLockout.State.MaxLockout, guess.LockedFor);

        // The shortened end is kept: a day later it is over, not another day away.
        _now += RemotePinLockout.State.MaxLockout;
        Assert.True(Process().TryBeginGuess().Allowed);
    }

    [Fact]
    public void AnUnreadableFileIsAFreshRecord()
    {
        File.WriteAllText(FilePath, "not a record");
        Assert.Equal(new RemotePinLockout.Guess(true, TimeSpan.Zero), Process().TryBeginGuess());
        Assert.Equal(new RemotePinLockout.State(1, 0, _now, DateTime.MinValue), RemotePinLockout.State.Parse(File.ReadAllText(FilePath)));
    }

    [Fact]
    public void WithoutAFileTheProcessStillCounts()
    {
        var lockout = new RemotePinLockout(null, () => _now);
        Wrong(lockout, 3);
        Assert.False(lockout.TryBeginGuess().Allowed);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
