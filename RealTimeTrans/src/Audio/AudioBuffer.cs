using RealTimeTrans.Models;

namespace RealTimeTrans.Audio;

/// <summary>
/// Thread-safe ring buffer for audio samples.
/// Stores raw PCM bytes and supports extracting fixed-duration chunks
/// with configurable overlap for transcription continuity.
/// </summary>
public class AudioBuffer
{
    private readonly object _lock = new();
    private byte[] _buffer;
    private int _writePos;
    private int _count;

    private readonly int _sampleRate;
    private readonly int _bytesPerSample;
    private readonly int _overlapBytes;

    /// <summary>
    /// Creates a new AudioBuffer.
    /// </summary>
    /// <param name="sampleRate">Audio sample rate in Hz (default 16000 for Whisper).</param>
    /// <param name="bytesPerSample">Bytes per sample, e.g. 2 for 16-bit PCM (default 2).</param>
    /// <param name="overlapSeconds">Overlap kept between consecutive chunks in seconds (default 1.0).</param>
    public AudioBuffer(int sampleRate = 16000, int bytesPerSample = 2, double overlapSeconds = 0.5)
    {
        _sampleRate = sampleRate;
        _bytesPerSample = bytesPerSample;
        // Pre-allocate 30 seconds worth of buffer space
        _buffer = new byte[sampleRate * bytesPerSample * 30];
        _overlapBytes = (int)(overlapSeconds * sampleRate * bytesPerSample);
    }

    /// <summary>
    /// Number of bytes currently stored in the buffer.
    /// </summary>
    public int Length
    {
        get { lock (_lock) { return _count; } }
    }

    /// <summary>
    /// Append audio data to the buffer.
    /// </summary>
    public void Write(byte[] data, int offset, int count)
    {
        lock (_lock)
        {
            EnsureCapacity(_count + count);

            // Copy data into the ring buffer, handling wrap-around
            int spaceToEnd = _buffer.Length - _writePos;
            if (count <= spaceToEnd)
            {
                Buffer.BlockCopy(data, offset, _buffer, _writePos, count);
            }
            else
            {
                Buffer.BlockCopy(data, offset, _buffer, _writePos, spaceToEnd);
                Buffer.BlockCopy(data, offset + spaceToEnd, _buffer, 0, count - spaceToEnd);
            }

            _writePos = (_writePos + count) % _buffer.Length;
            _count += count;
        }
    }

    /// <summary>
    /// Check whether the buffer holds at least <paramref name="durationSeconds"/> worth of audio.
    /// </summary>
    public bool HasEnoughData(double durationSeconds)
    {
        int requiredBytes = (int)(durationSeconds * _sampleRate * _bytesPerSample);
        lock (_lock) { return _count >= requiredBytes; }
    }

    /// <summary>
    /// Extract a chunk of audio of the requested duration.
    /// After extraction, <paramref name="overlapSeconds"/> worth of data
    /// (configured at construction) is retained so the next chunk overlaps
    /// slightly for transcription continuity.
    /// Returns null if there is not enough data.
    /// </summary>
    public AudioChunk? TryExtractChunk(double durationSeconds)
    {
        int chunkBytes = (int)(durationSeconds * _sampleRate * _bytesPerSample);

        lock (_lock)
        {
            if (_count < chunkBytes)
                return null;

            // Linearise the data we need from the ring buffer
            byte[] chunkData = new byte[chunkBytes];
            int readPos = (_writePos - _count + _buffer.Length) % _buffer.Length;

            int availableToEnd = _buffer.Length - readPos;
            if (chunkBytes <= availableToEnd)
            {
                Buffer.BlockCopy(_buffer, readPos, chunkData, 0, chunkBytes);
            }
            else
            {
                Buffer.BlockCopy(_buffer, readPos, chunkData, 0, availableToEnd);
                Buffer.BlockCopy(_buffer, 0, chunkData, availableToEnd, chunkBytes - availableToEnd);
            }

            // Keep overlap for continuity -- discard everything before the overlap window
            int discard = chunkBytes - _overlapBytes;
            if (discard > 0)
            {
                _count -= discard;
                // readPos advances by discard bytes; nothing else to do because
                // _writePos / _count already encode the live region.
            }

            var duration = TimeSpan.FromSeconds((double)chunkData.Length / (_sampleRate * _bytesPerSample));

            return new AudioChunk
            {
                Data = chunkData,
                SampleRate = _sampleRate,
                Channels = 1,
                BitsPerSample = (short)(_bytesPerSample * 8),
                Duration = duration
            };
        }
    }

    /// <summary>
    /// Read up to <paramref name="maxBytes"/> of available audio data.
    /// Used by streaming STT to read small chunks (~200ms) continuously.
    /// Returns null if no data is available.
    /// </summary>
    public byte[]? TryReadAvailable(int maxBytes)
    {
        lock (_lock)
        {
            if (_count == 0) return null;

            int toRead = Math.Min(_count, maxBytes);
            byte[] data = new byte[toRead];
            int readPos = (_writePos - _count + _buffer.Length) % _buffer.Length;

            int availableToEnd = _buffer.Length - readPos;
            if (toRead <= availableToEnd)
            {
                Buffer.BlockCopy(_buffer, readPos, data, 0, toRead);
            }
            else
            {
                Buffer.BlockCopy(_buffer, readPos, data, 0, availableToEnd);
                Buffer.BlockCopy(_buffer, 0, data, availableToEnd, toRead - availableToEnd);
            }

            _count -= toRead;
            return data;
        }
    }

    /// <summary>
    /// Discard all buffered audio.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _writePos = 0;
            _count = 0;
        }
    }

    // Ensure the internal array can hold at least <required> bytes.
    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
            return;

        int newSize = _buffer.Length * 2;
        while (newSize < required)
            newSize *= 2;

        byte[] newBuffer = new byte[newSize];

        // Linearise current data into the new buffer
        if (_count > 0)
        {
            int readPos = (_writePos - _count + _buffer.Length) % _buffer.Length;
            int availableToEnd = _buffer.Length - readPos;
            if (_count <= availableToEnd)
            {
                Buffer.BlockCopy(_buffer, readPos, newBuffer, 0, _count);
            }
            else
            {
                Buffer.BlockCopy(_buffer, readPos, newBuffer, 0, availableToEnd);
                Buffer.BlockCopy(_buffer, 0, newBuffer, availableToEnd, _count - availableToEnd);
            }
        }

        _buffer = newBuffer;
        _writePos = _count;
    }
}
