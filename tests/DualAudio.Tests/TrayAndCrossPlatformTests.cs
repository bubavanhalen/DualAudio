using System.Buffers.Binary;
using DualAudio.Audio;
using DualAudio.Audio.Linux;
using DualAudio.Tray;
using DualAudio.UI;
using Xunit;

namespace DualAudio.Tests;

public sealed class TrayAndCrossPlatformTests
{
    [Fact]
    public void TrayIconBitmapProducesValidDistinctPngAndBgra()
    {
        byte[] idlePng = TrayIconBitmap.EncodePng(isLive: false);
        byte[] livePng = TrayIconBitmap.EncodePng(isLive: true);

        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(pngSig, idlePng[..8]);
        Assert.Equal(pngSig, livePng[..8]);

        // IHDR width and height must both be 32.
        Assert.Equal(32, BinaryPrimitives.ReadInt32BigEndian(idlePng.AsSpan(16, 4)));
        Assert.Equal(32, BinaryPrimitives.ReadInt32BigEndian(idlePng.AsSpan(20, 4)));
        Assert.NotEqual(idlePng, livePng);

        byte[] idleBgra = TrayIconBitmap.RenderBgra(isLive: false);
        byte[] liveBgra = TrayIconBitmap.RenderBgra(isLive: true);
        Assert.Equal(32 * 32 * 4, idleBgra.Length);
        Assert.NotEqual(idleBgra, liveBgra);
    }

    [Fact]
    public void CloseHidesToTrayWhileKeepingRoutingAliveAndTrayCommandsControlApp()
    {
        using var devices = new HeadlessDeviceService();
        using var router = new HeadlessAudioRouter(devices);
        using var tray = new FakeTrayService();
        var app = new DualAudioApp(devices, router, tray);

        using FontLibrary? fonts = FontLibrary.CreateDefault();
        using var host = new HeadlessHost(
            app,
            new HeadlessOptions
            {
                Width = 780,
                Height = 640,
                Fonts = fonts,
                Render = false,
            });

        host.Settle();

        Assert.True(tray.Started);
        Assert.Empty(host.Check());
        Assert.Equal("Hide to Tray", host.Find("Hide to Tray", Role.Button).Name);

        // Start routing from the tray menu.
        tray.Invoke(TrayCommand.ToggleRouting);
        host.Settle();
        Assert.True(router.Status.IsRunning);
        Assert.True(tray.LastState.IsRunning);

        // User clicking Close (X) hides to tray instead of quitting while audio stays live.
        host.RequestClose();
        host.Settle();
        Assert.False(host.QuitRequested);
        Assert.False(tray.LastWindowVisible);
        Assert.True(router.Status.IsRunning);

        // Mute Output A directly from the tray menu while hidden.
        tray.Invoke(TrayCommand.ToggleMuteA);
        host.Settle();
        Assert.True(router.LastMutedA);
        Assert.True(tray.LastState.IsOutputAMuted);

        // Restore window from tray icon click.
        tray.Invoke(TrayCommand.ToggleWindow);
        host.Settle();
        Assert.True(tray.LastWindowVisible);
        Assert.Empty(host.Check());

        // Quit from tray menu actually shuts down and stops routing.
        tray.Invoke(TrayCommand.Quit);
        host.Settle();
        Assert.True(host.QuitRequested);
        Assert.False(router.Status.IsRunning);
        Assert.True(tray.Disposed);
    }

    [Fact]
    public void ParsesPipeWireAndPulseAudioPactlSinksAccurately()
    {
        if (!OperatingSystem.IsLinux())
        {
            // LinuxDeviceService is [SupportedOSPlatform("linux")] — skip OS-specific guard cleanly on Win/Mac.
            return;
        }

        const string sample = """
            Sink #42
                State: RUNNING
                Name: alsa_output.pci-0000_00_1f.3.hdmi-stereo
                Description: Built-in Audio Digital Stereo (HDMI)
                Sample Specification: float32le 2ch 48000Hz

            Sink #58
                State: IDLE
                Name: bluez_output.AA_BB_CC_DD_EE_FF.1
                Description: AirPods Pro
                Sample Specification: s16le 2ch 44100Hz

            Sink #61
                State: RUNNING
                Name: bluez_output.11_22_33_44_55_66.1
                Description: Pixel Buds Pro
                Sample Specification: float32le 2ch 48000Hz
            """;

        AudioDeviceInfo[] parsed = LinuxDeviceService.ParsePactlSinks(sample, "alsa_output.pci-0000_00_1f.3.hdmi-stereo");

        Assert.Equal(3, parsed.Length);
        Assert.True(parsed[0].IsDefault);
        Assert.Equal("Built-in Audio Digital Stereo (HDMI)", parsed[0].FriendlyName);
        Assert.Equal(48000, parsed[0].SampleRate);

        Assert.Equal("AirPods Pro", parsed[1].FriendlyName);
        Assert.Equal(44100, parsed[1].SampleRate);
        Assert.Equal(2, parsed[1].Channels);

        Assert.Equal("Pixel Buds Pro", parsed[2].FriendlyName);
        Assert.Equal(48000, parsed[2].SampleRate);
    }

    [Fact]
    public void SingleInstanceGuardBlocksSecondAcquireUntilDisposed()
    {
        string testName = $"DualAudio.Test.{Guid.NewGuid():N}";

        using (SingleInstanceGuard? first = SingleInstanceGuard.TryAcquire(testName))
        {
            Assert.NotNull(first);

            // Second acquire from another caller must be rejected while first is active.
            using SingleInstanceGuard? second = SingleInstanceGuard.TryAcquire(testName);
            Assert.Null(second);
        }

        // After the primary instance exits and disposes its guard, a fresh instance succeeds.
        using SingleInstanceGuard? third = SingleInstanceGuard.TryAcquire(testName);
        Assert.NotNull(third);
    }

    private sealed class FakeTrayService : ITrayService
    {
        public bool IsActive => true;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool LastWindowVisible { get; private set; } = true;
        public TrayState LastState { get; private set; }

        public event Action<TrayCommand>? CommandInvoked;

        public void Start(NativeSurface windowSurface, TrayState initialState)
        {
            Started = true;
            LastState = initialState;
        }

        public void UpdateState(TrayState state) => LastState = state;

        public bool SetWindowVisible(NativeSurface windowSurface, bool visible)
        {
            LastWindowVisible = visible;
            return true;
        }

        public void Invoke(TrayCommand command) => CommandInvoked?.Invoke(command);

        public void Dispose() => Disposed = true;
    }
}
