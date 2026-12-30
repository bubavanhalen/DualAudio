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
}
