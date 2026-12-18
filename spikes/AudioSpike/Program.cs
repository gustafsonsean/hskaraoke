using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using AudioSpike;

// HS Karaoke Phase 0 audio spike: how fast can a mic reach the speakers on this PC?
//   list                      show capture/render devices and their WASAPI periods
//   measure [opts]            play clicks, hear them through the mic, report round-trip latency
//   monitor [opts]            live mic → speaker pass-through (USE HEADPHONES) with stats
// options: --in N  --out N  --buffer MS  --clicks N  --seconds N  --gain X  --echo  --raw (bypass Windows mic effects)  --standard (disable IAudioClient3)

var cmd = args.FirstOrDefault() ?? "help";
var opt = Options.Parse(args.Skip(1).ToArray());
var en = new MMDeviceEnumerator();
var inputs = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
var outputs = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();

switch (cmd)
{
    case "list": List(); break;
    case "measure": Measure(); break;
    case "monitor": Monitor(); break;
    default:
        Console.WriteLine("usage: AudioSpike list | measure [--in N] [--out N] [--buffer MS] [--clicks N] [--raw] [--standard]\n" +
                          "                  | monitor [--in N] [--out N] [--buffer MS] [--seconds N] [--gain X] [--echo]");
        break;
}

void List()
{
    void Dump(string kind, List<MMDevice> list, DataFlow flow)
    {
        var def = en.HasDefaultAudioEndpoint(flow, Role.Multimedia) ? en.GetDefaultAudioEndpoint(flow, Role.Multimedia).ID : "";
        Console.WriteLine($"{kind}:");
        for (var i = 0; i < list.Count; i++)
        {
            var d = list[i];
            using var c = d.CreateAudioClient();
            var f = c.MixFormat;
            Console.WriteLine($"  [{i}]{(d.ID == def ? "*" : " ")} {d.FriendlyName}");
            Console.WriteLine($"        mix {f.SampleRate} Hz, {f.Channels} ch, {f.BitsPerSample}-bit {f.Encoding}; " +
                              $"period default {c.DefaultDevicePeriod / 10000.0:F1} ms, min {c.MinimumDevicePeriod / 10000.0:F1} ms");
        }
    }
    Dump("Capture (--in)", inputs, DataFlow.Capture);
    Dump("Render (--out)", outputs, DataFlow.Render);
    Console.WriteLine("  * = Windows default");
}

WaveFormat MixFormat(MMDevice d) { using var c = d.CreateAudioClient(); return c.MixFormat; }

WasapiPlayer BuildPlayer(MMDevice d) =>
    new WasapiPlayerBuilder().WithDevice(d).WithSharedMode().WithEventSync()
        .WithLowLatency(!opt.Standard).WithLatency(opt.BufferMs).Build();

WasapiRecorder BuildRecorder(MMDevice d)
{
    var b = new WasapiRecorderBuilder().WithDevice(d).WithSharedMode().WithEventSync()
        .WithLowLatency(!opt.Standard).WithBufferLength(opt.BufferMs);
    if (opt.Raw) b = b.WithRawMode();
    return b.Build();
}

void Report(WasapiPlayer p, WasapiRecorder r)
{
    Console.WriteLine($"output: {p.LatencyMilliseconds} ms, IAudioClient3 low-latency {(p.LowLatencyActive ? "ACTIVE" : "off")}" +
                      (p.LowLatencyUnavailableReason is { } a ? $" ({a})" : ""));
    Console.WriteLine($"input : {r.LatencyMilliseconds} ms, IAudioClient3 low-latency {(r.LowLatencyActive ? "ACTIVE" : "off")}" +
                      (r.LowLatencyUnavailableReason is { } b ? $" ({b})" : "") + $", format {r.WaveFormat}\n");
}

void WarnIfHandsFree(WaveFormat f)
{
    if (f.SampleRate <= 16000)
        Console.WriteLine($"NOTE: input runs at {f.SampleRate} Hz, typical of a Bluetooth/wireless headset hands-free mic,\n" +
                          "      which adds roughly 100–200 ms by itself. Use a wired or USB mic for meaningful numbers.\n");
}

// --in / --out accept an index from `list` or part of the device name (e.g. --in "Microphone Array").
MMDevice Pick(List<MMDevice> list, string? sel, DataFlow flow)
{
    if (sel is null) return en.GetDefaultAudioEndpoint(flow, Role.Multimedia);
    if (int.TryParse(sel, out var i)) return list[i];
    return list.FirstOrDefault(d => d.FriendlyName.Contains(sel, StringComparison.OrdinalIgnoreCase))
           ?? throw new ArgumentException($"No {flow} device matches \"{sel}\". Run `list` to see names.");
}

void Measure()
{
    var inDev = Pick(inputs, opt.In, DataFlow.Capture);
    var outDev = Pick(outputs, opt.Out, DataFlow.Render);
    Console.WriteLine($"in : {inDev.FriendlyName}\nout: {outDev.FriendlyName}\nbuffer request: {opt.BufferMs} ms");
    Console.WriteLine("Speakers must be audible to the mic (not headphones). Keep the room quiet; volume ~50%.\n");

    var outFmt = MixFormat(outDev);
    var clicks = new ClickSource(outFmt.SampleRate, outFmt.Channels);
    using var wasOut = BuildPlayer(outDev);
    wasOut.Init(new SampleToWaveProvider(clicks));

    using var cap = BuildRecorder(inDev);
    var inFmt = cap.WaveFormat;
    var detector = new OnsetDetector(inFmt.SampleRate);
    var results = new List<double>();
    var done = new ManualResetEventSlim();
    float[] mono = [];

    cap.DataAvailable += (data, _, _, qpc100ns) =>
    {
        var n = SampleConvert.ToMono(data, inFmt, ref mono);
        var q = detector.Find(mono, n);
        if (q < 0) return;
        // WASAPI stamps each packet with the QPC time of its first frame (100 ns units).
        var first = qpc100ns > 0 ? (long)(qpc100ns / 1e7 * Stopwatch.Frequency)
                                 : Stopwatch.GetTimestamp() - (long)(n / (double)inFmt.SampleRate * Stopwatch.Frequency);
        var onset = first + (long)(q / (double)inFmt.SampleRate * Stopwatch.Frequency);
        if (!clicks.TryMatch(onset, out var emitted)) return;
        var ms = (onset - emitted) * 1000.0 / Stopwatch.Frequency;
        // Sound can't reach the mic faster than the output buffer drains; this is an echo or noise.
        if (ms < 3) { Console.WriteLine($"  (ignored implausible {ms:F1} ms match)"); return; }
        results.Add(ms);
        Console.WriteLine($"  click {results.Count,2}: {ms,6:F1} ms");
        if (results.Count >= opt.Clicks) done.Set();
    };

    cap.StartRecording();   // recorder initialises lazily, so report only after this
    Report(wasOut, cap);
    WarnIfHandsFree(inFmt);
    wasOut.Play();
    var finished = done.Wait(TimeSpan.FromSeconds(opt.Clicks * 0.6 + 8));
    wasOut.Stop();
    cap.StopRecording();

    if (results.Count < 3)
    {
        Console.WriteLine("\nToo few clicks detected. Raise speaker volume, move the mic closer, or pick a different --in/--out.");
        return;
    }
    results.Sort();
    var med = results[results.Count / 2];
    var capPeriod = cap.LatencyMilliseconds;
    Console.WriteLine($"\nRound trip (output buffer → speaker → air → mic → capture): " +
                      $"median {med:F1} ms, min {results[0]:F1}, max {results[^1]:F1}, n={results.Count}{(finished ? "" : " (timed out)")}");
    Console.WriteLine($"Estimated live-monitor latency ≈ round trip + one capture period ≈ {med + capPeriod:F1} ms");
    Console.WriteLine("Excludes any extra delay added by a TV/soundbar after the PC output. Accuracy ≈ ±1 device period.");
    Console.WriteLine(med + capPeriod <= 20 ? "RESULT: within the 20 ms target." :
                      med + capPeriod <= 30 ? "RESULT: 20–30 ms — usable with echo/reverb; try --buffer 3 or another device." :
                      "RESULT: over 30 ms — consider a USB audio interface or the hardware-mixer fallback.");
}

void Monitor()
{
    var inDev = Pick(inputs, opt.In, DataFlow.Capture);
    var outDev = Pick(outputs, opt.Out, DataFlow.Render);
    Console.WriteLine($"in : {inDev.FriendlyName}\nout: {outDev.FriendlyName}\nbuffer request: {opt.BufferMs} ms, gain {opt.Gain}, echo {(opt.Echo ? "on" : "off")}");
    Console.WriteLine("WARNING: use headphones on the output, or turn speakers down, to avoid feedback howl.\n");

    using var cap = BuildRecorder(inDev);
    var inFmt = cap.WaveFormat;
    var outFmt = MixFormat(outDev);
    var ring = new MonitorSource(inFmt.SampleRate, outFmt.SampleRate, outFmt.Channels, opt.Gain, opt.Echo);
    using var wasOut = BuildPlayer(outDev);
    wasOut.Init(new SampleToWaveProvider(ring));

    float[] mono = [];
    cap.DataAvailable += (data, _, _, _) =>
    {
        var n = SampleConvert.ToMono(data, inFmt, ref mono);
        ring.Write(mono, n);
    };
    cap.StartRecording();
    Report(wasOut, cap);
    WarnIfHandsFree(inFmt);
    wasOut.Play();
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < opt.Seconds)
    {
        Thread.Sleep(1000);
        var s = ring.TakeStats();
        Console.WriteLine($"{sw.Elapsed.TotalSeconds,4:F0}s  queued {s.QueuedMs,5:F1} ms (jitter buffer {s.PrefillMs:F0} ms)  dropouts {s.Underruns,3}  trimmed {s.TrimmedMs,5:F1} ms  peak {s.Peak,5:F2}");
    }
    wasOut.Stop();
    cap.StopRecording();
}

namespace AudioSpike
{
    internal sealed record Options(string? In, string? Out, int BufferMs, int Clicks, int Seconds, float Gain, bool Echo, bool Raw, bool Standard)
    {
        public static Options Parse(string[] a)
        {
            string? V(string k) { var i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
            int? I(string k) => V(k) is { } s ? int.Parse(s) : null;
            return new Options(V("--in"), V("--out"),I("--buffer") ?? 10, I("--clicks") ?? 15, I("--seconds") ?? 30,
                V("--gain") is { } g ? float.Parse(g, System.Globalization.CultureInfo.InvariantCulture) : 1f, a.Contains("--echo"), a.Contains("--raw"), a.Contains("--standard"));
        }
    }

    internal static class SampleConvert
    {
        /// <summary>Converts a captured WASAPI buffer (float32 or PCM16/24/32) to mono floats using channel 0.</summary>
        public static int ToMono(ReadOnlySpan<byte> buf, WaveFormat f, ref float[] dst)
        {
            var bps = f.BitsPerSample / 8;
            var frames = buf.Length / f.BlockAlign;
            if (dst.Length < frames) dst = new float[frames];
            var isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat ||
                          (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32 && f is WaveFormatExtensible x &&
                           x.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));   // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
            for (var i = 0; i < frames; i++)
            {
                var o = i * f.BlockAlign;
                dst[i] = isFloat ? BitConverter.ToSingle(buf[o..])
                    : bps switch
                    {
                        2 => BitConverter.ToInt16(buf[o..]) / 32768f,
                        3 => ((buf[o] << 8 | buf[o + 1] << 16 | buf[o + 2] << 24) >> 8) / 8388608f,
                        4 => BitConverter.ToInt32(buf[o..]) / 2147483648f,
                        _ => 0f,
                    };
            }
            return frames;
        }
    }

    /// <summary>Emits a 5 ms, 2 kHz Hann-windowed click every 600 ms and remembers when each was written.</summary>
    internal sealed class ClickSource(int rate, int channels) : ISampleProvider
    {
        private readonly int _period = rate * 600 / 1000;
        private readonly int _len = rate * 5 / 1000;
        private readonly int _warmup = rate;   // 1 s of silence so the detector learns the noise floor
        private readonly List<long> _emitted = [];
        private long _pos;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);

        public int Read(Span<float> buffer)
        {
            var now = Stopwatch.GetTimestamp();
            var frames = buffer.Length / channels;
            for (var i = 0; i < frames; i++)
            {
                var s = _pos + i - _warmup;
                var v = 0f;
                if (s >= 0)
                {
                    var ph = (int)(s % _period);
                    if (ph == 0)
                        lock (_emitted) _emitted.Add(now + (long)(i / (double)rate * Stopwatch.Frequency));
                    if (ph < _len)
                        v = (float)(0.7 * Math.Sin(2 * Math.PI * 2000 * ph / rate) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * ph / _len)));
                }
                for (var c = 0; c < channels; c++) buffer[i * channels + c] = v;
            }
            _pos += frames;
            return frames * channels;
        }

        /// <summary>Find the most recent click written before the onset, within 500 ms.</summary>
        public bool TryMatch(long onset, out long emitted)
        {
            lock (_emitted)
            {
                for (var i = _emitted.Count - 1; i >= 0; i--)
                {
                    var d = onset - _emitted[i];
                    if (d >= 0 && d < Stopwatch.Frequency / 2) { emitted = _emitted[i]; return true; }
                }
            }
            emitted = 0;
            return false;
        }
    }

    /// <summary>Adaptive-threshold onset detector with a 300 ms refractory period.</summary>
    internal sealed class OnsetDetector(int rate)
    {
        private double _floor = 0.001;
        private long _sinceLast = long.MaxValue / 2;

        public int Find(float[] x, int n)
        {
            var hit = -1;
            for (var i = 0; i < n; i++)
            {
                var a = Math.Abs(x[i]);
                _sinceLast++;
                var thr = Math.Max(0.02, _floor * 8);
                if (hit < 0 && a > thr && _sinceLast > rate * 3 / 10) { hit = i; _sinceLast = 0; }
                if (_sinceLast > rate / 20) _floor = _floor * 0.9995 + a * 0.0005;   // learn floor only between clicks
            }
            return hit;
        }
    }

    /// <summary>
    /// Mic → speaker pass-through: ring buffer, naive linear resampling between device rates,
    /// gain, optional feedback echo, soft clip, and trimming so queued audio never exceeds ~2 periods.
    /// </summary>
    internal sealed class MonitorSource(int inRate, int outRate, int channels, float gain, bool echo) : ISampleProvider
    {
        private readonly float[] _ring = new float[inRate * 2];
        private readonly float[] _echo = new float[outRate * 300 / 1000];
        private readonly object _lock = new();
        private long _w, _underruns, _trimmed;
        private double _r;
        private int _echoPos;
        private float _peak;
        private readonly double _step = inRate / (double)outRate;
        private int _maxPacket;
        private bool _primed;
        // Jitter buffer: hold one capture packet + 2 ms before playing; trim anything beyond that + 8 ms.
        private int Prefill => _maxPacket + inRate * 2 / 1000;
        private int MaxQueue => Prefill + inRate * 8 / 1000;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(outRate, channels);

        public void Write(float[] x, int n)
        {
            lock (_lock)
            {
                _maxPacket = Math.Max(_maxPacket, n);
                for (var i = 0; i < n; i++) _ring[(_w + i) % _ring.Length] = x[i];
                _w += n;
                var queued = _w - (long)_r;
                if (queued > MaxQueue) { _trimmed += queued - MaxQueue; _r = _w - MaxQueue; }
            }
        }

        public int Read(Span<float> buffer)
        {
            var frames = buffer.Length / channels;
            lock (_lock)
            {
                for (var i = 0; i < frames; i++)
                {
                    float s;
                    if (!_primed && _w - _r >= Prefill) _primed = true;
                    if (!_primed) s = 0;
                    else if (_r + 1 >= _w) { s = 0; _underruns++; _primed = false; }   // one dropout, then re-buffer
                    else
                    {
                        var k = (long)_r; var t = (float)(_r - k);
                        s = _ring[k % _ring.Length] * (1 - t) + _ring[(k + 1) % _ring.Length] * t;
                        _r += _step;
                    }
                    s *= gain;
                    if (echo) { var e = _echo[_echoPos]; s += e * 0.35f; _echo[_echoPos] = s; _echoPos = (_echoPos + 1) % _echo.Length; }
                    s = MathF.Tanh(s);
                    _peak = Math.Max(_peak, Math.Abs(s));
                    for (var c = 0; c < channels; c++) buffer[i * channels + c] = s;
                }
            }
            return frames * channels;
        }

        public (double QueuedMs, long Underruns, double TrimmedMs, float Peak, double PrefillMs) TakeStats()
        {
            lock (_lock)
            {
                var r = ((_w - _r) * 1000.0 / inRate, _underruns, _trimmed * 1000.0 / inRate, _peak, Prefill * 1000.0 / inRate);
                _underruns = 0; _trimmed = 0; _peak = 0;
                return r;
            }
        }
    }
}

