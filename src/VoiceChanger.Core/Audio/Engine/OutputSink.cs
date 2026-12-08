using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoiceChanger.Core.Audio.Devices;
using VoiceChanger.Core.Logging;

namespace VoiceChanger.Core.Audio.Engine;

/// <summary>
/// Pushes processed mono audio into a WASAPI render endpoint (virtual cable input or headphones),
/// handling sample-rate and channel conversion and slow clock drift between capture and render devices.
/// </summary>
public sealed class OutputSink : IDisposable
{
    private readonly ElasticRing _ring;
    private readonly WasapiOut _out;
    private readonly MMDevice _device;
    private readonly int _targetFill, _highWater;
    private volatile bool _disposed;

    public string DeviceId { get; }
    public string Name { get; }
    public int DeviceSampleRate { get; }
    public int DeviceChannels { get; }
    public float Volume { get => _ring.Volume; set => _ring.Volume = Math.Clamp(value, 0f, 2f); }
    public int DriftCorrections { get; private set; }
    public int BufferedSamples => _ring.Count;

    public event Action<OutputSink, Exception?>? Stopped;

    public OutputSink(DeviceManager devices, string deviceId, int sourceSampleRate, int bufferMs)
    {
        _device = devices.GetMMDevice(deviceId) ?? throw new InvalidOperationException("Output device not found");
        DeviceId = deviceId;
        Name = _device.FriendlyName;
        var mix = _device.AudioClient.MixFormat;
        DeviceSampleRate = mix.SampleRate;
        DeviceChannels = Math.Max(1, mix.Channels);

        _targetFill = sourceSampleRate * bufferMs * 2 / 1000;
        _highWater = sourceSampleRate * bufferMs * 8 / 1000;
        _ring = new ElasticRing(sourceSampleRate, sourceSampleRate * 4, _targetFill);

        ISampleProvider chain = _ring;
        if (DeviceSampleRate != sourceSampleRate)
            chain = new WdlResamplingSampleProvider(chain, DeviceSampleRate);
        chain = DeviceChannels switch
        {
            1 => chain,
            2 => new MonoToStereoSampleProvider(chain),
            _ => new MonoToMultiChannelProvider(chain, DeviceChannels)
        };

        _out = new WasapiOut(_device, AudioClientShareMode.Shared, true, Math.Max(bufferMs * 2, 30));
        _out.PlaybackStopped += OnPlaybackStopped;
        _out.Init(chain.ToWaveProvider());
        // pre-fill so the first WASAPI pulls do not underrun
        _ring.WriteZeros(_targetFill);
        _out.Play();
        Log.Info("Output", $"Sink started: {Name} ({DeviceSampleRate} Hz, {DeviceChannels} ch, src {sourceSampleRate} Hz, buffer {bufferMs} ms)");
    }

    private int _loggedUnderruns;

    public void Write(ReadOnlySpan<float> mono)
    {
        if (_disposed) return;
        int fill = _ring.Count;
        if (fill > _highWater * 3)
        {
            // pathological backlog (device stalled): hard reset to the target fill
            _ring.Discard(fill - _targetFill);
            DriftCorrections++;
            Log.Debug("Output", $"{Name}: backlog reset #{DriftCorrections} ({fill} samples)");
        }
        // normal clock drift is absorbed smoothly by the ring's adaptive read rate
        _ring.Write(mono);

        int underruns = _ring.Underruns;
        if (underruns != _loggedUnderruns && (underruns <= 5 || underruns % 100 == 0))
            Log.Debug("Output", $"{Name}: underrun #{underruns} (buffer ran dry, faded out and refilled)");
        _loggedUnderruns = underruns;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed) return;
        if (e.Exception != null) Log.Warn("Output", $"Sink {Name} stopped: {e.Exception.Message}");
        Stopped?.Invoke(this, e.Exception);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _out.PlaybackStopped -= OnPlaybackStopped; _out.Stop(); } catch { /* ignore */ }
        try { _out.Dispose(); } catch { /* ignore */ }
        try { _device.Dispose(); } catch { /* ignore */ }
    }

    /// <summary>Copies a mono source to N output channels.</summary>
    private sealed class MonoToMultiChannelProvider : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly int _ch;
        private float[] _tmp = Array.Empty<float>();

        public MonoToMultiChannelProvider(ISampleProvider src, int channels)
        {
            _src = src; _ch = channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / _ch;
            if (_tmp.Length < frames) _tmp = new float[frames];
            int got = _src.Read(_tmp, 0, frames);
            for (int f = 0; f < got; f++)
                for (int c = 0; c < _ch; c++)
                    buffer[offset + f * _ch + c] = _tmp[f];
            return got * _ch;
        }
    }
}
