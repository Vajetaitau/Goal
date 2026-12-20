using Android.Runtime;
using Avalonia.Android;

namespace Goal.Android;

[global::Android.App.Application]
public class AndroidApplication : AvaloniaAndroidApplication<global::Goal.UI.App>
{
    protected AndroidApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        var dataDirectory = Path.Combine(FilesDir!.AbsolutePath, "goal");
        global::Goal.UI.AppServices.Configure(
            new AndroidApiKeyStore(this), dataDirectory, new AndroidGenerationLifetime(this));
        base.OnCreate();
    }
}
