using System.Globalization;
using Serilog;
using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

/// <summary>
/// One budget for remote-viewer password guesses on this machine (VIBE-316). Every terminal tab is
/// its own process, and the budget used to belong to one session: each new session allowed fresh
/// guesses, and the third wrong one killed that tab's host.
/// <para>
/// Now every process charges the same budget. Three wrong guesses in a row lock remote unlocking
/// for <see cref="FirstLockout"/>, and each further lockout doubles it, up to
/// <see cref="MaxLockout"/>. While locked out no guess is checked and the viewer is turned away;
/// the terminal keeps running. A right guess, or setting or clearing the password in Settings,
/// starts over, and a record with no wrong guess for <see cref="ForgetAfter"/> is forgotten.
/// </para>
/// <para>
/// A guess is charged before it is checked and only a right one clears the record, so several
/// processes checking at once cannot get more than three checks between them. The state is a
/// small file beside state.db, changed under a cross-process file lock. A file that cannot be used
/// falls back to this process's own count, as <see cref="RemoteRelayBackoff"/> does.
/// </para>
/// </summary>
public sealed class RemotePinLockout
{
    public const string FileName = ".remote-pin-lockout";
    private const string LockFileName = ".remote-pin-lockout.lock";

    internal const int GuessesPerLockout = 3;
    internal static readonly TimeSpan FirstLockout = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxLockout = TimeSpan.FromHours(24);
    // Longer than the longest lockout, so waiting one out does not refill the budget.
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(7);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FileRetryInterval = TimeSpan.FromMinutes(1);

    private static readonly Lazy<RemotePinLockout> s_shared = new(() =>
        new RemotePinLockout(CrossProcessFileLock.BesideStateDatabase(ParserConfigs.GetStatePath(), FileName)));

    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly string? _lockPath;
    private readonly Func<DateTime> _clock;
    private State _memory = State.Fresh;
    private DateTime _fileRetryUtc = DateTime.MinValue;

    /// <summary>The machine-wide budget beside the state database.</summary>
    public static RemotePinLockout Shared => s_shared.Value;

    /// <summary>Process memory only.</summary>
    public RemotePinLockout() : this(null) { }

    internal RemotePinLockout(string? path, Func<DateTime>? clock = null)
    {
        _path = path;
        _lockPath = path is null ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, LockFileName);
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>What <see cref="TryBeginGuess"/> decided.</summary>
    /// <param name="Allowed">True: check the guess. False: do not check it; remote unlocking is locked out.</param>
    /// <param name="LockedFor">
    /// When allowed, how long remote unlocking is locked if this guess is wrong (zero while guesses
    /// remain). When refused, how long the lockout has left.
    /// </param>
    public readonly record struct Guess(bool Allowed, TimeSpan LockedFor);

    /// <summary>Charges one guess, or refuses it while remote unlocking is locked out.</summary>
    public Guess TryBeginGuess() => Update(state =>
    {
        var now = _clock();
        if (state.LockedUntilUtc > now)
            return (state, new Guess(false, state.LockedUntilUtc - now));

        var failures = state.Failures + 1;
        if (failures % GuessesPerLockout != 0)
            return (state with { Failures = failures, LastFailureUtc = now }, new Guess(true, TimeSpan.Zero));

        // The last guess before a lockout: the lockout starts now and is lifted by a right guess,
        // so no other process can check a guess while this one is being checked.
        var lockouts = state.Lockouts + 1;
        var lockout = LockoutFor(lockouts);
        return (new State(failures, lockouts, now, now + lockout), new Guess(true, lockout));
    });

    /// <summary>The guess was right: every wrong guess and lockout is forgotten.</summary>
    public void Succeeded() => Reset();

    /// <summary>Starts over: a right guess, or the password set or cleared at this desktop.</summary>
    public void Reset() => Update(state => (State.Fresh, true));

    /// <summary>Zero unless remote unlocking is locked out; for tests and diagnostics.</summary>
    internal TimeSpan RemainingLockout => Update(state =>
    {
        var now = _clock();
        return (state, state.LockedUntilUtc > now ? state.LockedUntilUtc - now : TimeSpan.Zero);
    });

    internal static TimeSpan LockoutFor(int lockouts)
    {
        var doublings = Math.Clamp(lockouts - 1, 0, 16);
        var minutes = FirstLockout.TotalMinutes * Math.Pow(2, doublings);
        return minutes >= MaxLockout.TotalMinutes ? MaxLockout : TimeSpan.FromMinutes(minutes);
    }

    private T Update<T>(Func<State, (State Next, T Result)> change)
    {
        lock (_gate)
        {
            if (_path is not null && _lockPath is not null && _clock() >= _fileRetryUtc)
            {
                try
                {
                    using var held = CrossProcessFileLock.Acquire(_lockPath, LockWait);
                    var saved = Read(_path);
                    var (next, result) = change(Normalize(saved));
                    // Compared with what was read, so a shortened lockout is kept, not worked out again.
                    if (next != saved)
                        AtomicFile.WriteAllText(_path, next.Serialize());
                    _memory = next;
                    return result;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    // Count in this process rather than not at all, and stay on memory for a while so a
                    // file that reads but cannot be written does not lose the count.
                    _fileRetryUtc = _clock() + FileRetryInterval;
                    Log.Warning("[PIN] Remote password lockout file unavailable; counting in this process only ({ExceptionType})",
                        ex.GetType().Name);
                }
            }

            var (memoryNext, memoryResult) = change(Normalize(_memory));
            _memory = memoryNext;
            return memoryResult;
        }
    }

    /// <summary>
    /// Forgets an old record, and shortens a lockout further out than <see cref="MaxLockout"/>
    /// (the clock moved back, or a bad file) to that much from now. The shortened end is saved, so
    /// a lockout is never longer than <see cref="MaxLockout"/> and never lifted early.
    /// </summary>
    private State Normalize(State state)
    {
        var now = _clock();
        if (state.LockedUntilUtc - now > MaxLockout)
            return state with { LockedUntilUtc = now + MaxLockout };
        if (state.LockedUntilUtc <= now && state.Failures > 0 && now - state.LastFailureUtc > ForgetAfter)
            return State.Fresh;
        return state;
    }

    private static State Read(string path)
    {
        try
        {
            return File.Exists(path) ? State.Parse(AtomicFile.ReadAllText(path)) : State.Fresh;
        }
        catch (FileNotFoundException)
        {
            return State.Fresh;
        }
    }

    internal sealed record State(int Failures, int Lockouts, DateTime LastFailureUtc, DateTime LockedUntilUtc)
    {
        public static readonly State Fresh = new(0, 0, DateTime.MinValue, DateTime.MinValue);

        public string Serialize() => this == Fresh
            ? ""
            : string.Create(CultureInfo.InvariantCulture,
                $"{Failures} {Lockouts} {LastFailureUtc.Ticks} {LockedUntilUtc.Ticks}");

        /// <summary>Anything unreadable is a fresh record; nothing outside this class writes the file.</summary>
        public static State Parse(string text)
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 4
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var failures)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var lockouts)
                || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var until)
                || last > DateTime.MaxValue.Ticks || until > DateTime.MaxValue.Ticks)
                return Fresh;
            return new(failures, lockouts, new DateTime(last, DateTimeKind.Utc), new DateTime(until, DateTimeKind.Utc));
        }
    }
}
