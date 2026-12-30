using DualAudio.Audio;
using DualAudio.UI;
using Xunit;

namespace DualAudio.Tests;

public sealed class DualAudioAppHeadlessTests
{
    [Fact]
    public void InitialLayoutAndRoutingLifecyclePassHeadlessChecks()
    {
        using var devices = new HeadlessDeviceService();
        using var router = new HeadlessAudioRouter(devices);
        var app = new DualAudioApp(devices, router);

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

        // 1. Initial stopped layout has zero layout, contrast, or accessibility problems.
        Assert.Empty(host.Check());
        Assert.False(router.Status.IsRunning);

        // 2. Start routing and verify live state and zero UI problems.
        host.Click("Start Routing", Role.Button);
        host.Settle();

        Assert.True(router.Status.IsRunning);
        Assert.Equal("Running — 48 kHz", router.Status.StatusText);
        Assert.Equal("Stop Routing", host.Find("Stop Routing", Role.Button).Name);
        Assert.Empty(host.Check());

        // 3. Toggle Output A and Output B mutes independently while running.
        host.Click("Mute Output A", Role.Switch);
        host.Settle();
        Assert.True(router.LastMutedA);
        Assert.False(router.LastMutedB);

        host.Click("Mute Output B", Role.Switch);
        host.Settle();
        Assert.True(router.LastMutedA);
        Assert.True(router.LastMutedB);
        Assert.Empty(host.Check());

        // 4. Refresh devices while running without breaking state.
        host.Click("Refresh Devices", Role.Button);
        host.Settle();
        Assert.True(router.Status.IsRunning);

        // 5. Stop routing cleanly.
        host.Click("Stop Routing", Role.Button);
        host.Settle();
        Assert.False(router.Status.IsRunning);
        Assert.Equal("Stopped", router.Status.StatusText);
        Assert.Empty(host.Check());

        // 6. Close window cleanly and dispose resources.
        host.Close();
        Assert.False(router.Status.IsRunning);
    }

    [Fact]
    public void NarrowStackedLayoutPassesHeadlessChecks()
    {
        using var devices = new HeadlessDeviceService();
        using var router = new HeadlessAudioRouter(devices);
        var app = new DualAudioApp(devices, router);

        using FontLibrary? fonts = FontLibrary.CreateDefault();
        using var host = new HeadlessHost(
            app,
            new HeadlessOptions
            {
                Width = 440,
                Height = 580,
                Fonts = fonts,
                Render = false,
            });

        host.Settle();
        Assert.Empty(host.Check());
        host.Close();
    }

    [Fact]
    public void CustomFrameDelayNudgeThemeToggleAndLiveLevelsPassHeadlessChecks()
    {
        using var devices = new HeadlessDeviceService();
        using var router = new HeadlessAudioRouter(devices);
        var app = new DualAudioApp(devices, router);

        using FontLibrary? fonts = FontLibrary.CreateDefault();
        using var host = new HeadlessHost(
            app,
            new HeadlessOptions
            {
                Width = 840,
                Height = 616,
                Frame = WindowFrame.Custom,
                Fonts = fonts,
                Render = false,
            });

        host.Settle();
        Assert.Empty(host.Check());
        Assert.Equal(AudioLevels.Zero, router.ReadLevels());

        // Start routing and confirm live levels are non-zero.
        host.Click("Start Routing", Role.Button);
        host.Settle();
        AudioLevels live = router.ReadLevels();
        Assert.True(live.SourcePeak > 0f);
        Assert.True(live.OutputAPeak > 0f);
        Assert.True(live.OutputBPeak > 0f);

        // Nudge sync delay up twice (+20 ms) then reset cleanly to 0 ms.
        host.Click("Increase Output A Sync Delay by 10 ms", Role.Button);
        host.Click("Increase Output A Sync Delay by 10 ms", Role.Button);
        host.Settle();
        Assert.Equal(20, router.LastDelayMsA);
        Assert.Empty(host.Check());

        host.Click("Reset Output A Sync Delay", Role.Button);
        host.Settle();
        Assert.Equal(0, router.LastDelayMsA);

        // Mute Output B zeroes its peak level while Output A keeps streaming.
        host.Click("Mute Output B", Role.Switch);
        host.Settle();
        AudioLevels mutedB = router.ReadLevels();
        Assert.True(mutedB.OutputAPeak > 0f);
        Assert.Equal(0f, mutedB.OutputBPeak);
        Assert.Empty(host.Check());

        // Toggle theme right from the unified custom title bar.
        host.Click("Switch to Light Theme", Role.Button);
        host.Settle();
        Assert.Empty(host.Check());

        host.Close();
    }
}
