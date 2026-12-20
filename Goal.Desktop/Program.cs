using Avalonia;

namespace Goal.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        AppBuilder.Configure<global::Goal.UI.App>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}
