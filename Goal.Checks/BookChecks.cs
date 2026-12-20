using Goal.Core;
using Goal.UI;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Writer;

internal static class BookChecks
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "goal-book-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var repository = new JsonQuizRepository(Path.Combine(directory, "quizzes"));
            var provider = new ControlledProvider();
            var service = new BookStudyService(directory, provider, repository);
            var book = await service.ImportAsync(new MemoryStream(CreatePdf(53, true)), "Medicine.pdf");
            Require(book.PageCount == 53 && book.Chapters.Count == 2, "Bookmarks create two chapters without losing pages.");
            Require(book.Chapters[0].StartPage == 1 && book.Chapters[0].EndPage == 26 && book.Chapters[1].StartPage == 27 && book.Chapters[1].EndPage == 53,
                "Chapter ranges cover every original PDF page exactly once.");
            var selected = book.Chapters.Select(c => c.Id).ToArray();
            var settings = new QuizGenerationOptions { QuestionCount = 20 };
            var running = service.GenerateAsync(book, selected, 45, "fake-key-only", settings);
            await provider.SecondCallEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var playable = await service.GetChapterQuizAsync(book.Id, book.Chapters[0].Id);
            Require(playable?.Questions.Count == 20 && playable.GenerationBatches.Count == 1,
                "First batch is playable while the next AI request is still in flight.");
            var activeAttempt = new QuizAttempt(playable!, new Random(17));
            provider.AllowQuota.SetResult();
            try { await running; throw new Exception("Expected a quota pause."); }
            catch (QuizGenerationException exception) when (exception.IsQuotaExceeded) { }
            Require((await repository.ListAsync()).Single().Questions.Count == 20, "Quota failure retains committed questions.");

            // Simulate process restart: source PDF, bank and coverage checkpoint come from disk.
            service = new BookStudyService(directory, provider, repository);
            var reopened = (await service.ListAsync()).Single();
            Require(reopened.Chapters[0].GeneratedQuestionCount == 20 && reopened.Chapters[0].ProcessedPageCount == 20,
                "Book progress is restored from the committed bank after restart.");
            var complete = await service.GenerateAsync(reopened, selected, 45, "fake-key-only", settings);
            Require(complete.Chapters.All(c => c.IsComplete && c.GeneratedQuestionCount == 45), "Resume reaches both targets and full page coverage.");
            Require(provider.FirstPages[2] == 21, "After a quota failure resume starts at the unsaved page range.");
            var firstBank = await service.GetChapterQuizAsync(book.Id, book.Chapters[0].Id);
            var secondBank = await service.GetChapterQuizAsync(book.Id, book.Chapters[1].Id);
            Require(firstBank!.Questions.Count == 45 && secondBank!.Questions.Count == 45, "Question banks grow incrementally.");
            Require(secondBank!.Questions.All(q => q.SourcePages.All(p => p >= 27 && p <= 53)), "Chunk-relative evidence pages map back to the full book.");
            Require(activeAttempt.Questions.Count == 20, "An active quiz remains a stable snapshot as its bank grows.");
            var callsBefore = provider.Calls;
            await service.GenerateAsync(complete, selected, 45, "fake-key-only", settings);
            Require(provider.Calls == callsBefore, "Completed jobs do not spend more AI requests on restart.");

            var fallback = await service.ImportAsync(new MemoryStream(CreatePdf(53, false)), "Without bookmarks.pdf");
            Require(fallback.Chapters.Count == 3 && fallback.Chapters.Last().EndPage == 53, "No-bookmark fallback retains final pages.");
            var lowTarget = await service.GenerateAsync(fallback, fallback.Chapters.Select(c => c.Id).ToArray(), 1, "fake-key-only", settings);
            Require(lowTarget.Chapters.All(c => c.IsComplete), "Even a low question target processes all pages.");
            try { await service.ImportAsync(new MemoryStream("not a pdf"u8.ToArray()), "invalid.pdf"); throw new Exception("Invalid PDF accepted."); }
            catch (QuizGenerationException) { }
            try { await service.DeleteAsync("../../unsafe"); throw new Exception("Unsafe path accepted."); }
            catch (QuizStorageException) { }
            await service.DeleteAsync(book.Id);
            Require((await service.ListAsync()).Count == 1, "Deleting a book removes only that book and its chapter banks.");
            Require((await repository.ListAsync()).All(q => fallback.Chapters.Any(c => c.QuizId == q.Id)), "Deleted book questions are removed.");
            var emptyProvider = new ControlledProvider { SkipAll = true };
            var emptyService = new BookStudyService(directory, emptyProvider, repository);
            var emptyBook = await emptyService.ImportAsync(new MemoryStream(CreatePdf(27, false)), "Contents only.pdf");
            var skipped = await emptyService.GenerateAsync(emptyBook, emptyBook.Chapters.Select(c => c.Id).ToArray(), 40, "fake-key-only", settings);
            Require(skipped.Chapters.All(c => c.IsComplete && c.NoStudyMaterial && c.GeneratedQuestionCount == 0), "Non-study pages are recorded and do not block later sections.");
            var skipCalls = emptyProvider.Calls;
            await emptyService.GenerateAsync(skipped, skipped.Chapters.Select(c => c.Id).ToArray(), 40, "fake-key-only", settings);
            Require(emptyProvider.Calls == skipCalls, "Non-study page checkpoints also survive and avoid repeat uploads.");
            await CheckSectionSuggestionsAsync(Path.Combine(directory, "suggestions"));
            Console.WriteLine("PASS: book import, bookmark/fallback coverage, live playable banks, quota checkpoint/restart, page remapping, stable quiz snapshots, no-repeat completion, deletion.");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task CheckSectionSuggestionsAsync(string directory)
    {
        var repository = new JsonQuizRepository(Path.Combine(directory, "quizzes"));
        var provider = new ControlledProvider();
        var service = new BookStudyService(directory, provider, repository);
        string[] titles = ["Front cover", "Title page", "Table of contents", "Acknowledgements", "Index", "References", "Bibliography", "III. References",
            "Introduction", "Appendix", "Glossary", "Body mass index", "Reference ranges", "References for clinical practice"];
        var pages = titles.Select((_, index) => $"Original page {index + 1}. Study content for verification.").ToArray();
        var book = await service.ImportAsync(new MemoryStream(CreateSuggestionPdf(pages, titles)), "Section suggestions.pdf");
        Require(book.Chapters.Take(8).All(c => c.SuggestedSkip && !string.IsNullOrWhiteSpace(c.SuggestedSkipReason))
            && book.Chapters.Skip(8).All(c => !c.SuggestedSkip), "Exact front/back matter titles are suggestions; study titles containing similar words stay selected.");
        Require(book.Chapters.SelectMany(c => Enumerable.Range(c.StartPage, c.PageCount)).SequenceEqual(Enumerable.Range(1, pages.Length)),
            "Suggested skips preserve all source pages exactly once.");
        var manual = await service.GenerateAsync(book, [book.Chapters[5].Id], 1, "fake-key-only", new QuizGenerationOptions());
        Require(manual.Chapters[5].GeneratedQuestionCount == 1, "A user can explicitly generate questions for a suggested-skip section.");

        // Simulate an existing index from before suggestion fields were introduced.
        var path = Path.Combine(directory, "books", book.Id, "book.json");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        foreach (var chapter in legacy["Chapters"]!.AsArray())
        {
            chapter!.AsObject().Remove("SuggestedSkip");
            chapter.AsObject().Remove("SuggestedSkipReason");
        }
        await File.WriteAllTextAsync(path, legacy.ToJsonString());
        var reopened = (await service.ListAsync()).Single();
        Require(reopened.Chapters.Take(8).All(c => c.SuggestedSkip)
            && reopened.Chapters.Select(c => c.Id).SequenceEqual(book.Chapters.Select(c => c.Id))
            && reopened.Chapters[5].GeneratedQuestionCount == 1, "Old-book title hints preserve section IDs and saved questions.");

        var mixedPages = Enumerable.Range(1, 30).Select(p => $"Original page {p}. Study content for verification.").ToArray();
        mixedPages[0] = "Title page\nSynthetic medicine textbook";
        mixedPages[1] = "Contents\nAnatomy ........ 3\nPhysiology ........ 14";
        var mixed = await service.ImportAsync(new MemoryStream(CreateSuggestionPdf(mixedPages)), "Mixed opening section.pdf");
        Require(mixed.Chapters.Where(c => c.SuggestedSkip).SelectMany(c => Enumerable.Range(c.StartPage, c.PageCount)).SequenceEqual([1, 2]),
            "Explicit non-study edge pages are split out; a mixed 25-page section is not skipped wholesale.");
        Require(mixed.Chapters.SelectMany(c => Enumerable.Range(c.StartPage, c.PageCount)).SequenceEqual(Enumerable.Range(1, 30))
            && mixed.Chapters.Where(c => c.StartPage >= 3).All(c => !c.SuggestedSkip), "Mixed-section study pages remain available and selected by default.");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "books", mixed.Id, "book.json")))!;
        Require(saved["Chapters"]!.AsArray().Take(2).All(c => c!["SuggestedSkip"]!.GetValue<bool>()), "PDF-content suggestions are persisted with the source index.");
        Console.WriteLine("PASS: anchored section suggestions, protected study titles, old-index reconciliation, manual override, mixed-section page coverage.");
    }

    private static byte[] CreateSuggestionPdf(string[] pages, string[]? bookmarks = null)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            var top = 750;
            foreach (var line in text.Split('\n'))
            {
                page.AddText(line, 12, new PdfPoint(40, top), font);
                top -= 20;
            }
        }
        if (bookmarks is not null)
            builder.Bookmarks = new Bookmarks(bookmarks.Select((title, index) => new DocumentBookmarkNode(title, 0,
                new ExplicitDestination(index + 1, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), [])).ToArray());
        return builder.Build();
    }

    internal static byte[] CreatePdf(int pages, bool bookmarks)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var page = 1; page <= pages; page++)
            builder.AddPage(PageSize.A4).AddText($"Original page {page}. Study content for verification.", 12, new PdfPoint(40, 750), font);
        if (bookmarks)
            builder.Bookmarks = new Bookmarks(new BookmarkNode[]
            {
                new DocumentBookmarkNode("Chapter One", 0, new ExplicitDestination(1, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), []),
                new DocumentBookmarkNode("Chapter Two", 0, new ExplicitDestination(27, ExplicitDestinationType.FitPage, ExplicitDestinationCoordinates.Empty), [])
            });
        return builder.Build();
    }

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class ControlledProvider : IQuizAiProvider
    {
        public int Calls;
        public bool SkipAll;
        public List<int> FirstPages { get; } = [];
        public TaskCompletionSource SecondCallEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowQuota { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task TestConnectionAsync(string key, string model, CancellationToken token = default) => Task.CompletedTask;
        public async Task<QuizDocument> GenerateAsync(Stream pdf, string filename, string key, QuizGenerationOptions options,
            IProgress<GenerationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var call = ++Calls;
            using var source = PdfDocument.Open(pdf);
            var first = int.Parse(source.GetPage(1).Text.Split(' ')[2].TrimEnd('.'));
            FirstPages.Add(first);
            if (SkipAll) throw new NoStudyMaterialException();
            if (call == 2)
            {
                SecondCallEntered.TrySetResult();
                await AllowQuota.Task.WaitAsync(cancellationToken);
                throw new QuizGenerationException("Quota reached", isQuotaExceeded: true, retryAfter: TimeSpan.FromDays(1));
            }
            return new QuizDocument
            {
                Title = "Study questions", SourceFileName = filename, Language = "English", Model = options.Model,
                Difficulty = options.Difficulty, ValidationPasses = options.ValidationPasses, DocumentPageCount = source.NumberOfPages,
                Questions = Enumerable.Range(1, options.QuestionCount).Select(index => new QuizQuestion
                {
                    Prompt = $"Question {index} from batch {call}?", Options = ["Answer A", "Answer B", "Answer C", "Answer D"],
                    CorrectAnswerIndex = index % 4, Explanation = "Source-supported explanation.", Evidence = "Study content for verification.",
                    SourcePages = source.NumberOfPages > 1 ? [1, source.NumberOfPages] : [1]
                }).ToList()
            };
        }
    }
}
