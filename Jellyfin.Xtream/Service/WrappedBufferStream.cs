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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Stream which writes to a self-overwriting internal ring buffer and
/// remembers when each part of the data arrived, so readers can start a
/// fixed number of seconds behind live.
/// </summary>
public class WrappedBufferStream : Stream
{
    private readonly object _sampleLock = new();
    private readonly LinkedList<(long Ms, long Bytes)> _samples = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _totalBytesWritten;
    private long _firstByteMs = -1;
    private long _lastReaderActivityMs = -1;
    private volatile bool _completed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WrappedBufferStream"/> class.
    /// </summary>
    /// <param name="bufferSize">Size in bytes of the internal buffer.</param>
    public WrappedBufferStream(int bufferSize)
    {
        Buffer = new byte[bufferSize];
    }

    /// <summary>
    /// Gets the maximal size in bytes of the ring buffer.
    /// </summary>
    public int BufferSize { get => Buffer.Length; }

#pragma warning disable CA1819
    /// <summary>
    /// Gets the internal buffer.
    /// </summary>
    public byte[] Buffer { get; }
#pragma warning restore CA1819

    /// <summary>
    /// Gets the number of bytes that have been written to this stream.
    /// </summary>
    public long TotalBytesWritten => Interlocked.Read(ref _totalBytesWritten);

    /// <summary>
    /// Gets a value indicating whether the writer has stopped for good.
    /// </summary>
    public bool IsCompleted => _completed;

    /// <summary>
    /// Gets the number of milliseconds since the first byte arrived, or -1 if nothing arrived yet.
    /// </summary>
    public long MillisecondsSinceFirstByte
    {
        get
        {
            long first = Interlocked.Read(ref _firstByteMs);
            return first < 0 ? -1 : _clock.ElapsedMilliseconds - first;
        }
    }

    /// <inheritdoc />
    public override long Position
    {
        get => TotalBytesWritten % BufferSize; set { }
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanWrite => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <summary>
    /// Gets the milliseconds since a reader last asked for data, or -1 if no reader ever did.
    /// </summary>
    public long MillisecondsSinceReaderActivity
    {
        get
        {
            long last = Interlocked.Read(ref _lastReaderActivityMs);
            return last < 0 ? -1 : _clock.ElapsedMilliseconds - last;
        }
    }

    /// <summary>
    /// Gets the milliseconds since this buffer was created.
    /// </summary>
    public long AgeMilliseconds => _clock.ElapsedMilliseconds;

    /// <summary>
    /// Records that a reader is still active.
    /// </summary>
    public void TouchReader() => Interlocked.Exchange(ref _lastReaderActivityMs, _clock.ElapsedMilliseconds);

    /// <summary>
    /// Marks the stream as finished, so blocked readers return end-of-stream.
    /// </summary>
    public void Complete() => _completed = true;

    /// <summary>
    /// Finds the byte position that was live <paramref name="secondsAgo"/> seconds ago,
    /// limited to what is still present in the ring buffer.
    /// </summary>
    /// <param name="secondsAgo">How many seconds behind live.</param>
    /// <returns>The absolute byte position.</returns>
    public long PositionSecondsAgo(double secondsAgo)
    {
        long total = TotalBytesWritten;
        long oldestAvailable = Math.Max(0, total - BufferSize + (BufferSize / 50)); // keep a 2% safety margin
        long targetMs = _clock.ElapsedMilliseconds - (long)(secondsAgo * 1000);
        long position = 0;

        lock (_sampleLock)
        {
            foreach (var sample in _samples)
            {
                if (sample.Ms > targetMs)
                {
                    break;
                }

                position = sample.Bytes;
            }
        }

        position = Math.Clamp(position, oldestAvailable, total);
        return position - (position % 188); // align to MPEG-TS packets (best effort)
    }

    /// <summary>
    /// Finds how many bytes had been written <paramref name="secondsAgo"/> seconds ago (not clamped to the ring buffer).
    /// </summary>
    /// <param name="secondsAgo">How many seconds behind live.</param>
    /// <returns>The absolute byte count written at that moment.</returns>
    public long WrittenSecondsAgo(double secondsAgo)
    {
        long targetMs = _clock.ElapsedMilliseconds - (long)(secondsAgo * 1000);
        long position = 0;
        lock (_sampleLock)
        {
            foreach (var sample in _samples)
            {
                if (sample.Ms > targetMs)
                {
                    break;
                }

                position = sample.Bytes;
            }
        }

        return Math.Min(position, TotalBytesWritten);
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        Write(new ReadOnlySpan<byte>(buffer, offset, count));
    }

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        long now = _clock.ElapsedMilliseconds;
        if (Interlocked.CompareExchange(ref _firstByteMs, now, -1) == -1)
        {
            // Mark where the very first data starts, so readers can start at byte 0.
            lock (_sampleLock)
            {
                _samples.AddLast((now, 0));
            }
        }

        int written = 0;
        while (written < buffer.Length)
        {
            int pos = (int)(TotalBytesWritten % BufferSize);
            int writable = Math.Min(buffer.Length - written, BufferSize - pos);
            buffer.Slice(written, writable).CopyTo(Buffer.AsSpan(pos, writable));
            written += writable;
            Interlocked.Add(ref _totalBytesWritten, writable);
        }

        RecordSample(now);
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Flush()
    {
        // Do nothing
    }

    private void RecordSample(long now)
    {
        lock (_sampleLock)
        {
            // One sample every 250 ms is plenty.
            if (_samples.Last == null || now - _samples.Last.Value.Ms >= 250)
            {
                _samples.AddLast((now, TotalBytesWritten));
            }

            // Drop samples that point to data no longer in the ring buffer.
            long oldest = TotalBytesWritten - BufferSize;
            while (_samples.First != null && _samples.First.Next != null && _samples.First.Next.Value.Bytes < oldest)
            {
                _samples.RemoveFirst();
            }
        }
    }
}
