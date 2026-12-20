using Avalonia;
using Avalonia.iOS;
using Foundation;
using Goal.Core;
using Goal.UI;

namespace Goal.iOS;

/// <summary>Avalonia owns the UIKit scene/window; both phones use the same Goal.UI app.</summary>
[Register("AppDelegate")]
public sealed partial class AppDelegate : AvaloniaAppDelegate<App>
{
    private IosGenerationLifetime? _generationLifetime;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        _generationLifetime = new IosGenerationLifetime();
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Goal");
        Directory.CreateDirectory(dataDirectory);
        ExcludeStudyDataFromBackup(dataDirectory);

        // CI simulator bundles use ad-hoc signing without a Keychain access-group entitlement.
        // They explicitly use session storage; a signed physical device uses Apple Keychain.
        IApiKeyStore keyStore = ObjCRuntime.Runtime.Arch == ObjCRuntime.Arch.SIMULATOR
            ? new SessionApiKeyStore()
            : new IosApiKeyStore();
        AppServices.Configure(keyStore, dataDirectory, _generationLifetime);

        return base.CustomizeAppBuilder(builder)
            .With(new iOSPlatformOptions { EnableHighRefreshRate = false });
    }

    private static void ExcludeStudyDataFromBackup(string directory)
    {
        // Applies to the directory and its descendants, including large imported textbooks.
        // Reapply on launch in case a restore or migration recreated the directory.
        using var url = NSUrl.FromFilename(directory);
        using var excluded = NSNumber.FromBoolean(true);
        if (!url.SetResource(NSUrl.IsExcludedFromBackupKey, excluded, out var error))
            Console.Error.WriteLine("Goal could not exclude its local study data from device backups.");
        error?.Dispose();
    }
}
