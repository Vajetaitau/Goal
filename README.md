# Goal — PDF textbook quizzes

A native **C# / .NET 11 / Avalonia UI** application for Android and iPhone. Import a PDF textbook, choose chapters and a question target, and build a local question bank with your own Gemini API key. The desktop entry point shares the same interface and study engine.

## Install

- Android: [latest APK](https://github.com/Vajetaitau/Goal/releases/latest/download/Goal.apk), or [ZIP containing the APK](https://github.com/Vajetaitau/Goal/releases/latest/download/Goal-Android.zip). ARM64, Android 7.0 or later. Open the download and permit installation by your browser/file manager if Android asks.
- If you installed the original white-screen prototype, uninstall that prototype once: its temporary signing key differs from the quiz app's permanent key. **Uninstalling deletes local app data.** Future releases must keep the same quiz-app signing key to retain books and questions during updates.
- iPhone: a native Avalonia project and Mac build pipeline are included. The simulator artifact is **not installable on a physical iPhone**. A real-device IPA requires an Apple certificate and provisioning profile; TestFlight/App Store distribution additionally requires the corresponding Apple account and release setup. There is no browser/PWA version.

## Using the app

1. Open **Settings**, enter your Gemini API key, choose the model, and save. The default is `gemini-3.5-flash-lite`; there is no automatic switch to a different or paid model. [Manage a key in Google AI Studio](https://aistudio.google.com/apikey).
2. Import a PDF from the native file picker. A local copy is retained for processing and resume. Importing alone does not upload it.
3. Goal uses embedded PDF chapter bookmarks where available. Otherwise, it creates consecutive 25-page sections. All original PDF pages remain represented.
   Recognizable title/cover pages, contents, indexes, acknowledgements and reference-only sections are suggested skips and start unchecked. Their checkboxes remain available, and **Select all** includes them. **Select study sections** restores the recommended selection. Medical chapters such as an introduction, glossary, appendix or body mass index are not skipped merely because of those words. Detection uses local bookmark titles and conservative page-heading evidence, not extra AI calls.
4. Choose sections, a minimum question target per section, difficulty, language, and review passes. Confirm that the selected material may be sent to Google, then start.
5. Practice as soon as the first batch is saved. Generation continues independently of quiz navigation. A practice round uses a stable snapshot; new questions appear in the bank and subsequent rounds.
6. Pause and resume whenever needed. If Gemini returns a quota error, the job waits automatically and retries until it can continue. The source checkpoint, completed questions, pending plan, and next retry time survive app restarts.

Saved questions and offline practice require no Gemini connection. Each question has four distinct choices, one designated correct answer, an explanation, source evidence, and original **PDF page numbers**. Printed textbook numbering may differ. Incorrect and unanswered responses are included in the review. Answer choices are shuffled without changing which answer is correct.

Both standard Gemini keys and newer authorization keys beginning with `AQ.` are supported. Copy the full key with AI Studio's Copy button; the app trims surrounding whitespace and keeps the remaining key intact. **Test connection** sends it only in the `x-goog-api-key` header and lets Google determine whether it is active and authorized. Newly created keys may take up to one minute to activate. The app allows keys up to 4,096 ASCII characters across settings, transport and secure storage; this is an application input bound, not a Google key-format requirement. See [Google's key documentation](https://ai.google.dev/gemini-api/docs/api-key).

## Whole-book processing

The local import limit is **500 MB and 5,000 pages**. Each selected chapter is processed in consecutive slices of at most 20 pages, shrinking further when a slice would exceed the preferred 24 MB upload size. A single PDF page over Gemini's 50 MB limit requires a smaller export of the source. Scanned pages retain their images for Gemini's document understanding; this is not a text-only extraction pipeline.

Each slice is uploaded once and reused for document analysis, question drafting, and one to three source-review passes. Every AI pass receives the slice PDF itself. Reviewed batches are checked for required fields, four unique answers, a valid single answer index, page ranges, and repeated prompts before saving. Later batches receive recent questions as exclusion context. Exact normalized duplicates are removed; differently worded duplicates can still occur.

The JSON schemas sent to Gemini describe the required structure without large nested array or numeric bounds, which can exceed Google's structured-output grammar limits. Those limits and the four-answer rule are enforced in the app before saving. API failures identify the operation (upload, analysis, drafting or review), HTTP code and recognized Google status/reason. Error bodies are read within a small bound and used only to select fixed explanations; raw server messages, credentials and document excerpts are not displayed or logged.

The page checkpoint and questions are saved together atomically. A quota error, cancellation, or failed request leaves committed batches available. The next attempt begins with uncommitted pages. A target is a **minimum**: Goal still processes remaining pages, which may create a few additional questions. Covers, contents pages and other readable non-study sections are recorded and skipped without inventing quiz material. Unreadable PDFs or repeated unusable responses pause with an explanation rather than endlessly consuming requests.

AI review reduces obvious errors but does not establish medical correctness. This app is for study of the supplied text, **not clinical guidance**. Check answers and important statements against the original source and appropriate current references.

### Waiting through quotas

Google's `Retry-After` is honored when present. Without a usable server delay, the app waits 15 minutes, then one hour, then six hours between unsuccessful quota retries. It does not busy-poll, rotate keys or bypass limits. Successful saved work resets that backoff. The exact pending job is persisted without the API key. Manual Pause stops automatic retries; Resume continues the saved plan.

- **Android:** a visible foreground-service notification supports generation while switching apps. Its Stop action pauses the job. Quota waits stop the foreground service; a new generation attempt starts when the app is visible. Android may still stop the process or enforce its background service limits. Reopening restores the plan.
- **iPhone:** generation runs while the app is open. iOS can suspend an app in the background. The platform integration cancels the current request on backgrounding, retains completed batches, and resumes the pending job when the app returns. This app does not claim an unrestricted iOS background execution entitlement.

Free-tier quotas vary by model, project, region and date. A large book can take many sessions or days. The app cannot guarantee free usage for a project with billing enabled. Use a project without linked billing if you require no charges, and check [Gemini pricing](https://ai.google.dev/gemini-api/docs/pricing) and your AI Studio project limits.

## Data and API keys

- Android API keys are encrypted with an AES-GCM key held in Android Keystore. The encrypted value is kept in app-private storage excluded from backup; no plaintext fallback is used.
- iPhone API keys use the Apple Keychain. Desktop keys are session-only in this version.
- PDFs, question banks and pending plans stay in the app's local data directory. They are not committed to this repository. Quizzes are ordinary local JSON data protected by the operating system's app sandbox, not separately encrypted documents.
- Only explicitly selected source sections are uploaded to Gemini. The app requests deletion of each remote file after processing or failure. If deletion fails, it reports a note where possible; Google's Files API expiry also applies. Google's [API terms](https://ai.google.dev/gemini-api/terms) govern provider-side processing and retention.
- Keys are sent in the API-key header, not in URLs, logs, quiz files or pending job plans. Model/PDF output is treated as untrusted data and cannot run app commands.
- Deleting a book also deletes its local chapter banks. No account sync or export/restore feature is included yet.

## Projects

| Project | Role |
|---|---|
| `Goal.Core` | Gemini transport, validation, PDF splitting, local storage, chapter orchestration |
| `Goal.UI` | Shared Avalonia UI, quiz attempts, persisted generation scheduler |
| `Goal.Android` | Android entry point, Keystore, foreground service, native picker integration |
| `Goal.iOS` | iPhone/iPad entry point, Keychain, foreground lifecycle |
| `Goal.Desktop` | Desktop development entry point |
| `Goal.Checks` | Offline regression checks using synthetic PDFs and mocked AI responses |
| `Goal.UIChecks` | Headless native UI layout/navigation checks |

SDK `11.0.101`, workload set `11.0.101.1`, Avalonia `12.2.2`, PdfPig `0.1.16`. Public NuGet is the only package source. Telemetry opt-outs are set in workflows.

```bash
dotnet run --project Goal.Checks -c Release --disable-build-servers
dotnet run --project Goal.Desktop

dotnet workload install android --version 11.0.101.1
dotnet build Goal.Android -c Release -r android-arm64 -t:SignAndroidPackage

# On a Mac with Xcode 27.2:
dotnet workload install ios --version 11.0.101.1
dotnet build Goal.iOS -c Debug -r iossimulator-arm64 -p:CodesignKey=-
```

The offline checks exercise complete-PDF multi-pass requests, cancellation and remote cleanup, HTTP429 handling, invalid answer data, atomic storage, answer shuffling/scoring, chapter coverage, original page mapping, playing during generation, multi-day retry timing, restart recovery, and foreground gating. They make **no real Gemini calls** and require no API key. Real model quality and project eligibility must be verified with the user's own key and book.

## GitHub Actions and signing

### Android

Pushes to `main` and pull requests run the shared checks and build Android. Main builds publish APK + ZIP + SHA-256 files when persistent signing secrets are configured. With no signing secrets, the workflow creates a test artifact and skips publication; an ephemeral key must not replace an installed release.

The private keystore is never checked in or included in artifacts. Required [repository Actions secrets](https://github.com/Vajetaitau/Goal/settings/secrets/actions):

| Secret | Value |
|---|---|
| `GOAL_SIGNING_KEYSTORE` | Base64-encoded permanent Android keystore; alias `goal` |
| `GOAL_SIGNING_PASSWORD` | Password for both the store and key |

Passwords are passed through .NET's `env:` password input, not literal command-line values. The workflow removes its temporary keystore after use. Preserve the same key for all future updates and keep a private recovery backup under your control.

### iPhone

The `Build and verify iPhone app` workflow uses a Mac runner, installs the pinned iOS workload, builds the simulator app with ad-hoc signing, launches it, verifies that its process remains alive, and saves an iPhone screenshot. It does not need an Apple account for the simulator path. A single bounded retry handles the documented iOS 27 no-process-handle simulator failure; console output, simulator logs, and crash reports are preserved even when launch fails. Simulator API keys are session-only because this CI configuration does not provision a Keychain access group.

Its manual `signed_ipa` option builds a device IPA after these Apple-issued credentials have been configured:

| Secret | Value |
|---|---|
| `IOS_CERTIFICATE_P12` | Base64 certificate/private-key export from the Apple signing identity |
| `IOS_CERTIFICATE_PASSWORD` | Password protecting that export |
| `IOS_PROVISIONING_PROFILE` | Base64 Apple provisioning profile for `com.vajetaitau.goal` |
| `IOS_SIGNING_IDENTITY` | Exact certificate identity, such as `Apple Distribution: …` |

The distribution method is determined by the profile. An Ad Hoc profile works only for its registered devices; an App Store profile is for App Store Connect/TestFlight submission. Signed IPA creation is not itself App Store publication. Apple credentials are imported into a temporary keychain and removed after the job. No Apple private credentials should be pasted into chat or source code.

## Primary technical references

- [Avalonia iOS deployment](https://docs.avaloniaui.net/docs/deployment/ios)
- [Gemini PDF document processing](https://ai.google.dev/gemini-api/docs/document-processing)
- [Gemini structured output](https://ai.google.dev/gemini-api/docs/structured-output)
- [Gemini Files API](https://ai.google.dev/gemini-api/docs/files)
- [Android foreground-service timeouts](https://developer.android.com/develop/background-work/services/fgs/timeout)
- [Android Keystore](https://developer.android.com/privacy-and-security/keystore)
- [.NET Android signing properties](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-properties)
- [PdfPig](https://github.com/UglyToad/PdfPig)
