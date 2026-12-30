using DualAudio;
using DualAudio.Audio;
using DualAudio.Audio.Linux;
using DualAudio.Audio.MacOS;
using DualAudio.Tray;
using DualAudio.UI;

bool isHeadlessRun = Array.IndexOf(args, "--headless") >= 0
    || Array.IndexOf(args, "--ask") >= 0;

SingleInstanceGuard? singleInstance = null;
if (!isHeadlessRun)
{
    singleInstance = SingleInstanceGuard.TryAcquire();
    if (singleInstance == null)
    {
        SingleInstanceGuard.ActivateExistingInstance();
        return 0;
    }
}

IAudioDeviceService deviceService;
IAudioRouter router;
ITrayService trayService;

if (isHeadlessRun)
{
    deviceService = new HeadlessDeviceService();
    router = new HeadlessAudioRouter(deviceService);
    trayService = new NoOpTrayService();
}
else if (OperatingSystem.IsWindows())
{
    deviceService = new DeviceService();
    router = new AudioRouter();
    trayService = new WindowsTrayIcon();
}
else if (OperatingSystem.IsLinux())
{
    deviceService = new LinuxDeviceService();
    router = new LinuxAudioRouter(deviceService);
    trayService = new LinuxTrayIcon();
}
else if (OperatingSystem.IsMacOS())
{
    deviceService = new MacOsDeviceService();
    router = new MacOsAudioRouter(deviceService);
    trayService = new MacOsTrayIcon();
}
else
{
    deviceService = new HeadlessDeviceService();
    router = new HeadlessAudioRouter(deviceService);
    trayService = new NoOpTrayService();
}

using (singleInstance)
using (trayService)
using (router)
using (deviceService)
{
    var window = new WindowOptions
    {
        Title = "DualAudio",
        Width = 820,
        Height = 548,
        MinWidth = 440,
        MinHeight = 480,
        Frame = WindowFrame.Custom,
        DesktopBlur = true,
    };

    var desktop = new DesktopOptions
    {
        AppId = "dev.dualaudio.app",
        Icon = TrayIconBitmap.EncodePng(isLive: false, size: 64),
    };

    var app = new DualAudioApp(deviceService, router, trayService);
    return DesktopHost.Run(app, window, desktop);
}
