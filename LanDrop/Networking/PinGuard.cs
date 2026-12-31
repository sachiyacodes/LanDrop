// Networking/PinGuard.cs
// PIN comparison and wrong-attempt limiting for the receiver

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace LanDrop.Networking
{
    /// <summary>
    /// Checks PINs in constant time and locks out an address after repeated wrong attempts.
    /// The limit is per IP address, so it slows guessing but does not stop someone who can change address.
    /// </summary>
    internal sealed class PinGuard
    {
        internal const int MaxWrongAttempts = 5;
        internal static readonly TimeSpan LockoutPeriod = TimeSpan.FromMinutes(5);
        private const int MaxTrackedAddresses = 1024;

        private readonly TimeProvider _time;
        private readonly object _lock = new();
        private readonly Dictionary<string, (int Wrong, DateTimeOffset Last)> _attempts = new();

        public PinGuard(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

        /// <summary>Compare two PINs without revealing length or matching prefix through timing.</summary>
        public static bool Matches(string expected, ReadOnlySpan<byte> received) =>
            CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
                SHA256.HashData(received));

        public bool IsLockedOut(string address)
        {
            lock (_lock)
            {
                if (!_attempts.TryGetValue(address, out var entry)) return false;
                if (_time.GetUtcNow() - entry.Last >= LockoutPeriod)
                {
                    _attempts.Remove(address);
                    return false;
                }
                return entry.Wrong >= MaxWrongAttempts;
            }
        }

        public void RecordWrong(string address)
        {
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                if (_attempts.Count >= MaxTrackedAddresses)
                {
                    foreach (var old in _attempts)
                        if (now - old.Value.Last >= LockoutPeriod)
                            _attempts.Remove(old.Key);
                }
                _attempts.TryGetValue(address, out var entry);
                _attempts[address] = (entry.Wrong + 1, now);
            }
        }

        public void RecordCorrect(string address)
        {
            lock (_lock)
                _attempts.Remove(address);
        }
    }
}
