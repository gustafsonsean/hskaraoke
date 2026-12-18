# HS Karaoke v4 — Phase 0 spikes

Two throwaway prototypes that answer the two riskiest questions in the plan before any real code is built on them.

| Spike | Question | Pass criteria |
|---|---|---|
| `VideoSpike` | Can libmpv render GPU-decoded video inside an Avalonia window, with animated overlays on top, smoothly? | 720p and 1080p H.264 play with `hwdec` active, 0 dropped frames over a full song, overlay at display rate, CPU low |
| `AudioSpike` | How fast can a microphone reach the speakers on this PC? | Estimated live-monitor latency ≤ 20 ms (≤ 30 ms acceptable with reverb) |

Requirements: .NET 10 SDK (or newer, targeting `net10.0`), Windows 10/11. Build everything from `hs-karaoke-v4`:

```powershell
dotnet build HSKaraoke.Spikes.sln
```

---

## VideoSpike (Avalonia 12 + libmpv)

### 1. Get libmpv (one-time)

libmpv is not on NuGet. Download a **`mpv-dev-x86_64-*.7z`** build (prefer the non-`v3` variant unless your CPU supports x86-64-v3) from the shinchiro *mpv-winbuild-cmake* releases on GitHub, or the "libmpv" folder of the *mpv-player-windows* SourceForge project. Extract **`libmpv-2.dll`** into:

```
spikes\VideoSpike\bin\Debug\net10.0\
```

(On Linux: `sudo apt install libmpv2`; the spike finds `libmpv.so.2` automatically.)

### 2. Run

```powershell
dotnet run --project spikes\VideoSpike -- --windowed
```

```powershell
dotnet run --project spikes\VideoSpike -- "D:\path\to\karaoke-song.mp4"
```

- No file → mpv's built-in 1080p60 test pattern (checks rendering; doesn't test GPU decoding).
- Full screen by default; `--windowed` for a 1280×720 window.
- `--wgl` uses desktop OpenGL instead of Avalonia's default ANGLE (OpenGL ES on Direct3D 11). **Try both**; note which is smoother.
- `--hwdec=no` disables GPU decoding for comparison.
- Keys: `Space` pause · `←/→` seek 10 s · `O` overlay on/off · `S` stats · `F` flip vertically · `F11` · `Esc` quit.

The stats box shows codec, resolution, the active hardware decoder, real playback fps, dropped frames, mpv→GL and overlay frame rates, and CPU/RAM. The same line is printed to the console every 5 seconds, so you can redirect it to a file for a soak test:

```powershell
dotnet run --project spikes\VideoSpike -- "D:\song.mp4" *> video-soak.log
```

**If the picture is upside down, press `F`.** Note which setting was correct; the real player will hard-code it.

### What to check
1. `hwdec` shows `d3d11va` (or similar), not `no`.
2. `drops vo / decoder` stay at 0 for a whole song, with the overlay on.
3. `playback` fps matches the file's `container` fps; overlay fps matches the display rate (60).
4. Run on the **actual karaoke PC and TV** if possible, at the TV's resolution.

---

## AudioSpike (WASAPI via NAudio 3.4, IAudioClient3 low-latency mode)

### List devices

```powershell
dotnet run --project spikes\AudioSpike -- list
```

Use the `[N]` indexes with `--in` / `--out`. On this dev laptop every device reported a 2–3 ms minimum engine period, which means IAudioClient3 low-latency mode should be available.

### Measure latency (speakers must be audible to the mic)

```powershell
dotnet run --project spikes\AudioSpike -- measure --in 1 --out 0
```

Plays 15 short clicks through `--out`, detects them on `--in`, and reports the median round trip and the estimated live-monitor latency. Use **speakers, not headphones**, at moderate volume, in a quiet room. Options:
- `--buffer 3`: request a smaller buffer.
- `--raw`: bypass Windows mic "enhancements", which often add delay.
- `--standard`: disable IAudioClient3, to compare.
- `--clicks 30`: take more samples.

The output first prints whether low-latency mode actually engaged on each device, and why not if it didn't.

> ⚠️ The clicks are short but sharp. Don't run `measure` with a headset on your ears.

### Listen to yourself (pass-through)

```powershell
dotnet run --project spikes\AudioSpike -- monitor --in 0 --out 2 --seconds 60 --echo
```

Mic → (gain, optional echo) → output, with stats every second (queued ms, underruns, trimmed ms, peak). **Use headphones**, or keep the speakers low, to avoid feedback howl. `--gain 2.0` boosts quiet mics.

### What to record
- Estimated live-monitor latency for each mic/output combination you care about. In particular, the real mics into the **HDMI/TV output** (e.g. `DELL U3415W … Display Audio` behaves like a TV here).
- Whether low-latency mode engaged.
- Any underruns during a 60 s `monitor` run.
- TV/soundbar delay isn't included in these numbers. Check it by ear with `monitor` once connected, and enable the TV's Game Mode.

---

## Results (fill in)

| Date | PC / GPU | Display | Renderer (ANGLE/WGL) | File | hwdec | Drops | CPU | Notes |
|---|---|---|---|---|---|---|---|---|
| 2026-12-18 | Dev laptop, Intel iGPU (driver 32.0.101.6913) | Dell U3415W, 1280×720 window | ANGLE (GLES 3.0) | lavfi testsrc2 1080p60 | n/a (synthetic) | ~25/s | 3–5 % | Renders and composites correctly, but only 27–29 fps |
| 2026-12-18 | same | same | **WGL (GL 4.0)** | lavfi testsrc2 1080p60 | n/a (synthetic) | ~4–15/s | 2–12 % | 44–62 fps; clearly better than ANGLE but not yet a locked 60 |
| 2026-12-18 | same | same | WGL | KY Karaoke 720p30 H.264 (YouTube f136, first ~47 s) | **d3d11va-copy** | 20 at start, then +1 in 15 s | 2–3 % | Steady 29.97 fps video, overlay 61 fps |
| 2026-12-18 | same | same | WGL | KY Karaoke 1080p30 H.264 (YouTube f137, first ~44 s) | **d3d11va-copy** | 9 at start, then **0** | 2–6 % | Steady 29.97 fps video, overlay 61–63 fps, 456 MB RAM |
| 2026-12-18 | same | same | WGL | **Full song** KY Karaoke 1080p30 H.264 + AAC 44.1 kHz (4:51, merged with ffmpeg) | **d3d11va-copy** | 9 at start + 4 in one blip at ~3:00; **13 of ~8,700 frames (0.15 %)** | 1–4 % | Audio + video together, played to the end. One "audio device underrun" at start. The 3:00 blip also briefly dropped the overlay to 39 fps, so it looks like a system-wide stall (dev laptop, other apps running), not mpv |

**Findings so far (dev laptop, synthetic 1080p60 — worst case):**
- ✅ libmpv renders inside Avalonia 12 under both ANGLE and WGL; the overlay composites over video with no flicker or airspace issues. `flip_y=1` is correct.
- ✅ mpv must not load a file until the render context exists (fixed: playback starts on the view's `Ready` event).
- ✅ `MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME=0` is required, or mpv stalls Avalonia's render thread (it was 21 fps before this fix).
- ⚠️ **WGL is the better path on Windows** (about 2× ANGLE). It's still short of a steady 60 fps for 1080p60.
- ✅ **Real karaoke video passes:** 720p and 1080p H.264 at 30 fps decode on the GPU (`d3d11va-copy`), run at a steady 29.97 fps with the overlay at the display rate, and use 2–6 % CPU. The only drops are a burst at file start (9–20 frames). Those should be hidden by the 2 s intro card, and the real player can start playback paused until the first frame is ready.
- ⚠️ **Overlay layout:** the 160 px test strip covers the bottom lyric line (KY and Sing King put lyrics in the lower third). The real visualizer must be thin (≤ 60 px at 1080p) at the very bottom edge, or placed in a side/top region. Make the position configurable.
- ⚠️ **yt-dlp now needs a JavaScript runtime (Deno) for YouTube.** Without one, downloads fail with HTTP 403 partway through. With Deno 2.9.9 + ffmpeg 9.1 it downloads and merges 720p/1080p H.264 + AAC cleanly. The v4 import pipeline must ship Deno, ffmpeg and yt-dlp together and keep yt-dlp updatable.
- ✅ **Full song with audio** plays end to end with GPU decoding at 1–4 % CPU and 0.15 % dropped frames.
- ⏭ Still to test: full screen on the actual karaoke PC and TV; a multi-hour soak (several songs back to back); start-of-file drops/underrun, to be hidden by the intro card.

### Local tools (not in git)

`hs-karaoke-v4\tools\` holds the binaries used for these tests:
- `yt-dlp\yt-dlp.exe` 2026.12.12
- `deno\deno.exe` 2.9.9
- `ffmpeg\ffmpeg.exe` + `ffprobe.exe` (9.1 LGPL build)

All were downloaded from their official GitHub releases and verified against the published SHA-256 digests. To re-download the test song:

```powershell
tools\yt-dlp\yt-dlp.exe --no-playlist --js-runtimes "deno:tools\deno\deno.exe" --ffmpeg-location tools\ffmpeg -f "137+140" --merge-output-format mp4 -o spikes\media\ky-akmu-1080p.mp4 "https://www.youtube.com/watch?v=7bNxLzkeZ70"
```
  - If drops remain, try in order: `mpv_render_context_report_swap` + `video-sync=display-resample`, then Avalonia composition options, then the fallback renderers.

| Date | Mic (`--in`) | Output (`--out`) | Low-latency? | Round trip (ms) | Est. monitor (ms) | Notes |
|---|---|---|---|---|---|---|
| 2026-12-18 | Jabra Evolve2 65 headset mic (Bluetooth hands-free, 16 kHz) | Dell U3415W display audio | out ✅ / in not reported (bug, fixed) | **~110** (3 consistent clicks) | ~120 | Bluetooth hands-free mic: the ~110 ms is the wireless link, not Windows. One false 9.7 ms match (now filtered out) |
| 2026-12-18 | same | Laptop speakers (Realtek) | out ✅ | — | — | Only 1 click detected: laptop speakers too quiet for the headset mic |
| 2026-12-18 | Jabra Link 390 mic → Evolve2 65 headphones (`monitor`) | | out ✅ | — | — | Frequent dropouts: the monitor had no jitter buffer (fixed: buffers one capture packet + 2 ms). Bluetooth both ways, so not representative |

| 2026-12-18 | Laptop mic array (Intel Smart Sound), default processing | Dell U3415W display audio | out ✅ 10 ms / in ✅ 2 ms | — | — | No clicks detected: Intel's mic processing suppresses short transients |
| 2026-12-18 | Laptop mic array, **`--raw`** | Dell U3415W display audio | out ✅ 10 ms / in ✅ 2 ms | **49.9** (48.3–50.2, n=15) | **~52** | Very stable. Software buffers explain ~12 ms; the remaining ~37 ms is most likely the monitor's display-audio pipeline (DisplayPort/HDMI audio delayed to match its video processing) |
| 2026-12-18 | Laptop mic array, `--raw` | Laptop speakers (Realtek) | out ✅ | — | — | No clicks detected: laptop speakers appear muted/off while docked, so PC vs. monitor delay couldn't be separated |

**Audio findings so far:**
- Low-latency mode (IAudioClient3) engages on both input (2 ms) and output (10 ms) with built-in hardware, so the **Windows side costs only ~12 ms**.
- The mic must be opened in **raw mode**. Default Windows/Intel mic processing (noise suppression) eats transients and adds delay; the real player should use raw mode by default.
- **Display audio (and therefore TV audio) is the big delay:** ~50 ms round trip via the Dell. A TV is likely similar or worse. For singers hearing themselves, the mic monitor should **not** go through the TV. Options:
  - Send all audio to a USB audio interface or analog output feeding powered speakers or a soundbar.
  - A hardware mixer, as in the plan's fallback.
  - Measure the actual TV in Game Mode.

Earlier notes: output-side IAudioClient3 low latency engages on every device tested (Realtek, Dell display audio, Jabra). **Bluetooth/wireless headsets are unusable for karaoke monitoring** (~110 ms), so the karaoke PC needs wired or USB mics/receivers. Still needed: a wired or USB mic → HDMI/speaker measurement. `--in`/`--out` now also accept part of a device name (e.g. `--in "Microphone Array"`), because indexes shift when headsets connect.

**Decision after Phase 0 (2026-12-18):**
- ☑ **Avalonia + libmpv confirmed** for the player. Use WGL on Windows, `BLOCK_FOR_TARGET_TIME=0`, `flip_y=1`, and load files only after the render context exists.
- ⏸ **Mic mixing: deferred.** Software path looks viable (~12 ms in Windows with IAudioClient3, raw-mode capture), but display/TV audio adds ~37 ms+. Re-test on the karaoke PC with real mics before Phase 7; the hardware-mixer fallback remains open.
- Still to do when hardware is available: full screen on the karaoke PC/TV, a multi-hour soak, real-mic latency.
