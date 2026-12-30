# DualAudio

A lightweight Windows desktop application written in C# (.NET 10, **Native AOT**) that captures system audio via **WASAPI Loopback** and routes it simultaneously to **two independent Bluetooth headphones** (e.g., AirPods + Pixel Buds) with per-output volume, mute, format normalization, and manual latency sync alignment.

Built with [**CushtyUI**](https://github.com/Geevo/CushtyUI) (GPU-drawn, zero-reflection C# UI) and [**NAudio.Wasapi 3.4**](https://github.com/naudio/NAudio) (source-generated COM interop, Native AOT compatible). No custom kernel driver required.

## Features

- **WASAPI Loopback Capture:** Captures PCM/IEEE-float system audio from any active Windows render endpoint (for example, an unused HDMI monitor output or [VB-Cable](https://vb-audio.com/Cable/)).
- **Dual Independent Output Pipelines:** Duplicates the captured stream simultaneously to **Output A** and **Output B**.
- **Format Normalization:** Automatically normalizes sample-rate and channel mismatches between the loopback source and each Bluetooth endpoint (e.g., 48 kHz surround/stereo source → 44.1 kHz AirPods + 48 kHz Pixel Buds, or 16 kHz mono HFP) using zero-allocation conversion and windowed-sinc resampling (`WdlResampler`).
- **Independent Software Gain & Mute:** Click-free smoothed software gain (`0%–150%` / `0.0–1.5`, default `100%`) and independent mute toggle per output.
- **Manual Bluetooth Sync Offset (`0–300 ms`):** Independent circular delay ring buffer per output with click-free live adjustment and clock-drift protection so you can align latency differences between two different Bluetooth earbud brands.
- **Disconnect / Reconnect Resilience:** Watches Windows Core Audio endpoint notifications (`MMDeviceNotificationClient`), keeps the remaining output active if one earbud drops, surfaces clear status/error messages, and automatically attempts recovery when the device reconnects.
- **Native AOT Single Executable:** Zero reflection, zero trim/AOT warnings, zero steady-state heap allocations on audio callback threads, and deterministic disposal of all WASAPI COM objects on stop and exit.

## Quick Usage (Windows)

1. Set your Windows default playback device to a loopback source that isn't one of your headphones (e.g., **VB-Cable Input** or an unused **HDMI monitor audio** device) so audio plays silently into that endpoint.
2. Launch `DualAudio.exe`.
3. Select that playback endpoint as **Source Device** (click **Refresh** after connecting Bluetooth headphones).
4. Pick your two Bluetooth headphones under **Output A** and **Output B**.
5. Click **Start Routing**.
6. Adjust **Volume** (`0–150%`), **Sync Delay** (`0–300 ms`), and **Mute** live while audio plays to align both headphones.

## Architecture

The audio engine under `src/DualAudio/Audio/` is fully decoupled from the CushtyUI frontend under `src/DualAudio/UI/`:

- [`DeviceService`](src/DualAudio/Audio/DeviceService.cs): Enumerates active WASAPI render endpoints (`MMDeviceEnumerator`) and subscribes to Windows Core Audio hot-plug/state notifications (`MMDeviceNotificationClient`).
- [`AudioRouter`](src/DualAudio/Audio/AudioRouter.cs): Captures system audio via `WasapiRecorderBuilder` (`WithLoopbackCapture().WithPollingSync()`), converts packets into reusable float buffers via `AudioFormatNormalizer`, and fans samples out to Output A and Output B with feedback-loop protection and disconnect recovery.
- [`BufferedOutputPipeline`](src/DualAudio/Audio/BufferedOutputPipeline.cs): Implements zero-copy `IWaveProvider.Read(Span<byte>)` for `WasapiPlayer`, combining channel remapping, `DelayRingBuffer`, `WdlResampler`, and click-free gain/mute ramping.
- [`DelayRingBuffer`](src/DualAudio/Audio/DelayRingBuffer.cs): Zero-allocation circular float buffer providing `0–300 ms` manual sync offset, micro-crossfaded live delay adjustment, underrun re-priming, and clock-drift protection.
- [`DualAudioApp`](src/DualAudio/UI/DualAudioApp.cs): Compact single-window CushtyUI interface with responsive side-by-side / stacked output cards and pinned transport bar.

## Build, Verify & Publish

Requires the **.NET 10 SDK** (and Visual Studio C++ Build Tools on Windows for Native AOT publishing).

```bash
# Build with warnings as errors
dotnet build DualAudio.slnx -c Release

# Run audio DSP and CushtyUI headless UI tests
dotnet test DualAudio.slnx -c Release

# Run CushtyUI headless layout, contrast & accessibility check
dotnet run --project src/DualAudio -- --headless -c "check; sweep; shot dualaudio.png"

# Publish a single Native AOT Windows x64 executable (run on Windows x64)
dotnet publish src/DualAudio/DualAudio.csproj -c Release -r win-x64 -o publish/win-x64
```
