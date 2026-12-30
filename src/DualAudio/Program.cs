using DualAudio.Audio;
using DualAudio.UI;

bool isHeadlessRun = Array.IndexOf(args, "--headless") >= 0
    || Array.IndexOf(args, "--ask") >= 0;

IAudioDeviceService deviceService;
IAudioRouter router;

if (!isHeadlessRun && OperatingSystem.IsWindows())
{
    deviceService = new DeviceService();
    router = new AudioRouter();
}
else
{
    deviceService = new HeadlessDeviceService();
    router = new HeadlessAudioRouter(deviceService);
}

using (deviceService)
using (router)
{
    var window = new WindowOptions
    {
        Title = "DualAudio",
        Width = 780,
        Height = 640,
        MinWidth = 420,
        MinHeight = 460,
    };

    var app = new DualAudioApp(deviceService, router);
    return DesktopHost.Run(app, window);
}
