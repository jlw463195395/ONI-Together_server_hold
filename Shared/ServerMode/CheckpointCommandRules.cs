#nullable enable
using System;

namespace Shared.ServerMode
{
    /// <summary>
    /// Cooldown of the <c>/checkpoint</c> (<c>/cp</c>) chat command. The cooldown is global: the whole
    /// server saves at most one checkpoint per <see cref="CooldownSeconds"/>, however many players ask.
    /// The client button uses the same rule to grey itself out. Pure: callers pass
    /// <c>Shared.Time.MonotonicClock.Seconds</c> as <c>now</c>.
    /// </summary>
    public static class CheckpointCommandRules
    {
        public const double CooldownSeconds = 30.0;

        /// <summary>
        /// Whether a checkpoint may be saved at <paramref name="now"/> when the last one was saved at
        /// <paramref name="lastSavedAt"/> (null: never). <paramref name="remainingSeconds"/> is 0 when allowed.
        /// A clock that went backwards (<paramref name="now"/> earlier than <paramref name="lastSavedAt"/>)
        /// means the stamp is from another clock, so it does not block; the caller stamps the new save.
        /// </summary>
        public static bool IsAllowed(double? lastSavedAt, double now, out double remainingSeconds)
        {
            remainingSeconds = 0;
            if (!lastSavedAt.HasValue || double.IsNaN(lastSavedAt.Value) || double.IsNaN(now))
                return true;

            double elapsed = now - lastSavedAt.Value;
            if (elapsed < 0 || elapsed >= CooldownSeconds)
                return true;

            remainingSeconds = CooldownSeconds - elapsed;
            return false;
        }

        /// <summary>Whole seconds to show a player: rounded up, at least 1 while the cooldown runs.</summary>
        public static int DisplaySeconds(double remainingSeconds)
        {
            if (remainingSeconds <= 0 || double.IsNaN(remainingSeconds))
                return 0;
            return (int)Math.Ceiling(Math.Min(remainingSeconds, CooldownSeconds));
        }
    }
}
