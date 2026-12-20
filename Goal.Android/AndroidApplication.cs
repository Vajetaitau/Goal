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
}
