using System.Globalization;
using VibeRails.Utils;

namespace VibeRails.Services.Terminal;

/// <summary>
/// One budget for remote-viewer password guesses on this machine (VIBE-316). Every terminal tab is
/// its own process, and the budget used to belong to one session: each new session allowed fresh
/// guesses, and the third wrong one killed that tab's host.
/// <para>
/// Now every process charges the same budget. Three wrong guesses in a row lock remote unlocking
/// for <see cref="State.FirstLockout"/>, and each further lockout doubles it, up to
/// <see cref="State.MaxLockout"/>. While locked out no guess is checked and the viewer is turned away;
/// the terminal keeps running. A right guess, or setting or clearing the password in Settings,
/// starts over, and a record with no wrong guess for <see cref="State.ForgetAfter"/> is forgotten.
/// </para>
/// <para>
/// A guess is charged before it is checked and only a right one clears the record, so several
/// processes checking at once cannot get more than three checks between them. The record is a
/// small file beside state.db (<see cref="SharedStateFile{T}"/>); a file that cannot be used falls
/// back to this process's own count, as <see cref="RemoteRelayBackoff"/> does.
/// </para>
/// </summary>
public sealed class RemotePinLockout
{
    public const string FileName = ".remote-pin-lockout";

    private static readonly Lazy<RemotePinLockout> s_shared = new(() =>
        new RemotePinLockout(CrossProcessFileLock.BesideStateDatabase(ParserConfigs.GetStatePath(), FileName)));

    private readonly SharedStateFile<State> _file;
    private readonly Func<DateTime> _clock;

    /// <summary>The machine-wide budget beside the state database.</summary>
    public static RemotePinLockout Shared => s_shared.Value;

    /// <summary>Process memory only.</summary>
    public RemotePinLockout() : this(null) { }

    internal RemotePinLockout(string? path, Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        _file = new SharedStateFile<State>(path, _clock);
    }

    /// <summary>What <see cref="TryBeginGuess"/> decided.</summary>
    /// <param name="Allowed">True: check the guess. False: do not check it; remote unlocking is locked out.</param>
    /// <param name="LockedFor">
    /// When allowed, how long remote unlocking is locked if this guess is wrong (zero while guesses
    /// remain). When refused, how long the lockout has left.
    /// </param>
    public readonly record struct Guess(bool Allowed, TimeSpan LockedFor);

    /// <summary>Charges one guess, or refuses it while remote unlocking is locked out.</summary>
    public Guess TryBeginGuess() => Change(static (state, now) => state.Charge(now));

    /// <summary>The guess was right: every wrong guess and lockout is forgotten.</summary>
    public void Succeeded() => Reset();

    /// <summary>Starts over: a right guess, or the password set or cleared at this desktop.</summary>
    public void Reset() => Change(static (_, _) => (State.Fresh, true));

    /// <summary>Zero unless remote unlocking is locked out; for tests and diagnostics.</summary>
    internal TimeSpan RemainingLockout => Change(static (state, now) => (state, state.RemainingAt(now)));

    private T Change<T>(Func<State, DateTime, (State Next, T Result)> change)
    {
        var now = _clock();
        // The saved record is compared with what the change returns, so a normalized one is kept.
        return _file.Update(saved => change(saved.Normalized(now), now));
    }

    /// <summary>The shared record, and the rules that change it.</summary>
    internal sealed record State : ISharedRecord<State>
    {
        public State(int failures, int lockouts, DateTime lastFailureUtc, DateTime lockedUntilUtc)
        {
            Failures = failures;
            Lockouts = lockouts;
            LastFailureUtc = lastFailureUtc;
            LockedUntilUtc = lockedUntilUtc;
        }

        public int Failures { get; init; }
        public int Lockouts { get; init; }
        public DateTime LastFailureUtc { get; init; }
        public DateTime LockedUntilUtc { get; init; }

        internal const int GuessesPerLockout = 3;
        internal static readonly TimeSpan FirstLockout = TimeSpan.FromMinutes(15);
        internal static readonly TimeSpan MaxLockout = TimeSpan.FromHours(24);
        // Longer than the longest lockout, so waiting one out does not refill the budget.
        internal static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(7);
        private const long MaxTicks = 3_155_378_975_999_999_999; // DateTime.MaxValue.Ticks

        public static State Fresh { get; } = new(0, 0, DateTime.MinValue, DateTime.MinValue);

        internal (State, Guess) Charge(DateTime now)
        {
            if (LockedUntilUtc > now)
                return (this, new Guess(false, LockedUntilUtc - now));

            var failures = Failures + 1;
            if (failures % GuessesPerLockout != 0)
                return (this with { Failures = failures, LastFailureUtc = now }, new Guess(true, TimeSpan.Zero));

            // The last guess before a lockout: the lockout starts now and is lifted by a right
            // guess, so no other process can check a guess while this one is being checked.
            var lockout = LockoutFor(Lockouts + 1);
            return (new State(failures, Lockouts + 1, now, now + lockout), new Guess(true, lockout));
        }

        internal TimeSpan RemainingAt(DateTime now) => LockedUntilUtc > now ? LockedUntilUtc - now : TimeSpan.Zero;

        /// <summary>
        /// Forgets an old record, and shortens a lockout further out than <see cref="MaxLockout"/>
        /// (the clock moved back, or a bad file) to that much from now. The shortened end is saved,
        /// so a lockout is never longer than <see cref="MaxLockout"/> and never lifted early.
        /// </summary>
        internal State Normalized(DateTime now)
        {
            if (LockedUntilUtc - now > MaxLockout)
                return this with { LockedUntilUtc = now + MaxLockout };
            var stale = LockedUntilUtc <= now && now - LastFailureUtc > ForgetAfter;
            return stale ? Fresh : this;
        }

        internal static TimeSpan LockoutFor(int lockouts)
        {
            var minutes = FirstLockout.TotalMinutes * Math.Pow(2, Math.Clamp(lockouts - 1, 0, 16));
            return minutes >= MaxLockout.TotalMinutes ? MaxLockout : TimeSpan.FromMinutes(minutes);
        }

        public string Serialize() => this == Fresh
            ? ""
            : string.Create(CultureInfo.InvariantCulture,
                $"{Failures} {Lockouts} {LastFailureUtc.Ticks} {LockedUntilUtc.Ticks}");

        public static State Parse(string text)
        {
            var numbers = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ParseNumber).ToArray();
            return numbers is [<= int.MaxValue and { } failures, <= int.MaxValue and { } lockouts,
                    <= MaxTicks and { } last, <= MaxTicks and { } until]
                ? new((int)failures, (int)lockouts, Utc(last), Utc(until))
                : Fresh;
        }

        private static long? ParseNumber(string part) =>
            long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

        private static DateTime Utc(long ticks) => new(ticks, DateTimeKind.Utc);
    }
}
