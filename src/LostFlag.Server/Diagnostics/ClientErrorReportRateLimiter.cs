using System.Net;
using System.Security.Cryptography;

namespace LostFlag.Server.Diagnostics;

public sealed class ClientErrorReportRateLimiter
{
    private readonly object _gate = new();
    private readonly Bucket[] _buckets;
    private readonly int _globalLimit;
    private readonly int _perIpLimit;
    private readonly TimeProvider _clock;
    private readonly long _origin;
    private long _window = -1;
    private int _globalCount;

    public ClientErrorReportRateLimiter(ClientErrorReportOptions options, TimeProvider? clock = null)
    {
        // Validate before allocating: attacker-controlled addresses never allocate partitions.
        if (!options.IsValid())
            throw new ArgumentException("Invalid diagnostics limits.", nameof(options));
        _buckets = new Bucket[options.RateBucketCount];
        _globalLimit = options.GlobalRequestsPerMinute;
        _perIpLimit = options.PerIpRequestsPerMinute;
        _clock = clock ?? TimeProvider.System;
        _origin = _clock.GetTimestamp();
    }

    public int BucketCount => _buckets.Length;

    public bool TryAcquire(IPAddress? address)
    {
        // Only the middleware-resolved address is used. Never parse forwarding headers.
        // Hash collisions share a conservative quota rather than creating new state.
        Span<byte> hash = stackalloc byte[32];
        var bytes = (address?.MapToIPv6() ?? IPAddress.IPv6None).GetAddressBytes();
        SHA256.HashData(bytes, hash);
        var index = (int)(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hash) % (uint)_buckets.Length);
        var window = (long)(_clock.GetElapsedTime(_origin).TotalSeconds / 60);
        lock (_gate)
        {
            if (window != _window)
            {
                _window = window;
                _globalCount = 0;
            }
            ref var bucket = ref _buckets[index];
            if (bucket.Window != window || !bucket.Started)
                bucket = new Bucket { Window = window, Started = true };
            if (_globalCount >= _globalLimit || bucket.Count >= _perIpLimit)
                return false;
            _globalCount++;
            bucket.Count++;
            return true;
        }
    }

    private struct Bucket
    {
        public bool Started;
        public long Window;
        public int Count;
    }
}
