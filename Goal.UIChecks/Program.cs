using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Goal.Core;
using Goal.UI;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

internal static class Program
{
    private static Window _window = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        var directory = Path.Combine(Path.GetTempPath(), "goal-ui-checks-" + Guid.NewGuid().ToString("N"));
        var output = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine("artifacts", "ui-checks"));
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(directory);
        try
        {
            // Explicitly synthetic local fixtures: no API key and no network request.
            AppServices.Configure(new SessionApiKeyStore(), directory);
            using var builder = new PdfDocumentBuilder();
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            builder.AddPage(PageSize.A4).AddText("UI test fixture. The nucleus contains DNA. Ribosomes make proteins.", 12, new PdfPoint(40, 750), font);
            var book = AppServices.Books.ImportAsync(new MemoryStream(builder.Build()), "Cell biology - UI fixture.pdf").GetAwaiter().GetResult();
            var bank = new QuizDocument
            {
                Id = book.Chapters[0].QuizId,
                Title = "Cell biology · UI test fixture",
                SourceFileName = book.SourceFileName,
                Language = "English",
                Model = "gemini-3.5-flash-lite",
                DocumentPageCount = 1,
                ValidationPasses = 1,
                GenerationBatches = [new(1, 1, 2, DateTimeOffset.UtcNow)],
                Questions =
                [
                    new()
                    {
                        Prompt = "Which structure contains most of a human cell’s DNA?",
                        Options = ["The nucleus", "The cell membrane", "The cytoplasm", "A ribosome"],
                        CorrectAnswerIndex = 0,
                        Explanation = "Most of a human cell’s DNA is located in its nucleus.",
                        Evidence = "The nucleus contains DNA.",
                        SourcePages = [1]
                    },
                    new()
                    {
                        Prompt = "Which structures make proteins?",
                        Options = ["Ribosomes", "Cell membranes", "Chromosomes", "Lysosomes"],
                        CorrectAnswerIndex = 0,
                        Explanation = "Ribosomes assemble proteins according to genetic instructions.",
                        Evidence = "Ribosomes make proteins.",
                        SourcePages = [1]
                    }
                ]
            };
            AppServices.QuizRepository.SaveAsync(bank).GetAwaiter().GetResult();

            AppBuilder.Configure<App>()
                .UseSkia()
                .WithInterFont()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            var view = new GoalView();
            _window = new Window { Width = 390, Height = 844, Content = view, Title = "Goal UI verification" };
            _window.Show();
            PumpUntil(() => FindButton("Choose a PDF").IsEnabled, "App initialization");
            Require(HasText("Turn a PDF\ninto a quiz"), "Books page displays the PDF study hero.");
            Require(HasText("2 questions ready to practice"), "Saved chapter progress is visible after reopening.");
            AssertHorizontalFit();
            Capture(output, "01-books.png");

            Click("Settings");
            Pump();
            Require(HasText("Using the free tier"), "Billing and free-tier guidance is visible.");
            var keyInput = Controls<TextBox>().Single(box => box.PlaceholderText == "Paste your Gemini API key");
            Require(keyInput.PasswordChar != '\0' && !keyInput.RevealPassword, "API key input is masked by default.");
            Require(FindButton("Save settings & key").IsEnabled, "Settings load independently of an API key.");
            AssertHorizontalFit();
            Capture(output, "02-settings.png");

            // Current Google authorization keys can be dotted and longer than 300 characters.
            // These deliberately synthetic values never leave the local session store.
            var revealKey = Controls<CheckBox>().Single(box => TextOf(box.Content) == "Show API key");
            foreach (var syntheticKey in new[]
            {
                "AQ." + new string('A', 64) + "test_123-",
                "AQ." + new string('b', 768) + "test_456-"
            })
            {
                keyInput.Text = syntheticKey;
                Click("Save settings & key");
                PumpUntil(() => FindButton("Save settings & key").IsEnabled, "Saving a synthetic current-format API key");
                Require(AppServices.ApiKeyStore.GetAsync().GetAwaiter().GetResult() == syntheticKey,
                    "Saving a current-format API key preserves its complete exact text.");
                Require(keyInput.PasswordChar != '\0' && !keyInput.RevealPassword && keyInput.Text == syntheticKey,
                    "Saving a key leaves its input masked and unchanged.");
                revealKey.IsChecked = true;
                Pump();
                Require(keyInput.RevealPassword && keyInput.Text == syntheticKey,
                    "Showing a key changes only visibility, never its content.");
                revealKey.IsChecked = false;
                Pump();
                Require(!keyInput.RevealPassword && keyInput.Text == syntheticKey,
                    "Hiding a key preserves its complete text.");
            }

            Click("Books");
            Click("Open chapters");
            Pump();
            var consent = Controls<CheckBox>().Single(box => TextOf(box.Content).StartsWith("I agree to send", StringComparison.Ordinal));
            Require(consent.IsChecked != true, "PDF sharing consent is unchecked by default.");
            Require(!FindButton("Continue selected chapters").IsEnabled, "Generation requires explicit PDF sharing consent.");
            AssertHorizontalFit();
            Capture(output, "03-chapters.png");
            Click("Practice saved questions");
            PumpUntil(() => Controls<RadioButton>().Count() == 4, "Saved quiz opens offline");
            Require(!HasText("CORRECT ANSWER") && !HasText("Why this answer?"), "Quiz mode does not reveal the answer key.");
            Require(Controls<RadioButton>().All(radio => radio.IsChecked != true), "Fresh questions begin unanswered.");
            AssertHorizontalFit();
            Capture(output, "04-quiz.png");

            var radios = Controls<RadioButton>().ToArray();
            radios[0].IsChecked = true;
            radios[1].IsChecked = true;
            Require(radios.Count(radio => radio.IsChecked == true) == 1, "Radio answers remain mutually exclusive.");
            radios.Single(radio => TextOf(radio.Content) == "The nucleus").IsChecked = true;
            Click("Next question");
            Click("Back");
            Require(Controls<RadioButton>().Single(radio => TextOf(radio.Content) == "The nucleus").IsChecked == true,
                "Answer selection survives question navigation.");
            Click("Next question");
            Click("Finish quiz");
            Require(FindButton("Finish with unanswered questions").IsVisible, "Finishing with an unanswered question requires confirmation.");
            Click("Finish with unanswered questions");
            Require(HasText("1 / 2") && HasText("1 answered · 1 unanswered"), "Score counts unanswered questions explicitly.");
            AssertHorizontalFit();
            Capture(output, "05-results.png");
            Click("Review answers & sources");
            Require(HasText("CORRECT ANSWER · YOUR CHOICE") && HasText("Evidence in the source") && HasText("PDF page 1"),
                "Review shows selected/correct answer, explanation, evidence and original PDF page.");
            Capture(output, "06-review.png");
            Click("Settings");
            Click("Resume quiz");
            Require(HasText("Review 1 of 2"), "An active review survives tab navigation.");
            Click("Books");
            _window.Width = 320;
            Pump();
            AssertHorizontalFit();
            Capture(output, "07-narrow-books.png");
            Require(bank.Questions[0].Options[0] == "The nucleus" && bank.Questions[0].CorrectAnswerIndex == 0,
                "Practice does not mutate the source answer key.");

            view.Dispose();
            _window.Close();
            Console.WriteLine("PASS: native UI at390x844/320px, offline chapter banks, dotted/long key save round-trip and masking, upload consent, radio exclusivity, answer navigation, explicit unanswered score, source review, tab-state preservation.");
            Console.WriteLine("Screenshots: " + output);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    private static IEnumerable<T> Controls<T>() where T : Control => _window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);
    private static string TextOf(object? content) => content is TextBlock block ? block.Text ?? "" : content?.ToString() ?? "";
    private static Button FindButton(string label) => Controls<Button>().First(button => TextOf(button.Content) == label);
    private static bool HasText(string text) => Controls<TextBlock>().Any(block => block.Text == text);
    private static void Click(string label)
    {
        var button = FindButton(label);
        Require(button.IsEnabled, "Button is enabled: " + label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(15))
        {
            Pump();
            if (condition()) return;
            Thread.Sleep(10);
        }
        throw new Exception("Timed out: " + description);
    }

    private static void Capture(string output, string fileName)
    {
        Pump();
        using var bitmap = _window.CaptureRenderedFrame() ?? throw new Exception("No rendered headless frame.");
        bitmap.Save(Path.Combine(output, fileName), PngBitmapEncoderOptions.Default);
    }

    private static void AssertHorizontalFit()
    {
        Pump();
        foreach (var control in Controls<Button>().Cast<Control>().Concat(Controls<RadioButton>()).Concat(Controls<TextBox>()))
        {
            var position = control.TranslatePoint(default, _window);
            if (position is null || control.Bounds.Width < 1) continue;
            Require(position.Value.X >= -1 && position.Value.X + control.Bounds.Width <= _window.ClientSize.Width + 1,
                $"Control stays within the mobile viewport: {control.GetType().Name} ({position.Value.X:0}, {control.Bounds.Width:0}).");
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
