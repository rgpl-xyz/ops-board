namespace OpsBoard.Api.Mcp;

/// What a request without a valid token is given: an ordinary refusal, or a wait
/// once the minute's refusals are used up. FirstOver marks the first wait of a
/// minute, so it is reported once and not once per request.
public readonly record struct McpRefusal(bool Allowed, bool FirstOver, TimeSpan Wait);

/// Counts the requests refused for want of a valid token, a minute at a time,
/// across every caller. One count for all of them is deliberate: it is the same
/// small state however many addresses the requests come from, and it needs no
/// opinion on which proxy to believe about an address. A request with a valid
/// token is never counted here, so a flood of bad tokens cannot lock a client out.
/// It does not slow guessing, which a token's length already rules out: it caps
/// how many refusals are answered in full and makes a flood of them show in the log.
public sealed class McpRefusalBudget(McpSettings settings, TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _sync = new();
    private long _windowStarted;
    private bool _started;
    private int _spent;
    private bool _reported;

    public McpRefusal Spend()
    {
        lock (_sync)
        {
            // Elapsed time, not the time of day, so a corrected clock neither
            // stretches a minute nor cuts it short.
            var now = clock.GetTimestamp();
            if (!_started || clock.GetElapsedTime(_windowStarted, now) >= Window)
            {
                _windowStarted = now;
                _started = true;
                _spent = 0;
                _reported = false;
            }

            if (_spent < settings.RefusalsPerMinute)
            {
                _spent++;
                return new McpRefusal(Allowed: true, FirstOver: false, TimeSpan.Zero);
            }

            var first = !_reported;
            _reported = true;
            return new McpRefusal(Allowed: false, first, Window - clock.GetElapsedTime(_windowStarted, now));
        }
    }
}
