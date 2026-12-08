using NAudio.Wave;

namespace VoiceChanger.Core.Audio.Engine;

/// <summary>
/// Thread-safe mono float ring buffer between a capture clock (writer) and a render clock (reader),
/// exposed as an ISampleProvider. Clock drift is absorbed by reading at a slightly adjusted rate
/// (at most ±0.5 %, linear interpolation) that steers the fill level towards a target, so no samples
/// are ever dropped or inserted abruptly. On an underrun the output fades to silence and stays silent
/// until the target fill is reached again, then fades back in: no clicks in either direction.
/// </summary>
public sealed class ElasticRing : ISampleProvider
{
    private const float MaxRateDeviation = 0.005f;   // ±0.5 % ≈ ±9 cents, inaudible on speech
    private const float RateGain = 0.004f;           // rate offset per 100 % fill error
    private const float RateIntegralGain = 0.00002f; // per Read() call: removes the steady fill offset a constant drift leaves
    private const float RateSmoothing = 0.05f;       // per Read() call

    private readonly float[] _buf;
    private readonly object _lock = new();
    private readonly int _targetFill;
    private readonly int _fadeLength;
    private int _read, _write, _count;
    private double _frac;
    private float _rate = 1f;
    private float _integral;
    private bool _priming = true;
    private int _fadeIn;
    private float _last;

    public ElasticRing(int sampleRate, int capacity, int targetFill)
    {
        _buf = new float[Math.Max(capacity, 4)];
        _targetFill = Math.Clamp(targetFill, 2, _buf.Length / 2);
        _fadeLength = Math.Max(1, sampleRate / 200);   // 5 ms
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }
    public float Volume { get; set; } = 1f;
    public int TargetFill => _targetFill;
    public int Count { get { lock (_lock) return _count; } }
    public int Underruns { get; private set; }
    /// <summary>Current read-rate factor (1 = nominal); above 1 means the backlog is being drained.</summary>
    public float Rate { get { lock (_lock) return _rate; } }

    public void Write(ReadOnlySpan<float> data)
    {
        lock (_lock)
        {
            foreach (var v in data)
            {
                if (_count == _buf.Length) { _read = (_read + 1) % _buf.Length; _count--; }
                _buf[_write] = v;
                _write = (_write + 1) % _buf.Length;
                _count++;
            }
        }
    }

    public void WriteZeros(int n)
    {
        Span<float> z = stackalloc float[Math.Min(n, 1024)];
        while (n > 0) { int c = Math.Min(n, z.Length); Write(z.Slice(0, c)); n -= c; }
    }

    public void Discard(int n)
    {
        lock (_lock)
        {
            n = Math.Min(n, _count);
            _read = (_read + n) % _buf.Length;
            _count -= n;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            float vol = Volume;
            int i = 0;

            if (_priming)
            {
                if (_count < _targetFill)
                {
                    Array.Clear(buffer, offset, count);
                    return count;
                }
                _priming = false;
                _fadeIn = 0;
                _frac = 0;
                _rate = 1f + _integral;   // keep the learned drift across a refill
            }

            float error = (_count - _targetFill) / (float)_targetFill;
            _integral = Math.Clamp(_integral + error * RateIntegralGain, -MaxRateDeviation, MaxRateDeviation);
            float wanted = 1f + Math.Clamp(_integral + error * RateGain, -MaxRateDeviation, MaxRateDeviation);
            _rate += RateSmoothing * (wanted - _rate);

            for (; i < count; i++)
            {
                if (_count < 2) break;
                float a = _buf[_read];
                float b = _buf[(_read + 1) % _buf.Length];
                float y = a + (b - a) * (float)_frac;
                if (_fadeIn < _fadeLength) y *= ++_fadeIn / (float)_fadeLength;
                _last = y;
                buffer[offset + i] = y * vol;

                _frac += _rate;
                while (_frac >= 1.0 && _count >= 2)
                {
                    _frac -= 1.0;
                    _read = (_read + 1) % _buf.Length;
                    _count--;
                }
            }

            if (i < count)
            {
                // underrun: fade the last sample out instead of jumping to zero, then wait for a full refill
                Underruns++;
                _priming = true;
                int fade = Math.Min(_fadeLength, count - i);
                for (int k = 0; k < fade; k++, i++)
                    buffer[offset + i] = _last * (1f - (k + 1) / (float)fade) * vol;
                Array.Clear(buffer, offset + i, count - i);
                _last = 0;
            }
            return count;
        }
    }
}
