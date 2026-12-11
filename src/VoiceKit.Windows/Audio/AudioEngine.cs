using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceKit.Core;

namespace VoiceKit.Windows.Audio;

public sealed record AudioDevice(string Id, string Name)
{
    public override string ToString() => Name;
}
public sealed record AudioDiagnostics(double CaptureQueuedMs, double MonitorQueuedMs, long CaptureDrops,
    long MonitorDrops, long Underruns, long Resyncs, double CapturePpm, double MonitorPpm,
    double ProcessingMs, double BlockMs, float InputPeak, float OutputPeak, long RejectedSounds);

/// <summary>The cable's render callback owns the DSP graph. Capture/monitor never run DSP twice.</summary>
public sealed class AudioEngine : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _captureDevice, _outputDevice, _monitorDevice;
    private WasapiCapture? _capture;
    private WasapiOut? _output, _monitor;
    private SpscAudioBuffer? _captureBuffer, _monitorBuffer;
    private AdaptiveReader? _captureReader, _monitorReader;
    private int _captureRate;
    private bool _floating, _guitar;
    private int _tailFrames, _tailEpoch, _muteEpoch;
    private float _guitarMonitor = .6f;
    // About 0.35 s at 48 kHz: mutes leftovers of the previous effect while the player is silent.
    private const int TailSamples = SoundMixer.SampleRate * 35 / 100;
    private int _bits, _channels, _stride;
    private int _disposing, _faulted;
    private double _processingMs, _blockMs;
    private float _inputPeak, _outputPeak;
    public VoiceGraph Graph { get; } = new();
    public GuitarGraph Guitar { get; } = new();
    public bool IsGuitar => _guitar;
    /// <summary>Headphone level lives in the host for both paths; publishes without a click.</summary>
    public void SetMonitorGain(double gain) => Volatile.Write(ref _guitarMonitor, (float)Math.Clamp(gain, 0, 2));
    public event Action<string>? Faulted;

    public static IReadOnlyList<AudioDevice> Devices(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device) result.Add(new(device.ID, device.FriendlyName));
        }
        return result;
    }
    public void Start(AppSettings settings)
    {
        if (_capture is not null) throw new InvalidOperationException("Движок уже запущен.");
        if (string.IsNullOrWhiteSpace(settings.CaptureId) || string.IsNullOrWhiteSpace(settings.OutputId))
            throw new InvalidOperationException("Выбери микрофон и выход CABLE Input.");
        if (settings.OutputId == settings.MonitorId)
            throw new InvalidOperationException("Выход передачи и прослушивания должны быть разными устройствами.");
        try
        {
            int bufferMs = Math.Clamp(settings.BufferMs, 10, 100);
            var guitar = settings.Guitar;
            _guitar = guitar.Enabled;
            Graph.Publish(settings.Audio);
            _guitarMonitor = (float)Math.Clamp(settings.Audio.MonitorGain, 0, 2);
            if (_guitar)
            {
                Guitar.Publish(guitar);
                Guitar.SetMuted(settings.Audio.MicMuted);
            }
            _captureDevice = _enumerator.GetDevice(settings.CaptureId);
            _outputDevice = _enumerator.GetDevice(settings.OutputId);
            if (_captureDevice.DataFlow != DataFlow.Capture || _outputDevice.DataFlow != DataFlow.Render)
                throw new InvalidOperationException("Неправильное направление аудиоустройства.");
            if (_captureDevice.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Вход VB-CABLE запрещён как микрофон: возможна обратная связь. Выбери физический микрофон.");
            if (_guitar && string.IsNullOrWhiteSpace(settings.MonitorId))
                throw new InvalidOperationException("Гитарному режиму нужны наушники: без прямого прослушивания играть с эффектами невозможно.");
            _capture = new WasapiCapture(_captureDevice, true, bufferMs);
            var format = _capture.WaveFormat;
            _captureRate = format.SampleRate;
            _bits = format.BitsPerSample;
            _channels = format.Channels;
            _stride = format.BlockAlign;
            var encoding = format.Encoding;
            if (format is WaveFormatExtensible extensible)
            {
                if (CaptureFormat.IsFloatSubFormat(extensible.SubFormat)) encoding = WaveFormatEncoding.IeeeFloat;
                else if (CaptureFormat.IsPcmSubFormat(extensible.SubFormat)) encoding = WaveFormatEncoding.Pcm;
            }
            (_floating, _bits) = CaptureFormat.Decode(_bits, encoding == WaveFormatEncoding.IeeeFloat, encoding == WaveFormatEncoding.Pcm);
            _captureBuffer = new(_captureRate);
            // Guitar mode trades queue margin for latency: diagnostics still show underruns/resyncs,
            // and raising the buffer setting restores the full target for a struggling machine.
            // One UI step of buffer has to cover two clocks (capture and output) that drift apart and
            // the OS scheduler's worst-case callback delay. A quarter of the setting is too thin: any
            // hiccup starves the reader, and GuitarGraph fades in at -120 dB after a resync, which is
            // heard as a rasp, not as a gap. Spend the latency once, hear the guitar instead.
            int targetCapture = _captureRate * bufferMs / 1000 + _captureRate / 100;
            _captureReader = new(_captureBuffer, _captureRate, SoundMixer.SampleRate, targetCapture);
            if (!string.IsNullOrEmpty(settings.MonitorId))
            {
                _monitorDevice = _enumerator.GetDevice(settings.MonitorId);
                if (_guitar && _monitorDevice.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Прослушивание гитары не может идти в VB-CABLE: выбери наушники.");
                _monitorBuffer = new(SoundMixer.SampleRate);
                int targetMonitor = SoundMixer.SampleRate * bufferMs / 1000 + SoundMixer.SampleRate / 100;
                _monitorReader = new(_monitorBuffer, SoundMixer.SampleRate, SoundMixer.SampleRate, targetMonitor);
                _monitor = new WasapiOut(_monitorDevice, AudioClientShareMode.Shared, true, bufferMs);
                _monitor.Init(new MonitorProvider(this).ToWaveProvider());
                _monitor.PlaybackStopped += OnPlaybackStopped;
            }
            _output = new WasapiOut(_outputDevice, AudioClientShareMode.Shared, true, bufferMs);
            _output.Init(new MasterProvider(this).ToWaveProvider());
            _output.PlaybackStopped += OnPlaybackStopped;
            _capture.DataAvailable += OnCapture;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();
            _monitor?.Play();
            _output.Play();
        }
        catch { Dispose(); throw; }
    }
    private void OnCapture(object? sender, WaveInEventArgs e)
    {
        if (Volatile.Read(ref _disposing) != 0 || _captureBuffer is null) return;
        int bytes = _bits / 8;
        for (int offset = 0; offset + _stride <= e.BytesRecorded; offset += _stride)
        {
            float mono = 0;
            for (int ch = 0; ch < _channels; ch++)
            {
                int p = offset + ch * bytes;
                float sample;
                if (_floating) sample = BitConverter.ToSingle(e.Buffer, p);
                else if (_bits == 16) sample = BitConverter.ToInt16(e.Buffer, p) / 32768f;
                else if (_bits == 24)
                {
                    int n = e.Buffer[p] | (e.Buffer[p + 1] << 8) | (e.Buffer[p + 2] << 16);
                    sample = ((n << 8) >> 8) / 8388608f;
                }
                else sample = BitConverter.ToInt32(e.Buffer, p) / 2147483648f;
                mono += float.IsFinite(sample) ? Math.Clamp(sample, -8, 8) / _channels : 0;
            }
            _captureBuffer.Write(mono);
        }
    }
    private sealed class MasterProvider(AudioEngine owner) : ISampleProvider
    {
        // Same declicking ceiling as VoiceKit.Core's DspMath.Limit, which is internal to that assembly.
        // Last resort only: the graphs already limit their own output, so this should idle near unity.
        private float _transmissionGain = 1;
        private static float Ceiling(ref float gain, float value)
        {
            if (!float.IsFinite(value)) return 0;
            float magnitude = Math.Abs(value);
            float target = magnitude > .92f ? .92f / magnitude : 1f;
            if (target < gain) gain += (target - gain) * .5f;
            else gain += (target - gain) * .0008f;
            return value * gain;
        }
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SoundMixer.SampleRate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            long start = Stopwatch.GetTimestamp();
            owner.Graph.BeginBlock();
            // Without this the guitar path kept its default Clean snapshot forever.
            if (owner._guitar) owner.Guitar.BeginBlock();
            float inputPeak = 0, outputPeak = 0;
            int end = offset + count;
            bool guitar = owner._guitar;
            if (guitar)
            {
                // A new effect starts from silence only while the guitar itself is quiet; see TailSamples.
                int epoch = owner.Guitar.EffectEpoch;
                if (epoch != owner._tailEpoch) { owner._tailEpoch = epoch; owner._tailFrames = 0; }
                // Mute must kill what is already inside the delay line, not just stop feeding it.
                int mute = owner.Guitar.MuteEpoch;
                if (mute != owner._muteEpoch) { owner._muteEpoch = mute; owner._tailFrames = 0; }
                bool purge = owner._tailFrames < TailSamples;
                int frames = 0;
                for (int i = offset; i + 1 < end; i += 2, frames++)
                {
                    float input = owner._captureReader!.Read();
                    inputPeak = Math.Max(inputPeak, Math.Abs(input));
                    // A note arriving mid-block cancels the fade immediately: never swallow the attack.
                    if (purge && Math.Abs(input) > .02f) purge = false;
                    if (owner.Graph.IsPanicked || owner.Guitar.IsPanicked) { buffer[i] = buffer[i + 1] = 0; owner._monitorBuffer?.Write(0); continue; }
                    owner.Guitar.Process(input, out float output, out float monitor);
                    // The monitor tap already went through the graph's limiter; a second one only costs level.
                    monitor *= owner._guitarMonitor;
                    output = Ceiling(ref _transmissionGain, output);
                    if (purge) { output = 0; monitor = 0; }
                    outputPeak = Math.Max(outputPeak, Math.Abs(output));
                    buffer[i] = buffer[i + 1] = output;
                    owner._monitorBuffer?.Write(monitor);
                }
                // The fade starts on silence and is cancelled by the first note, so playing is never muted.
                owner._tailFrames = inputPeak > .02f ? 0 : Math.Min(TailSamples, owner._tailFrames + frames);
            }
            else
            {
                for (int i = offset; i + 1 < end; i += 2)
                {
                    float input = owner._captureReader!.Read();
                    owner.Graph.Process(input, out float output, out float monitor);
                    output = Ceiling(ref _transmissionGain, output);
                    inputPeak = Math.Max(inputPeak, Math.Abs(input));
                    outputPeak = Math.Max(outputPeak, Math.Abs(output));
                    buffer[i] = buffer[i + 1] = output;
                    owner._monitorBuffer?.Write(monitor);
                }
            }
            if ((count & 1) != 0) buffer[end - 1] = 0;
            Volatile.Write(ref owner._inputPeak, inputPeak);
            Volatile.Write(ref owner._outputPeak, outputPeak);
            Volatile.Write(ref owner._processingMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            Volatile.Write(ref owner._blockMs, count * 1000.0 / 2 / SoundMixer.SampleRate);
            return count;
        }
    }
    private sealed class MonitorProvider(AudioEngine owner) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SoundMixer.SampleRate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            int end = offset + count;
            for (int i = offset; i + 1 < end; i += 2)
            {
                float value = owner._monitorReader!.Read();
                buffer[i] = buffer[i + 1] = owner.Graph.IsPanicked || owner.Guitar.IsPanicked ? 0 : value;
            }
            if ((count & 1) != 0) buffer[end - 1] = 0;
            return count;
        }
    }
    private void OnPlaybackStopped(object? sender, StoppedEventArgs e) => ReportFault(e.Exception?.Message ?? "Выходное устройство остановилось.");
    private void OnRecordingStopped(object? sender, StoppedEventArgs e) => ReportFault(e.Exception?.Message ?? "Микрофон остановился.");
    private void ReportFault(string message)
    {
        if (Volatile.Read(ref _disposing) == 0 && Interlocked.Exchange(ref _faulted, 1) == 0)
        {
            Graph.SetPanic(true);
            Guitar.SetPanic(true);
            Faulted?.Invoke(message); // subscriber must marshal to UI; never dispose here
        }
    }
    public AudioDiagnostics Diagnostics => new(
        (_captureBuffer?.Count ?? 0) * 1000.0 / Math.Max(1, _captureRate),
        (_monitorBuffer?.Count ?? 0) * 1000.0 / SoundMixer.SampleRate,
        _captureBuffer?.DroppedSamples ?? 0, _monitorBuffer?.DroppedSamples ?? 0,
        (_captureReader?.Underruns ?? 0) + (_monitorReader?.Underruns ?? 0),
        (_captureReader?.Resyncs ?? 0) + (_monitorReader?.Resyncs ?? 0),
        _captureReader?.CorrectionPpm ?? 0, _monitorReader?.CorrectionPpm ?? 0,
        Volatile.Read(ref _processingMs), Volatile.Read(ref _blockMs),
        Volatile.Read(ref _inputPeak), Volatile.Read(ref _outputPeak), Graph.Sounds.RejectedCommands);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        Graph.SetPanic(true);
        Guitar.SetPanic(true);
        // Each resource is attempted independently, including after device removal.
        static void Release(Action dispose) { try { dispose(); } catch (Exception ex) { Debug.WriteLine(ex); } }
        if (_output is not null) { Release(_output.Stop); Release(_output.Dispose); }
        if (_monitor is not null) { Release(_monitor.Stop); Release(_monitor.Dispose); }
        if (_capture is not null) { Release(_capture.StopRecording); Release(_capture.Dispose); }
        if (_captureDevice is not null) Release(_captureDevice.Dispose);
        if (_outputDevice is not null) Release(_outputDevice.Dispose);
        if (_monitorDevice is not null) Release(_monitorDevice.Dispose);
        Release(_enumerator.Dispose);
    }
}
