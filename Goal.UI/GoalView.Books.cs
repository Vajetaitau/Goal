using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Goal.Core;

namespace Goal.UI;

public sealed partial class GoalView
{
    private ScrollViewer _booksView = null!;
    private ScrollViewer _chapterView = null!;
    private readonly StackPanel _bookCards = Stack(15);
    private readonly StackPanel _chapterCards = Stack(12);
    private readonly TextBlock _bookKeyHint = Text("", 14, Muted);
    private readonly TextBlock _importStatus = Text("", 14, Teal);
    private readonly TextBlock _chapterTitle = Text("", 28, Ink, FontWeight.Bold);
    private readonly TextBlock _chapterInfo = Text("", 14, Muted);
    private readonly TextBlock _chapterSummary = Text("", 16, Teal, FontWeight.SemiBold);
    private readonly TextBlock _selectionSummary = Text("", 13, Muted);
    private readonly TextBlock _chapterStatus = Text("", 14, Muted);
    private readonly TextBlock _workerTitle = Text("", 13, Teal, FontWeight.SemiBold);
    private readonly TextBlock _workerMessage = Text("", 12, Muted);
    private readonly ProgressBar _workerProgress = new() { Height = 3, Foreground = Teal };
    private readonly ComboBox _targetInput = Choice(["20", "40", "60", "100", "200"], "40");
    private readonly CheckBox _googleConsent = new() { MinHeight = 48, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private HashSet<string> _selectedChapters = [];
    private readonly Dictionary<string, HashSet<string>> _chapterSelections = [];
    private readonly Dictionary<string, (TextBlock Count, TextBlock Status, Button Practice)> _chapterRows = [];
    private IReadOnlyList<StudyBook> _books = [];
    private Button _importButton = null!;
    private Button _cancelImport = null!;
    private Button _generateButton = null!;
    private Button _selectStudySections = null!;
    private Button _workerPause = null!;
    private Button _workerOpen = null!;
    private Border _workerBanner = null!;
    private StackPanel _importProgress = null!;
    private string? _selectedBookId;
    private string? _deleteBookId;
    private int _chapterPage;
    private bool _refreshingAfterProgress;
    private bool _refreshAgain;
    private bool _lastWorkerRunning;
    private long _lastSavedDataVersion;

    private void BuildBookViews()
    {
        _importButton = Button("Choose a PDF", ImportBookAsync, primary: true);
        _cancelImport = Button("Cancel import", () => { _operationCancellation?.Cancel(); return Task.CompletedTask; });
        _importProgress = Stack(9);
        _importProgress.Children.Add(_importStatus);
        _importProgress.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Foreground = Teal });
        _importProgress.Children.Add(_cancelImport);
        _importProgress.IsVisible = false;
        var main = Stack(22);
        main.Children.Add(Eyebrow("FROM READING TO REMEMBERING"));
        main.Children.Add(Text("Turn a PDF\ninto a quiz", 36, Ink, FontWeight.Bold));
        main.Children.Add(Text("Bring a chapter or a whole textbook. Build a question bank at your own pace, then practice while the next batch is being prepared.", 16, Muted));
        var upload = Stack(13);
        upload.Children.Add(Text("Your next study session", 21, Ink, FontWeight.SemiBold));
        upload.Children.Add(Text("Import a PDF from your device. Goal keeps a local copy and organizes it into chapters or page sections.", 15, Muted));
        upload.Children.Add(_importButton);
        upload.Children.Add(Text("PDF · up to 500 MB · up to 5,000 pages", 12, Muted));
        upload.Children.Add(_importProgress);
        main.Children.Add(Card(upload));
        main.Children.Add(_bookKeyHint);
        main.Children.Add(Button("Configure Gemini", () => { Navigate("Settings"); return Task.CompletedTask; }));
        main.Children.Add(Text("Your books", 23, Ink, FontWeight.Bold));
        main.Children.Add(_bookCards);
        main.Children.Add(Text("For study and revision. AI-generated answers need verification against the source, particularly for medical topics. Imported PDFs and question banks are stored on this device.", 13, Muted));
        _booksView = Scroll(main);

        var chapters = Stack(18);
        chapters.Children.Add(Button("← All books", () => { Navigate("Books"); return Task.CompletedTask; }, small: true));
        chapters.Children.Add(_chapterTitle);
        chapters.Children.Add(_chapterInfo);
        chapters.Children.Add(_chapterSummary);
        var options = Stack(12);
        options.Children.Add(Text("Build your question bank", 20, Ink, FontWeight.SemiBold));
        options.Children.Add(Field("Minimum questions per selected section", _targetInput, "Includes questions already saved. Goal processes every page in each selected section, so the final count may be higher. Raise the target later to add more."));
        options.Children.Add(Text("Select chapters below. Questions are saved after every completed batch and become available for practice immediately.", 14, Muted));
        _googleConsent.Content = Text("I agree to send the selected PDF sections to Google Gemini for AI processing. I have permission to share this material.", 14);
        _googleConsent.IsCheckedChanged += (_, _) => UpdateBookEnabledState();
        options.Children.Add(_googleConsent);
        options.Children.Add(Text("Google’s API terms and the project’s billing settings apply. Free quotas may pause work for hours or days; Goal can keep waiting and retry while available. No key is included in saved jobs.", 12, Muted));
        _generateButton = Button("Generate selected chapters", BeginGenerationAsync, primary: true);
        options.Children.Add(_generateButton);
        options.Children.Add(_selectionSummary);
        options.Children.Add(_chapterStatus);
        chapters.Children.Add(Card(options));
        _selectStudySections = Button("Select study sections", () =>
        {
            var book = SelectedBook;
            if (book is not null)
            {
                _selectedChapters.Clear();
                foreach (var chapter in book.Chapters.Where(chapter => !chapter.SuggestedSkip))
                    _selectedChapters.Add(chapter.Id);
            }
            RenderChapterRows();
            return Task.CompletedTask;
        });
        _selectStudySections.IsVisible = false;
        chapters.Children.Add(_selectStudySections);
        var selections = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        selections.Children.Add(Button("Select all", () =>
        {
            var book = SelectedBook;
            if (book is not null) foreach (var chapter in book.Chapters) _selectedChapters.Add(chapter.Id);
            RenderChapterRows();
            return Task.CompletedTask;
        }));
        var none = Button("Clear selection", () => { _selectedChapters.Clear(); RenderChapterRows(); return Task.CompletedTask; });
        Grid.SetColumn(none, 1);
        selections.Children.Add(none);
        chapters.Children.Add(selections);
        chapters.Children.Add(_chapterCards);
        chapters.Children.Add(Text("If no usable chapter bookmarks are present, Goal uses page sections. PDF page numbers refer to the document’s page order, which may differ from printed page labels.", 13, Muted));
        _chapterView = Scroll(chapters);

        _workerMessage.MaxLines = 2;
        _workerMessage.TextTrimming = TextTrimming.CharacterEllipsis;
        var workerText = Stack(3);
        workerText.Children.Add(_workerTitle);
        workerText.Children.Add(_workerMessage);
        workerText.Children.Add(_workerProgress);
        var workerLayout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        workerLayout.Children.Add(workerText);
        var workerActions = Stack(5);
        _workerPause = Button("Pause", async () =>
        {
            if (AppServices.Generation.IsRunning) AppServices.Generation.Pause();
            else if (string.IsNullOrWhiteSpace(_apiKey))
            {
                Navigate("Settings");
                ShowNotice("Save your API key, then tap Resume to continue the saved job.", warning: true);
            }
            else await AppServices.Generation.ContinueAsync(_apiKey);
        }, small: true);
        _workerOpen = Button("View", () =>
        {
            var book = _books.FirstOrDefault(b => b.Id == AppServices.Generation.BookId);
            if (book is not null) ShowBook(book);
            else Navigate("Books");
            return Task.CompletedTask;
        }, small: true);
        workerActions.Children.Add(_workerPause);
        workerActions.Children.Add(_workerOpen);
        Grid.SetColumn(workerActions, 1);
        workerLayout.Children.Add(workerActions);
        _workerBanner = new Border { Background = PaleTeal, Padding = new Thickness(13, 10), CornerRadius = new CornerRadius(11), Margin = new Thickness(18, 0, 18, 10), Child = workerLayout, IsVisible = false };
        AppServices.Generation.Changed += OnGenerationChanged;
        UpdateWorkerStatus();
    }

    private StudyBook? SelectedBook => _books.FirstOrDefault(book => book.Id == _selectedBookId);
    private bool IsBookQuiz(string id) => _books.Any(book => book.Chapters.Any(chapter => chapter.QuizId == id));

    private async Task RefreshBooksAsync()
    {
        _books = await AppServices.Books.ListAsync(_lifetime.Token);
        if (_disposed) return;
        RenderBooks();
        UpdateChapterStats();
    }

    private void RenderBooks()
    {
        _bookCards.Children.Clear();
        if (_books.Count == 0)
        {
            var empty = Stack(6);
            empty.Children.Add(Text("Make room for a new idea", 19, Ink, FontWeight.SemiBold));
            empty.Children.Add(Text("Your imported books will appear here. Choose a PDF above to get started.", 14, Muted));
            _bookCards.Children.Add(Card(empty));
            return;
        }
        foreach (var book in _books)
        {
            var content = Stack(10);
            content.Children.Add(Text(book.Title, 20, Ink, FontWeight.SemiBold));
            content.Children.Add(Text($"{book.PageCount:N0} pages · {book.Chapters.Count:N0} sections · {SizeLabel(book.FileSizeBytes)}", 13, Muted));
            content.Children.Add(Text($"{book.GeneratedQuestionCount:N0} questions ready to practice", 14, Teal, FontWeight.SemiBold));
            content.Children.Add(Text(book.SourceFileName, 12, Muted));
            content.Children.Add(Button("Open chapters", () => { ShowBook(book); return Task.CompletedTask; }, primary: true));
            if (_deleteBookId == book.Id)
            {
                content.Children.Add(Text("Remove this local PDF, its chapter plan, and its question banks? This cannot be undone.", 14, Error));
                content.Children.Add(Button("Confirm delete book", async () =>
                {
                    if (AppServices.Generation.IsRunning && AppServices.Generation.BookId == book.Id)
                        throw new QuizStorageException("Pause this book’s generation before deleting it.");
                    await AppServices.Generation.ForgetAsync(book.Id);
                    await AppServices.Books.DeleteAsync(book.Id, _lifetime.Token);
                    _deleteBookId = null;
                    _chapterSelections.Remove(book.Id);
                    if (_selectedBookId == book.Id)
                    {
                        _selectedBookId = null;
                        _selectedChapters = [];
                    }
                    await RefreshBooksAsync();
                    await RefreshSavedAsync();
                    ShowNotice("Book and its saved question banks deleted.");
                }));
                content.Children.Add(Button("Keep book", () => { _deleteBookId = null; RenderBooks(); return Task.CompletedTask; }));
            }
            else
            {
                var delete = Button("Delete book", () => { _deleteBookId = book.Id; RenderBooks(); return Task.CompletedTask; }, small: true);
                delete.IsEnabled = !_operationBusy && !(AppServices.Generation.IsRunning && AppServices.Generation.BookId == book.Id);
                content.Children.Add(delete);
            }
            _bookCards.Children.Add(Card(content));
        }
    }

    private void ShowBook(StudyBook book)
    {
        if (_selectedBookId != book.Id)
        {
            if (!_chapterSelections.TryGetValue(book.Id, out var selection))
            {
                selection = book.Chapters.Where(chapter => !chapter.SuggestedSkip && !chapter.IsComplete)
                    .Select(chapter => chapter.Id).ToHashSet(StringComparer.Ordinal);
                _chapterSelections.Add(book.Id, selection);
            }
            // Keep each book's explicit choices when navigating away and returning.
            _selectedChapters = selection;
            _selectedChapters.IntersectWith(book.Chapters.Select(chapter => chapter.Id));
            _googleConsent.IsChecked = false;
            _chapterPage = 0;
        }
        _selectedBookId = book.Id;
        _currentPage = "Chapters";
        foreach (var (name, button) in _navigation) button.Background = name == "Books" ? PaleTeal : Brushes.Transparent;
        _page.Content = _chapterView;
        UpdateChapterStats();
        RenderChapterRows();
    }

    private void UpdateChapterStats()
    {
        var book = SelectedBook;
        if (book is null) return;
        _selectStudySections.IsVisible = book.Chapters.Any(chapter => chapter.SuggestedSkip);
        _chapterTitle.Text = book.Title;
        _chapterInfo.Text = $"{book.PageCount:N0} PDF page{(book.PageCount == 1 ? "" : "s")} · {book.ChapterDetection} · {SizeLabel(book.FileSizeBytes)}";
        _chapterSummary.Text = $"{book.GeneratedQuestionCount:N0} questions saved across {book.Chapters.Count:N0} section{(book.Chapters.Count == 1 ? "" : "s")}";
        var generation = AppServices.Generation;
        _chapterStatus.Text = generation.BookId == book.Id && !string.IsNullOrEmpty(generation.Message)
            ? generation.Message : book.LastMessage;
        foreach (var chapter in book.Chapters)
        {
            if (!_chapterRows.TryGetValue(chapter.Id, out var row)) continue;
            row.Count.Text = $"{chapter.GeneratedQuestionCount:N0} / {chapter.TargetQuestionCount:N0} questions · {chapter.ProcessedPageCount:N0}/{chapter.PageCount:N0} pages processed";
            row.Status.Text = chapter.LastMessage;
            row.Practice.IsEnabled = chapter.GeneratedQuestionCount > 0;
        }
        UpdateBookEnabledState();
    }

    private void RenderChapterRows()
    {
        _chapterCards.Children.Clear();
        _chapterRows.Clear();
        var book = SelectedBook;
        if (book is null) return;
        _chapterPage = Math.Clamp(_chapterPage, 0, Math.Max(0, (book.Chapters.Count - 1) / 20));
        foreach (var chapter in book.Chapters.Skip(_chapterPage * 20).Take(20))
        {
            var content = Stack(10);
            var select = new CheckBox
            {
                Content = Text(chapter.Title, 18, Ink, FontWeight.SemiBold),
                IsChecked = _selectedChapters.Contains(chapter.Id),
                MinHeight = 48,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            select.IsCheckedChanged += (_, _) =>
            {
                if (select.IsChecked == true) _selectedChapters.Add(chapter.Id);
                else _selectedChapters.Remove(chapter.Id);
                UpdateBookEnabledState();
            };
            content.Children.Add(select);
            if (chapter.SuggestedSkip)
            {
                var reason = string.IsNullOrWhiteSpace(chapter.SuggestedSkipReason)
                    ? "Likely non-study material" : chapter.SuggestedSkipReason;
                content.Children.Add(new Border
                {
                    Background = PaleWarning,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7),
                    Child = Text("Suggested skip · " + reason, 12, Warning)
                });
            }
            content.Children.Add(Text($"PDF pages {chapter.StartPage:N0}–{chapter.EndPage:N0}", 13, Muted));
            var count = Text($"{chapter.GeneratedQuestionCount:N0} / {chapter.TargetQuestionCount:N0} questions · {chapter.ProcessedPageCount:N0}/{chapter.PageCount:N0} pages processed", 13, Teal);
            var status = Text(chapter.LastMessage, 12, Muted);
            content.Children.Add(count);
            content.Children.Add(status);
            var practice = Button("Practice saved questions", async () =>
            {
                var bank = await AppServices.Books.GetChapterQuizAsync(book.Id, chapter.Id, _lifetime.Token);
                if (bank is null || bank.Questions.Count == 0)
                {
                    ShowNotice("This chapter’s first batch is still being prepared. Try again when questions are saved.");
                    await RefreshBooksAsync();
                    return;
                }
                ShowPracticeChoice(bank);
            }, primary: true);
            practice.IsEnabled = chapter.GeneratedQuestionCount > 0;
            content.Children.Add(practice);
            _chapterRows[chapter.Id] = (count, status, practice);
            _chapterCards.Children.Add(Card(content));
        }
        if (book.Chapters.Count > 20)
        {
            _chapterCards.Children.Add(Text($"Sections {_chapterPage * 20 + 1:N0}–{Math.Min((_chapterPage + 1) * 20, book.Chapters.Count):N0} of {book.Chapters.Count:N0}", 13, Muted));
            if (_chapterPage > 0) _chapterCards.Children.Add(Button("Previous sections", () => { _chapterPage--; RenderChapterRows(); return Task.CompletedTask; }));
            if ((_chapterPage + 1) * 20 < book.Chapters.Count) _chapterCards.Children.Add(Button("More sections", () => { _chapterPage++; RenderChapterRows(); return Task.CompletedTask; }));
        }
        UpdateBookEnabledState();
    }

    private void ShowPracticeChoice(QuizDocument bank)
    {
        if (bank.Questions.Count <= 20) { StartQuiz(bank); return; }
        var content = Stack(17);
        content.Children.Add(Eyebrow("MAKE IT YOUR SESSION"));
        content.Children.Add(Text(bank.Title, 28, Ink, FontWeight.Bold));
        content.Children.Add(Text($"{bank.Questions.Count:N0} questions are ready. Any questions saved in the background will join your next practice session.", 16, Muted));
        content.Children.Add(Button("Practice 20 random questions", () => { StartQuiz(PracticeSample(bank, 20)); return Task.CompletedTask; }, primary: true));
        content.Children.Add(Button("Practice all saved questions", () => { StartQuiz(bank); return Task.CompletedTask; }));
        content.Children.Add(Button("Back to chapters", () => { if (SelectedBook is { } book) ShowBook(book); else Navigate("Books"); return Task.CompletedTask; }));
        _page.Content = Scroll(content);
        _currentPage = "Practice";
    }

    private async Task ImportBookAsync()
    {
        if (!_ready || _operationBusy) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen) throw new QuizStorageException("A file picker is not available on this device.");
        _operationBusy = true;
        _operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        UpdateEnabledState();
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose your PDF book",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("PDF documents") { Patterns = ["*.pdf"], MimeTypes = ["application/pdf"], AppleUniformTypeIdentifiers = ["com.adobe.pdf"] }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            foreach (var extra in files.Skip(1)) extra.Dispose();
            _operationCancellation.Token.ThrowIfCancellationRequested();
            if (!file.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw new QuizGenerationException("Choose a PDF document (.pdf).");
            var properties = await file.GetBasicPropertiesAsync();
            if (properties.Size > (ulong)BookStudyService.MaxPdfBytes)
                throw new QuizGenerationException("This PDF exceeds 500 MB. Split it into smaller books and import one at a time.");
            _importStatus.Text = $"Importing {file.Name}" + (properties.Size is { } size ? $" · {SizeLabel((long)size)}" : "");
            _importProgress.IsVisible = true;
            var progress = new Progress<GenerationProgress>(value => { if (!_disposed) _importStatus.Text = value.Message; });
            await using var stream = await file.OpenReadAsync();
            var book = await AppServices.Books.ImportAsync(stream, file.Name, progress, _operationCancellation.Token);
            await RefreshBooksAsync();
            if (_disposed) return;
            ShowNotice("Book imported locally. Choose chapters and confirm sharing before generating questions.");
            ShowBook(book);
        }
        finally
        {
            _operationBusy = false;
            _importProgress.IsVisible = false;
            _operationCancellation?.Dispose();
            _operationCancellation = null;
            UpdateEnabledState();
        }
    }

    private async Task BeginGenerationAsync()
    {
        var book = SelectedBook;
        if (book is null || AppServices.Generation.IsRunning || _operationBusy) return;
        if (_googleConsent.IsChecked != true)
            throw new QuizGenerationException("Confirm that Google may process the selected PDF sections before generating.");
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            Navigate("Settings");
            throw new QuizGenerationException("Save your Gemini API key in Settings first.");
        }
        if (_selectedChapters.Count == 0) throw new QuizGenerationException("Select at least one chapter.");
        var options = ReadOptions();
        QuizValidator.ValidateOptions(options);
        var target = int.TryParse(_targetInput.SelectedItem as string, out var parsed) ? parsed : 40;
        await AppServices.SettingsStore.SaveAsync(options, _lifetime.Token);
        _notice.IsVisible = false;
        _ = AppServices.Generation.StartAsync(book, _selectedChapters.ToArray(), target, _apiKey, options);
        UpdateBookEnabledState();
    }

    private void UpdateBookKeyHint()
    {
        _bookKeyHint.Text = string.IsNullOrEmpty(_apiKey)
            ? "First time here? Add your Gemini API key in Settings. You can import books before connecting."
            : "Gemini is configured. Import a PDF to get started, or continue a saved book below.";
    }

    private void UpdateBookEnabledState()
    {
        if (_disposed || _importButton is null) return;
        _importButton.IsEnabled = _ready && !_operationBusy;
        _cancelImport.IsEnabled = _operationBusy;
        _targetInput.IsEnabled = !_operationBusy;
        _generateButton.IsEnabled = _ready && !_operationBusy && !AppServices.Generation.IsRunning && _selectedChapters.Count > 0 && _googleConsent.IsChecked == true;
        var incomplete = SelectedBook?.Chapters.Any(chapter => chapter.GeneratedQuestionCount > 0) == true;
        _generateButton.Content = Text(incomplete ? "Continue selected chapters" : "Generate selected chapters", 15, Brushes.White, FontWeight.SemiBold);
        _selectionSummary.Text = $"{_selectedChapters.Count:N0} section{(_selectedChapters.Count == 1 ? "" : "s")} selected. Saved questions stay available during generation.";
    }

    private void OnGenerationChanged(object? sender, EventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var generation = AppServices.Generation;
            var refresh = _lastWorkerRunning != generation.IsRunning || _lastSavedDataVersion != generation.SavedDataVersion;
            _lastSavedDataVersion = generation.SavedDataVersion;
            UpdateWorkerStatus();
            if (refresh) _ = RefreshAfterProgressAsync();
        });
    }

    private void UpdateWorkerStatus()
    {
        if (_disposed || _workerBanner is null) return;
        var generation = AppServices.Generation;
        _workerBanner.IsVisible = generation.IsRunning || generation.WasPaused || generation.LastError is not null;
        _workerTitle.Text = generation.IsRunning ? generation.IsWaiting ? "Waiting to continue" : "Building your question bank" : "Your progress is saved";
        _workerMessage.Text = generation.Message;
        _workerPause.IsVisible = generation.IsRunning || generation.HasPendingJob;
        _workerPause.Content = Text(generation.IsRunning ? "Pause" : "Resume", 13, Ink, FontWeight.SemiBold);
        _workerProgress.IsVisible = generation.IsRunning;
        _workerProgress.IsIndeterminate = generation.TotalSteps <= 0 || generation.IsWaiting;
        _workerProgress.Maximum = Math.Max(1, generation.TotalSteps);
        _workerProgress.Value = Math.Clamp(generation.Step, 0, Math.Max(1, generation.TotalSteps));
        if (_lastWorkerRunning && !generation.IsRunning && !generation.WasPaused && generation.LastError is null)
            ShowNotice("Question bank ready. You can practice it now, including offline.");
        _lastWorkerRunning = generation.IsRunning;
        UpdateChapterStats();
        UpdateBookEnabledState();
    }

    private async Task RefreshAfterProgressAsync()
    {
        if (_refreshingAfterProgress) { _refreshAgain = true; return; }
        _refreshingAfterProgress = true;
        try
        {
            do
            {
                _refreshAgain = false;
                await RefreshBooksAsync();
                await RefreshSavedAsync();
            } while (_refreshAgain && !_disposed);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowNotice(FriendlyError(ex), error: true); }
        finally { _refreshingAfterProgress = false; }
    }

    private static string SizeLabel(long bytes) => bytes >= 1_000_000 ? $"{bytes / 1_000_000d:0.#} MB" : $"{Math.Max(1, bytes / 1000d):0.#} KB";
}
