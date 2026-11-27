// Copyright (C) 2022  Kevin Jilissen
// Buffer/time-shift additions (C) 2026 – based on Jellyfin.Xtream.

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Reader for a <see cref="WrappedBufferStream"/> that plays a fixed number of
/// seconds behind live. The gap between the reader and live is the reserve that
/// covers drop-outs from the provider.
/// </summary>
public class WrappedBufferReadStream : Stream
{
    private const int PollMs = 20;

    // Let the player grab a few seconds at once at start-up (ffmpeg probing) and after each wait.
    private const double BurstSeconds = 2;

    // Longest pause used to rebuild reserve after it ran completely dry.
    private const double MaxRebufferSeconds = 10;

    // If this many bytes pass without any MPEG-TS clock (PCR), fall back to arrival-time pacing.
    private const long NoPcrFallbackBytes = 4 * 1024 * 1024;

    private readonly WrappedBufferStream _sourceBuffer;
    private readonly double _delaySeconds;
    private readonly Stopwatch _clock = new();
    private bool _started;
    private bool _usePcr = true;
    private bool _hasTimeBase;
    private double _offset;
    private double _lastPcr;
    private double _rebufferUntil;
    private long _bytesSincePcr;

    /// <summary>
    /// Initializes a new instance of the <see cref="WrappedBufferReadStream"/> class.
    /// </summary>
    /// <param name="sourceBuffer">The source buffer to read from.</param>
    /// <param name="delaySeconds">How many seconds behind live playback should run.</param>
    public WrappedBufferReadStream(WrappedBufferStream sourceBuffer, double delaySeconds)
    {
        _sourceBuffer = sourceBuffer;
        _delaySeconds = Math.Max(0, delaySeconds);
    }

    /// <summary>
    /// Gets the virtual position in the source buffer.
    /// </summary>
    public long ReadHead { get; private set; }

    /// <inheritdoc />
    public override long Position
    {
        get => ReadHead % _sourceBuffer.BufferSize; set { }
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

#pragma warning disable CA1065
    /// <inheritdoc />
    public override long Length { get => throw new NotSupportedException(); }
#pragma warning restore CA1065

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(new Span<byte>(buffer, offset, count));
    }

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        while (true)
        {
            int result = TryRead(buffer);
            if (result >= 0)
            {
                return result;
            }

            Thread.Sleep(PollMs);
        }
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int result = TryRead(buffer.Span);
            if (result >= 0)
            {
                return result;
            }

            await Task.Delay(PollMs, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Flush()
    {
        // Do nothing
    }

    /// <summary>
    /// Tries to read. Returns the number of bytes read, 0 at end of stream, or -1 if the caller must wait.
    /// </summary>
    private int TryRead(Span<byte> destination)
    {
        if (destination.Length == 0)
        {
            return 0;
        }

        _sourceBuffer.TouchReader();

        if (!_started)
        {
            long since = _sourceBuffer.MillisecondsSinceFirstByte;
            if (since < 0 || since < (_delaySeconds + BurstSeconds) * 1000)
            {
                // Still filling the start buffer.
                return _sourceBuffer.IsCompleted ? 0 : -1;
            }

            // Start delay + burst behind live, so the reserve is still the full delay after the start-up burst.
            ReadHead = _sourceBuffer.PositionSecondsAgo(_delaySeconds + BurstSeconds);
            _started = true;
            _clock.Start();
        }

        int size = _sourceBuffer.BufferSize;
        long total = _sourceBuffer.TotalBytesWritten;
        double now = _clock.Elapsed.TotalSeconds;

        if (total - ReadHead > size - (size / 50))
        {
            // The reader fell so far behind that its data is being overwritten. Jump forward.
            ReadHead = _sourceBuffer.PositionSecondsAgo(_delaySeconds);
            _hasTimeBase = false;
        }

        if (now < _rebufferUntil)
        {
            return -1;
        }

        long available = total - ReadHead;
        if (available <= 0)
        {
            if (_sourceBuffer.IsCompleted)
            {
                return 0;
            }

            if (_usePcr)
            {
                // Reserve ran dry: rebuild some reserve before continuing instead of stuttering.
                _rebufferUntil = now + Math.Min(_delaySeconds, MaxRebufferSeconds);
                _hasTimeBase = false;
            }

            return -1;
        }

        int allowed = (int)Math.Min(destination.Length, available);
        if (_usePcr)
        {
            allowed = PcrLimit(allowed, now);
        }
        else
        {
            // Fallback for streams without PCR: pace by arrival time.
            long limit = _sourceBuffer.WrittenSecondsAgo(Math.Max(0, _delaySeconds - BurstSeconds));
            allowed = (int)Math.Min(allowed, Math.Max(0, limit - ReadHead));
        }

        if (allowed <= 0)
        {
            return -1;
        }

        long start = ReadHead;
        int copied = 0;
        while (copied < allowed)
        {
            int pos = (int)((start + copied) % size);
            int readable = Math.Min(allowed - copied, size - pos);
            _sourceBuffer.Buffer.AsSpan(pos, readable).CopyTo(destination.Slice(copied, readable));
            copied += readable;
        }

        // If the writer lapped us while copying, the copied data may be corrupt; discard and jump.
        if (_sourceBuffer.TotalBytesWritten - start > size)
        {
            ReadHead = _sourceBuffer.PositionSecondsAgo(_delaySeconds);
            _hasTimeBase = false;
            return -1;
        }

        ReadHead = start + copied;
        _bytesSincePcr += copied;
        if (_bytesSincePcr > NoPcrFallbackBytes)
        {
            // No MPEG-TS clock found: not a TS stream. Use arrival-time pacing instead.
            _usePcr = false;
        }

        return copied;
    }

    /// <summary>
    /// Scans MPEG-TS packets from the read head and returns how many bytes may be delivered now,
    /// so that the stream is released at real-time speed according to its own clock (PCR).
    /// </summary>
    private int PcrLimit(int max, double now)
    {
        byte[] buf = _sourceBuffer.Buffer;
        int size = buf.Length;
        long end = ReadHead + max;
        long p = ReadHead;
        Span<byte> header = stackalloc byte[12];

        while (p + 188 <= end)
        {
            if (buf[(int)(p % size)] != 0x47)
            {
                p++; // Not in sync; skip forward one byte (bytes are still delivered).
                continue;
            }

            for (int i = 0; i < header.Length; i++)
            {
                header[i] = buf[(int)((p + i) % size)];
            }

            int adaptation = (header[3] >> 4) & 0x3;
            if ((adaptation & 0x2) != 0 && header[4] >= 7 && (header[5] & 0x10) != 0)
            {
                long pcrBase = ((long)header[6] << 25) | ((long)header[7] << 17) | ((long)header[8] << 9) | ((long)header[9] << 1) | ((long)header[10] >> 7);
                double pcr = pcrBase / 90000.0;
                _bytesSincePcr = 0;

                if (!_hasTimeBase)
                {
                    // Map this packet to "now".
                    _offset = now - pcr;
                    _hasTimeBase = true;
                }
                else if (pcr - _lastPcr > 5 || pcr - _lastPcr < -1)
                {
                    // Clock jump (reconnect or wrap-around): continue seamlessly from the last media time.
                    _offset = (_lastPcr + _offset) - pcr;
                }

                _lastPcr = pcr;
                if (pcr + _offset > now + BurstSeconds)
                {
                    return (int)(p - ReadHead);
                }
            }

            p += 188;
        }

        return max;
    }
}
