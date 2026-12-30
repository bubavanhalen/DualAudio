# DualAudio

A lightweight Windows desktop application written in C# (**.NET 11**, **Native AOT**) that captures system audio via **WASAPI Loopback** and routes it simultaneously to **two independent Bluetooth headphones** (e.g., AirPods + Pixel Buds) with per-output volume, mute, format normalization, and manual latency sync alignment.

Built with [**CushtyUI `0.2.3`**](https://github.com/Geevo/CushtyUI) (GPU-drawn, zero-reflection C# UI) and [**NAudio.Wasapi `3.5.0-preview.1`**](https://github.com/naudio/NAudio) (source-generated COM interop, Native AOT compatible, hidden from Volume Mixer). No custom kernel driver required.

## Features

- **WASAPI Loopback Capture:** Captures PCM/IEEE-float system audio from any active Windows render endpoint (for example, an unused HDMI monitor output or [VB-Cable](https://vb-audio.com/Cable/)) using polling sync, MMCSS `"Pro Audio"` thread priority, and `WithHiddenFromVolumeMixer()`.
- **Dual Independent Output Pipelines:** Duplicates the captured stream simultaneously to **Output A** and **Output B**.
- **SIMD Format Normalization:** Hardware-vectorized (`Vector<T>` / `Vector128<float>` / `Vector256<float>`) PCM16/PCM32 decoding, zero-copy Float32 passthrough, mono/stereo/5.1/7.1 channel remapping, and a custom 256-phase Kaiser-windowed polyphase sinc resampler (`SimdSincResampler`, e.g., 48 kHz → 44.1 kHz AirPods + 48 kHz Pixel Buds, or 16 kHz mono HFP).
- **Independent Software Gain & Mute:** SIMD-accelerated software gain (`0%–150%` / `0.0–1.5`, default `100%`) with branchless soft clamping, smooth click-free ramping, and independent mute toggles per output.
- **Manual Bluetooth Sync Offset (`0–300 ms`):** Power-of-2 bitmask circular delay ring buffer per output with click-free live adjustment, underrun re-priming across pause/resume, and clock-drift protection.
- **Zero-Allocation Hot Paths:** `0 B` allocated and `0` GC collections across steady-state capture decode, channel remapping, ring-buffer read/write, SIMD polyphase sinc resampling, SIMD gain/clamp, live volume/delay slider updates, and CushtyUI `Render()` frames.
- **Disconnect / Reconnect Resilience:** Watches Windows Core Audio endpoint notifications (`MMDeviceNotificationClient`), keeps the surviving output active if one earbud drops, surfaces clear status/error messages, and automatically attempts recovery when the device reconnects.

## Quick Usage (Windows)

1. Set your Windows default playback device to a loopback source that isn't one of your headphones (e.g., **VB-Cable Input** or an unused **HDMI monitor audio** device).
2. Launch `DualAudio.exe`.
3. Select that playback endpoint as **Source Device** (click **Refresh** after connecting Bluetooth headphones).
4. Pick your two Bluetooth headphones under **Output A** and **Output B**.
5. Click **Start Routing**.
6. Adjust **Volume** (`0–150%`), **Sync Delay** (`0–300 ms`), and **Mute** live while audio plays to align both headphones.

## Architecture

- [`DeviceService`](src/DualAudio/Audio/DeviceService.cs): Enumerates active WASAPI render endpoints (`MMDeviceEnumerator`) and subscribes to Windows Core Audio hot-plug/state notifications (`MMDeviceNotificationClient`).
- [`AudioRouter`](src/DualAudio/Audio/AudioRouter.cs): Captures system audio via `WasapiRecorderBuilder`, normalizes packets into reusable float buffers via `AudioFormatNormalizer`, fans samples out lock-free to Output A & Output B, and handles disconnect recovery and deterministic COM disposal.
- [`BufferedOutputPipeline`](src/DualAudio/Audio/BufferedOutputPipeline.cs): Implements zero-copy `IWaveProvider.Read(Span<byte>)` for `WasapiPlayer`, combining channel remapping, `DelayRingBuffer`, `SimdSincResampler`, and SIMD-accelerated gain/mute.
- [`SimdSincResampler`](src/DualAudio/Audio/SimdSincResampler.cs): Contiguous de-interleaved 256-phase Kaiser-windowed sinc resampler vectorized with `Vector128<float>` / `Vector256<float>` for zero-allocation sample-rate conversion.
- [`DelayRingBuffer`](src/DualAudio/Audio/DelayRingBuffer.cs): Power-of-2 bitmask circular float buffer providing `0–300 ms` manual sync offset, micro-crossfaded live delay adjustment, underrun re-priming, and clock-drift protection.
- [`DualAudioApp`](src/DualAudio/UI/DualAudioApp.cs): Compact single-window CushtyUI interface with value-type status snapshots (`readonly record struct`), responsive side-by-side / stacked output cards, and pinned transport bar.
- [`DualAudio.Benchmarks`](perf/DualAudio.Benchmarks/Program.cs): Native AOT performance and hard zero-allocation (`0 B`) verification suite.

## Build, Benchmark, Verify & Publish

Requires the **.NET 11 SDK** (pinned via `global.json`) and Visual Studio C++ Build Tools on Windows for Native AOT publishing.

```bash
# Build with warnings as errors (.NET 11)
dotnet build DualAudio.slnx -c Release

# Run audio DSP and CushtyUI headless UI tests (xUnit v3)
dotnet run --project tests/DualAudio.Tests/DualAudio.Tests.csproj -c Release

# Run Native AOT performance & zero-allocation DSP benchmarks
dotnet publish perf/DualAudio.Benchmarks/DualAudio.Benchmarks.csproj -c Release -r win-x64 -o publish/perf-win-x64
./publish/perf-win-x64/DualAudio.Benchmarks.exe

# Publish a single Native AOT Windows x64 executable
dotnet publish src/DualAudio/DualAudio.csproj -c Release -r win-x64 -o publish/win-x64

# Run CushtyUI headless layout, contrast, accessibility & allocation checks on the published binary
./publish/win-x64/DualAudio.exe --headless -c 'check; sweep; alloc click "Start Routing" button; alloc click "Mute Output A" switch; alloc click "Stop Routing" button; shot dualaudio.png'
```
