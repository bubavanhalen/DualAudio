# DualAudio

A lightweight, cross-platform desktop application written in C# (**.NET 11**, **Native AOT**) that captures system audio and routes it simultaneously to **two independent Bluetooth headphones** (e.g., AirPods + Pixel Buds) with per-output volume, mute, format normalization, manual latency sync alignment (`0–300 ms`), and a **native System Tray / Menu Bar icon and context menu** on **Windows, Linux, and macOS**.

Built with [**CushtyUI `0.2.3`**](https://github.com/Geevo/CushtyUI) (GPU-drawn, zero-reflection C# UI), [**NAudio.Wasapi `3.5.0-preview.1`**](https://github.com/naudio/NAudio) on Windows, **PipeWire / PulseAudio (`libpulse-simple`)** on Linux, and **CoreAudio / AudioToolbox** on macOS.

## Features

- **Native System Tray / Menu Bar Integration:**
  - **Windows:** Taskbar notification area icon (`Shell_NotifyIconW`) + native context menu, live emerald/blue icon indicator, Explorer restart recovery, and close-to-tray support.
  - **macOS:** Top-right Menu Bar status item (`NSStatusBar`) + dynamic `NSMenu` + hide/restore window.
  - **Linux:** AppIndicator3 (`libayatana-appindicator3` / `libappindicator3`) with automatic `GtkStatusIcon` fallback + GTK3 menu + X11/Wayland hide/restore.
  - Tray menu controls: **Open / Hide DualAudio**, live status display, **Start / Stop Routing**, **Mute Output A**, **Mute Output B**, **Refresh Devices**, and **Quit DualAudio**.
- **Cross-Platform Audio Engines (Shared Zero-Allocation DSP Core):**
  - **Windows:** WASAPI Loopback (`WasapiRecorderBuilder` + `WithHiddenFromVolumeMixer()` + `WasapiPlayerBuilder`).
  - **Linux:** PipeWire / PulseAudio sink `.monitor` loopback capture + dual output streams via `libpulse-simple`.
  - **macOS:** CoreAudio / AudioToolbox (`AudioQueue`) loopback capture (e.g., BlackHole 2ch) + dual output streams.
- **SIMD Format Normalization & Polyphase Sinc Resampling:** Hardware-vectorized (`Vector<T>` / `Vector128<float>` / `Vector256<float>`) PCM16/PCM32 decoding, mono/stereo/5.1/7.1 channel remapping, and custom 256-phase Kaiser-windowed sinc resampling (`SimdSincResampler`).
- **Independent Gain (`0–150%`), Mute & Manual Sync Delay (`0–300 ms`):** Power-of-2 bitmask circular ring buffer per output with click-free live adjustments, underrun re-priming, and clock-drift protection.
- **Zero-Allocation Hot Paths:** `0 B` allocated and `0` GC collections across steady-state capture, resampling, gain/clamp, live slider updates, and CushtyUI `Render()` / steady-state commands.

## Quick Usage

### Windows
1. Set your Windows default playback device to a silent loopback source (e.g., [VB-Cable](https://vb-audio.com/Cable/) `CABLE Input` or an unused HDMI monitor output).
2. Run `DualAudio.exe`, choose Source + Output A & Output B, and click **Start Routing**.
3. Clicking `X` minimizes DualAudio to the bottom-right system tray while audio continues seamlessly; right-click the tray icon for quick controls or **Quit DualAudio**.

### Linux (PipeWire / PulseAudio)
1. Ensure `pipewire-pulse` (or PulseAudio) and `pactl` are available (preinstalled on Ubuntu, Fedora, etc.); optionally install `libayatana-appindicator3-1` for GNOME/KDE tray indicator support.
2. Pick any playback sink as **Source Device** (DualAudio captures its `.monitor` stream automatically) and select your two Bluetooth sinks as **Output A** and **Output B**.

### macOS
1. Install [BlackHole 2ch](https://existential.audio/blackhole/) (`brew install blackhole-2ch`) and set **BlackHole 2ch** as your macOS output device.
2. Run `DualAudio`, select **BlackHole 2ch** as Source Device and your two Bluetooth headphones as Output A & Output B, and control it directly from the macOS Menu Bar icon.

## Build, Benchmark, Verify & Publish (.NET 11)

```bash
# Build all projects with zero warnings
dotnet build DualAudio.slnx -c Release

# Run all unit, DSP, tray, and headless UI tests (xUnit v3)
dotnet run --project tests/DualAudio.Tests/DualAudio.Tests.csproj -c Release

# Publish Native AOT executable (pick win-x64, linux-x64, or osx-arm64)
dotnet publish src/DualAudio/DualAudio.csproj -c Release -r win-x64 -o publish/win-x64

# Run Native AOT DSP perf & zero-allocation benchmarks
dotnet publish perf/DualAudio.Benchmarks/DualAudio.Benchmarks.csproj -c Release -r win-x64 -o publish/perf-win-x64
./publish/perf-win-x64/DualAudio.Benchmarks.exe
```
