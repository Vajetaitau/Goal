using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Goal.Core;

namespace Goal.UI;

/// <summary>State stays with the root view while the user moves between study, library, and settings.</summary>
public sealed partial class GoalView : UserControl, IDisposable
{
    private static readonly IBrush Ink = Brush.Parse("#16243A");
    private static readonly IBrush Muted = Brush.Parse("#566579");
    private static readonly IBrush Teal = Brush.Parse("#08756C");
    private static readonly IBrush PaleTeal = Brush.Parse("#E8F5F1");
    private static readonly IBrush Line = Brush.Parse("#DCE3EA");
    private static readonly IBrush Canvas = Brush.Parse("#F4F7FA");
    private static readonly IBrush Warning = Brush.Parse("#7C4B13");
    private static readonly IBrush PaleWarning = Brush.Parse("#FFF3DD");
    private static readonly IBrush Error = Brush.Parse("#A32938");
    private static readonly IBrush PaleError = Brush.Parse("#FFF0F1");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ContentControl _page = new();
    private readonly TextBlock _noticeText = Text("", 14);
    private readonly Border _notice;
    private readonly Button _resume;
    private readonly Dictionary<string, Button> _navigation = [];
    private readonly TextBox _keyInput = new() { PasswordChar = '●', PlaceholderText = "Paste your Gemini API key", MinHeight = 48, FontSize = 16 };
    private readonly TextBox _modelInput = new() { Text = "gemini-3.5-flash-lite", MinHeight = 48, FontSize = 15 };
    private readonly TextBox _languageInput = new() { Text = "Auto", PlaceholderText = "Auto, English, Lithuanian…", MinHeight = 48, FontSize = 16 };
    private readonly ComboBox _difficultyInput = Choice(["Easy", "Medium", "Hard"], "Medium");
    private readonly ComboBox _reviewsInput = Choice(["1 review", "2 reviews", "3 reviews"], "1 review");
    private readonly ComboBox _batchInput = Choice(["10 questions", "20 questions"], "20 questions");
    private readonly TextBlock _keyStatus = Text("Loading your settings…", 14, Muted);
    private readonly TextBlock _settingsStatus = Text("", 14, Muted);
    private readonly Button _saveSettings;
    private readonly Button _testConnection;
    private readonly Button _clearKey;
    private readonly CheckBox _revealKey;
    private readonly ScrollViewer _settingsView;
    private readonly StackPanel _savedContent = Stack();
    private readonly ScrollViewer _savedView;
    private IReadOnlyList<QuizDocument> _savedQuizzes = [];
    private int _savedPage;
    private string? _deleteQuizId;
    private string? _apiKey;
    private bool _initialized;
    private bool _ready;
    private bool _disposed;
    private bool _settingsBusy;
    private bool _operationBusy;
    private bool _confirmClear;
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _testCancellation;
    private string _currentPage = "Books";
    private QuizAttempt? _attempt;
    private int _questionIndex;
    private bool _reviewing;
    private bool _confirmFinish;

    public GoalView()
    {
        Background = Canvas;
        Foreground = Ink;
        FontSize = 16;
        TopLevel.SetAutoSafeAreaPadding(this, true);
        TopLevel.SetSystemBarColor(this, new SolidColorBrush(Color.Parse("#F4F7FA")));

        _notice = new Border { Background = PaleTeal, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 11), Margin = new Thickness(18, 0, 18, 10), Child = _noticeText, IsVisible = false };
        _resume = Button("Resume quiz", () => { ShowAttempt(); return Task.CompletedTask; }, small: true);
        _resume.IsVisible = false;
        _saveSettings = Button("Save settings & key", SaveSettingsAsync, primary: true);
        _testConnection = Button("Test connection", TestConnectionAsync);
        _clearKey = Button("Clear saved key", ClearKeyAsync);
        _revealKey = new CheckBox { Content = Text("Show API key", 14), MinHeight = 44 };
        _revealKey.IsCheckedChanged += (_, _) => _keyInput.RevealPassword = _revealKey.IsChecked == true;
        _settingsView = BuildSettingsView();
        _savedView = Scroll(_savedContent);
        BuildBookViews();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(20, 15, 20, 12) };
        var branding = Stack(1);
        branding.Children.Add(Text("Goal", 29, Ink, FontWeight.Bold));
        branding.Children.Add(Text("A little study. A clearer mind.", 12, Muted));
        header.Children.Add(branding);
        Grid.SetColumn(_resume, 1);
        header.Children.Add(_resume);
        _resume.VerticalAlignment = VerticalAlignment.Center;

        var messages = Stack(0);
        messages.Children.Add(_notice);
        messages.Children.Add(_workerBanner);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 6, Margin = new Thickness(14, 8, 14, 9) };
        var names = new[] { "Books", "Quizzes", "Settings" };
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var navigationButton = Button(name, () => { Navigate(name); return Task.CompletedTask; });
            navigationButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            navigationButton.Padding = new Thickness(8, 11);
            _navigation.Add(name, navigationButton);
            Grid.SetColumn(navigationButton, i);
            footer.Children.Add(navigationButton);
        }
        var footerBorder = new Border { Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        var shell = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        shell.Children.Add(header);
        Grid.SetRow(messages, 1);
        shell.Children.Add(messages);
        Grid.SetRow(_page, 2);
        shell.Children.Add(_page);
        Grid.SetRow(footerBorder, 3);
        shell.Children.Add(footerBorder);
        Content = shell;
        Navigate("Books");
        UpdateEnabledState();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_initialized) return;
        _initialized = true;
        _ = InitializeAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Dispose();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var settings = await AppServices.SettingsStore.LoadAsync(_lifetime.Token);
            if (_disposed) return;
            ApplyOptions(settings);
            if (AppServices.SettingsStore is JsonSettingsStore { RecoveredInvalidSettings: true })
                ShowNotice("Some saved preferences could not be read. Default settings were restored.", warning: true);
            try
            {
                _apiKey = await AppServices.ApiKeyStore.GetAsync();
                if (!_disposed) _keyInput.Text = _apiKey ?? "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ShowNotice("Your saved API key could not be opened. Enter it again in Settings.", warning: true);
            }
            await RefreshBooksAsync();
            await RefreshSavedAsync();
            await AppServices.Generation.RestorePendingAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowNotice(FriendlyError(ex), error: true); }
        finally
        {
            if (!_disposed)
            {
                _ready = true;
                UpdateKeyStatus();
                UpdateEnabledState();
            }
        }
    }

    private void Navigate(string page)
    {
        if (_disposed) return;
        _currentPage = page;
        foreach (var (name, button) in _navigation)
        {
            button.Background = name == page ? PaleTeal : Brushes.Transparent;
            button.Foreground = name == page ? Teal : Muted;
            button.BorderBrush = Brushes.Transparent;
        }
        _page.Content = page switch
        {
            "Settings" => _settingsView,
            "Quizzes" => _savedView,
            _ => _booksView
        };
        if (page == "Quizzes") RenderSaved();
    }

    private ScrollViewer BuildSettingsView()
    {
        var panel = Stack(19);
        panel.Children.Add(Eyebrow("YOUR AI, YOUR CHOICE"));
        panel.Children.Add(Text("Make yourself at home", 30, Ink, FontWeight.Bold));
        panel.Children.Add(Text("Connect Gemini once. Your books and finished question sets stay on this device for offline practice.", 16, Muted));

        var keyCard = Stack(13);
        keyCard.Children.Add(Text("Gemini API key", 20, Ink, FontWeight.SemiBold));
        keyCard.Children.Add(_keyStatus);
        AutomationProperties.SetName(_keyInput, "Gemini API key");
        keyCard.Children.Add(_keyInput);
        keyCard.Children.Add(_revealKey);
        keyCard.Children.Add(Text(AppServices.ApiKeyStore.StorageDescription, 13, Muted));
        keyCard.Children.Add(new HyperlinkButton
        {
            Content = Text("Get a key in Google AI Studio ↗", 15, Teal),
            NavigateUri = new Uri("https://aistudio.google.com/apikey"),
            MinHeight = 44,
            Padding = new Thickness(0, 8),
            HorizontalAlignment = HorizontalAlignment.Left
        });
        panel.Children.Add(Card(keyCard));

        var budget = Stack(8);
        budget.Children.Add(Text("Using the free tier", 18, Warning, FontWeight.SemiBold));
        budget.Children.Add(Text("Use an API key from a Google project without billing enabled. Free quotas and model availability vary. A billing-enabled project may incur charges; Goal cannot enforce a billing cap in your Google account.", 14, Warning));
        budget.Children.Add(Text("Goal uses only your selected model. It never switches to a paid model automatically. Large books may require several sessions as free quotas reset.", 14, Warning));
        panel.Children.Add(Card(budget, PaleWarning));

        var preferences = Stack(14);
        preferences.Children.Add(Text("Question preferences", 20, Ink, FontWeight.SemiBold));
        preferences.Children.Add(Field("Gemini model ID", _modelInput));
        preferences.Children.Add(Field("Difficulty", _difficultyInput));
        preferences.Children.Add(Field("Question language", _languageInput, "Use Auto to follow the book’s language."));
        preferences.Children.Add(Field("Questions per AI batch", _batchInput, "Smaller batches use less work at once and are easier to resume."));
        preferences.Children.Add(Field("AI review passes", _reviewsInput, "Every batch reads the source, drafts questions, then reviews them. One review means three AI steps in total."));
        panel.Children.Add(Card(preferences));
        panel.Children.Add(_saveSettings);
        panel.Children.Add(_testConnection);
        panel.Children.Add(_clearKey);
        panel.Children.Add(_settingsStatus);
        panel.Children.Add(Text("Connection tests read model metadata without generating content. Your key goes directly to Google and is never written into quiz files.", 13, Muted));
        panel.Children.Add(Text("For learning and revision. AI can make mistakes, including in medical topics. Check important answers against the source and current authoritative guidance; do not use generated quizzes for patient-care decisions.", 13, Muted));
        return Scroll(panel);
    }

    private QuizGenerationOptions ReadOptions() => new()
    {
        Model = (_modelInput.Text ?? "").Trim(),
        Difficulty = _difficultyInput.SelectedItem as string ?? "Medium",
        Language = string.IsNullOrWhiteSpace(_languageInput.Text) ? "Auto" : _languageInput.Text.Trim(),
        QuestionCount = _batchInput.SelectedIndex == 0 ? 10 : 20,
        ValidationPasses = Math.Max(0, _reviewsInput.SelectedIndex) + 1
    };

    private void ApplyOptions(QuizGenerationOptions options)
    {
        _modelInput.Text = options.Model;
        _difficultyInput.SelectedItem = options.Difficulty;
        _languageInput.Text = options.Language;
        _reviewsInput.SelectedIndex = Math.Clamp(options.ValidationPasses - 1, 0, 2);
        _batchInput.SelectedIndex = options.QuestionCount <= 10 ? 0 : 1;
    }

    private async Task SaveSettingsAsync()
    {
        if (!_ready || _settingsBusy || _operationBusy) return;
        var options = ReadOptions();
        QuizValidator.ValidateOptions(options);
        var key = (_keyInput.Text ?? "").Trim();
        if (key.Length > 0) ValidateKeyInput(key);
        _settingsBusy = true;
        UpdateEnabledState();
        try
        {
            await AppServices.SettingsStore.SaveAsync(options, _lifetime.Token);
            if (key.Length > 0)
            {
                try { await AppServices.ApiKeyStore.SaveAsync(key); }
                catch { throw new QuizStorageException("Your API key could not be saved securely. Try again or restart the app."); }
                _apiKey = key;
            }
            _confirmClear = false;
            _clearKey.Content = Text("Clear saved key", 15);
            _settingsStatus.Text = "Saved. You’re ready to build your question bank.";
            _settingsStatus.Foreground = Teal;
            UpdateKeyStatus();
            ShowNotice("Settings saved.");
        }
        finally
        {
            _settingsBusy = false;
            UpdateEnabledState();
        }
    }

    private async Task TestConnectionAsync()
    {
        if (!_ready || _settingsBusy || _operationBusy) return;
        var key = (_keyInput.Text ?? "").Trim();
        ValidateKeyInput(key);
        var options = ReadOptions();
        QuizValidator.ValidateOptions(options);
        _settingsBusy = true;
        _settingsStatus.Text = "Checking your key and selected model…";
        _settingsStatus.Foreground = Muted;
        _testCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        UpdateEnabledState();
        try
        {
            await AppServices.AiProvider.TestConnectionAsync(key, options.Model, _testCancellation.Token);
            if (_disposed) return;
            _settingsStatus.Text = "Key and model metadata are accessible. Generation still depends on your project’s quota and model access. Save the key to use it for your books.";
            _settingsStatus.Foreground = Teal;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _settingsStatus.Text = FriendlyError(ex);
                _settingsStatus.Foreground = Error;
            }
        }
        finally
        {
            _testCancellation?.Dispose();
            _testCancellation = null;
            _settingsBusy = false;
            UpdateEnabledState();
        }
    }

    private async Task ClearKeyAsync()
    {
        if (!_ready || _settingsBusy || _operationBusy) return;
        if (!_confirmClear)
        {
            _confirmClear = true;
            _clearKey.Content = Text("Confirm: remove API key", 15, Error);
            _settingsStatus.Text = "Tap again to remove the key and pause any active generation. Your saved books and quizzes will remain.";
            return;
        }
        _settingsBusy = true;
        UpdateEnabledState();
        try
        {
            if (AppServices.Generation.IsRunning)
            {
                AppServices.Generation.Pause();
                await AppServices.Generation.RunningTask;
            }
            try { await AppServices.ApiKeyStore.ClearAsync(); }
            catch { throw new QuizStorageException("The saved key could not be cleared. Please restart the app and try again."); }
            _apiKey = null;
            _keyInput.Text = "";
            _revealKey.IsChecked = false;
            _confirmClear = false;
            _clearKey.Content = Text("Clear saved key", 15);
            _settingsStatus.Text = "API key removed from this app.";
            UpdateKeyStatus();
        }
        finally
        {
            _settingsBusy = false;
            UpdateEnabledState();
        }
    }

    private static void ValidateKeyInput(string key)
    {
        if (key.Length is < 15 or > 300 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
            throw new QuizGenerationException("Paste a complete Gemini API key in Settings, then save it.");
    }

    private void UpdateKeyStatus()
    {
        _keyStatus.Text = string.IsNullOrEmpty(_apiKey)
            ? "Add your own key to generate questions. Saved quizzes work without a key."
            : AppServices.ApiKeyStore.CanPersist ? "Your key is saved on this device." : "Your key is ready for this app session.";
        UpdateBookKeyHint();
    }

    private void UpdateEnabledState()
    {
        if (_disposed) return;
        var editable = _ready && !_settingsBusy && !_operationBusy;
        foreach (var control in new Control[] { _keyInput, _modelInput, _languageInput, _difficultyInput, _reviewsInput, _batchInput, _revealKey, _saveSettings, _testConnection })
            control.IsEnabled = editable;
        _clearKey.IsEnabled = editable && (!string.IsNullOrEmpty(_apiKey) || !string.IsNullOrEmpty(_keyInput.Text));
        _resume.IsVisible = _attempt is not null;
        _resume.IsEnabled = true;
        UpdateBookEnabledState();
    }

    private void ShowNotice(string message, bool error = false, bool warning = false)
    {
        if (_disposed) return;
        _noticeText.Text = message;
        _noticeText.Foreground = error ? Error : warning ? Warning : Teal;
        _notice.Background = error ? PaleError : warning ? PaleWarning : PaleTeal;
        _notice.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private static string FriendlyError(Exception exception) => exception switch
    {
        QuizGenerationException or QuizStorageException => exception.Message,
        OperationCanceledException => "Paused. Completed question batches remain saved on this device.",
        IOException or UnauthorizedAccessException => "The file or device storage could not be accessed. Check available space and try again.",
        HttpRequestException => "Google could not be reached. Check your internet connection and try again.",
        _ => "Something went wrong. Your saved books and completed quizzes are still on this device. Please try again."
    };

    private async Task RunUserActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { ShowNotice(FriendlyError(ex), error: ex is not OperationCanceledException); }
    }

    private Button Button(string label, Func<Task> action, bool primary = false, bool small = false)
    {
        var button = new Button
        {
            Content = Text(label, small ? 13 : 15, primary ? Brushes.White : Ink, FontWeight.SemiBold),
            Background = primary ? Teal : Brushes.White,
            Foreground = primary ? Brushes.White : Ink,
            BorderBrush = primary ? Teal : Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(small ? 12 : 16, 11),
            MinHeight = small ? 42 : 48,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) => await RunUserActionAsync(action);
        return button;
    }

    private static ComboBox Choice(string[] choices, string selected)
    {
        return new ComboBox
        {
            ItemsSource = choices,
            SelectedItem = selected,
            MinHeight = 48,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 16
        };
    }

    private static TextBlock Text(string text, double size = 16, IBrush? color = null, FontWeight? weight = null) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = color ?? Ink,
        FontWeight = weight ?? FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = size * 1.4
    };

    private static StackPanel Stack(double spacing = 12) => new() { Spacing = spacing };
    private static TextBlock Eyebrow(string text) => Text(text, 11, Teal, FontWeight.Bold);
    private static Border Card(Control child, IBrush? background = null) => new()
    {
        Background = background ?? Brushes.White,
        CornerRadius = new CornerRadius(17),
        BorderBrush = background is null ? Line : Brushes.Transparent,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(20),
        Child = child,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private static Control Field(string label, Control input, string? hint = null)
    {
        var panel = Stack(7);
        panel.Children.Add(Text(label, 14, Ink, FontWeight.SemiBold));
        AutomationProperties.SetName(input, label);
        panel.Children.Add(input);
        if (hint is not null) panel.Children.Add(Text(hint, 13, Muted));
        return panel;
    }

    private static ScrollViewer Scroll(StackPanel content)
    {
        content.Margin = new Thickness(20, 16, 20, 28);
        content.MaxWidth = 740;
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        return new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppServices.Generation.Changed -= OnGenerationChanged;
        _lifetime.Cancel();
        _operationCancellation?.Cancel();
        _testCancellation?.Cancel();
        _lifetime.Dispose();
    }
}
