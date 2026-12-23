using System.Collections.Concurrent;

namespace Starforge.Server.Networking;

/// <summary>
/// Ограничивает частоту попыток входа отдельно для каждого удалённого IP-адреса.
/// Держит тот же минутный лимит и те же пределы, что использовались TCP-сервером.
/// </summary>
internal sealed class AuthenticationRateLimiter
{
    private const int MaximumTrackedAddresses = 4096;
    private readonly ConcurrentDictionary<string, FailureWindow> _windows = new(StringComparer.Ordinal);

    public bool IsRateLimited(string remoteAddress) =>
        !TryBeginAttempt(remoteAddress, DateTimeOffset.UtcNow);

    public void RecordFailure(string remoteAddress) =>
        RecordFailure(remoteAddress, DateTimeOffset.UtcNow);

    internal bool TryBeginAttempt(string remoteAddress, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteAddress);

        if (!_windows.TryGetValue(remoteAddress, out FailureWindow? window))
        {
            if (_windows.Count >= MaximumTrackedAddresses)
            {
                foreach (KeyValuePair<string, FailureWindow> pair in _windows)
                {
                    if (pair.Value.IsExpired(now))
                        _windows.TryRemove(pair.Key, out _);
                }
            }

            if (_windows.Count >= MaximumTrackedAddresses)
                return false;

            window = _windows.GetOrAdd(remoteAddress, static _ => new FailureWindow());
        }

        return window.TryBeginAttempt(now);
    }

    internal void RecordFailure(string remoteAddress, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteAddress);

        if (_windows.TryGetValue(remoteAddress, out FailureWindow? window))
            window.RecordFailure(now);
    }

    private sealed class FailureWindow
    {
        private static readonly TimeSpan WindowLength = TimeSpan.FromMinutes(1);
        private const int MaximumAttempts = 20;
        private const int MaximumFailures = 5;
        private readonly object _sync = new();
        private DateTimeOffset _windowStarted;
        private int _attempts;
        private int _failures;

        public bool TryBeginAttempt(DateTimeOffset now)
        {
            lock (_sync)
            {
                ResetIfExpired(now);
                if (_attempts >= MaximumAttempts || _failures >= MaximumFailures)
                    return false;

                _attempts++;
                return true;
            }
        }

        public bool IsExpired(DateTimeOffset now)
        {
            lock (_sync)
                return _windowStarted != default && now - _windowStarted >= WindowLength;
        }

        public void RecordFailure(DateTimeOffset now)
        {
            lock (_sync)
            {
                ResetIfExpired(now);
                _failures++;
            }
        }

        private void ResetIfExpired(DateTimeOffset now)
        {
            if (_windowStarted == default || now - _windowStarted >= WindowLength)
            {
                _windowStarted = now;
                _attempts = 0;
                _failures = 0;
            }
        }
    }
}
