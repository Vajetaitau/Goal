# Goal

A small C# application that displays **What is your goal?** in black, centered on a white screen.

## Projects

- `Goal.UI`: the shared Avalonia application and screen.
- `Goal.Android`: the Android entry point.
- `Goal.Desktop`: a desktop entry point that reuses the same screen on macOS, Linux, and Windows.

The project uses .NET SDK 11.0.101 and Avalonia 12.2.2. Android requires Android 7.0 (API 24) or newer. The app has no buttons, network requests, accounts, or databases.

## Build Android

Install the SDK selected by `global.json`. The Android workload can install its required Java and Android SDKs. From this directory on Linux or macOS:

```bash
dotnet workload install android --version 11.0.101.1
dotnet build Goal.Android/Goal.Android.csproj \
  -t:InstallAndroidDependencies \
  -f net11.0-android \
  -p:AndroidSdkDirectory="$HOME/.local/share/goal/android-sdk" \
  -p:JavaSdkDirectory="$HOME/.local/share/goal/jdk" \
  -p:AcceptAndroidSdkLicenses=True
dotnet build Goal.Android/Goal.Android.csproj \
  -c Debug -t:SignAndroidPackage -r android-arm64 \
  -p:AndroidSdkDirectory="$HOME/.local/share/goal/android-sdk" \
  -p:JavaSdkDirectory="$HOME/.local/share/goal/jdk"
```

The signed test APK appears under `Goal.Android/bin/Debug/net11.0-android/`. The command and CI pipeline target ARM64 phones. `EmbedAssembliesIntoApk` makes the APK installable without a development computer connected to the phone.

## Automatic builds and downloads

The workflow `.github/workflows/android.yml` builds on pushes and pull requests to `main`. It can also be started manually from the Actions page. It installs the pinned SDK/workload, resolves Java and Android dependencies, compiles both entry points, builds the Android APK, and verifies its signature.

A successful push or manual run on `main` publishes `Goal.apk` and its SHA-256 checksum in a GitHub Release. Pull requests produce an Actions artifact and cannot publish a release. The release step uses the workflow's built-in `GITHUB_TOKEN`; no personal access token or Google Play account is required.

After the first successful published build, the download location is:

https://github.com/Vajetaitau/Goal/releases/latest/download/Goal.apk

Until a successful run has published a release, that URL will not provide an APK. Open the APK on your phone to install it, allowing installation from your browser or file manager when Android asks.

### Test signing

The initial pipeline deliberately creates Debug test builds. Hosted runners generate a new development signing key for each build. This means a later build may require uninstalling the previous version before installing the new one. The app does not store any user data. Signing keys are never committed, cached, uploaded as artifacts, or attached to releases.

Before using this pipeline for production updates, configure a persistent private signing key in a secure secret store. Android updates must keep the same application ID and signing certificate. A debug-signed test build cannot upgrade seamlessly to a differently signed production build.

## Run the desktop app

On a computer with the .NET SDK installed:

```bash
dotnet run --project Goal.Desktop/Goal.Desktop.csproj
```

The desktop entry point is source-ready; creating a signed and notarized macOS installer is a separate distribution step.

## Toolchain references

- [.NET 11 release metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json)
- [.NET for Android](https://github.com/dotnet/android)
- [Avalonia releases](https://github.com/AvaloniaUI/Avalonia/releases)

No compiled APK or successful CI run is implied by the presence of these source files. A published build must be verified separately.
