namespace GatheringLogHelper.Core;

// A framework-thread snapshot shared by route planning, expiry checks and the UI.
// The game reports whole Unix seconds. Never mix in the PC's wall clock.
internal sealed class EorzeaClock
{
    internal const long DayMilliseconds = 4_200_000;
    private const int MaxGap = 5_000;
    private long sampledAt, sampledMilliseconds;

    internal long? UnixMilliseconds { get; private set; }
    internal int Minute => UnixMilliseconds is long ms ? MinuteAt(ms) : -1;

    internal static int MinuteAt(long unixMilliseconds) =>
        (int)(unixMilliseconds % DayMilliseconds * 1440 / DayMilliseconds);

    internal void Update(long now, long serverSeconds)
    {
        if (serverSeconds > 0 && serverSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            sampledAt = now;
            sampledMilliseconds = serverSeconds * 1000;
            UnixMilliseconds = sampledMilliseconds;
            return;
        }
        // Only bridge a brief interruption. Failed reads never renew this grace period.
        long age = now - sampledAt;
        UnixMilliseconds = sampledMilliseconds > 0 && age is >= 0 and <= MaxGap
            ? sampledMilliseconds + age : null;
    }
}
