using System.Text.Json;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Writer;

namespace Goal.Core;

/// <summary>Local book storage, full source coverage, and resumable incremental question banks.</summary>
public sealed class BookStudyService(string dataDirectory, IQuizAiProvider provider, IQuizRepository quizzes)
{
    public const long MaxPdfBytes = 500_000_000;
    public const int MaxPageCount = 5000;
    public const int MaxQuestionsPerChapter = 1000;
    private const int PagesPerSection = 25;
    private const int PagesPerBatch = 20;
    private const int QuestionsPerBatch = 20;
    private const long PreferredBatchBytes = 24_000_000;
    private readonly string _directory = Path.Combine(Path.GetFullPath(dataDirectory), "books");
    private readonly SemaphoreSlim _generation = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<StudyBook> ImportAsync(Stream pdf, string fileName,
        IProgress<GenerationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        if (!pdf.CanRead) throw new QuizGenerationException("This file cannot be read. Choose the PDF again.");
        var id = Guid.NewGuid().ToString("N");
        var directory = BookDirectory(id);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "source.pdf");
        try
        {
            progress?.Report(new("Copying the book to this device…", 0, 3));
            long total = 0;
            var buffer = new byte[128 * 1024];
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true))
            {
                int count;
                while ((count = await pdf.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += count;
                    if (total > MaxPdfBytes) throw new QuizGenerationException("Choose a PDF smaller than 500 MB. Split larger books into volumes first.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }
            if (total < 8) throw new QuizGenerationException("The selected file is empty or is not a PDF.");
            using (var header = File.OpenRead(path))
            {
                var bytes = new byte[(int)Math.Min(total, 1024)];
                header.ReadExactly(bytes);
                if (!System.Text.Encoding.ASCII.GetString(bytes).Contains("%PDF-", StringComparison.Ordinal))
                    throw new QuizGenerationException("Choose a PDF file. Renaming another file to .pdf does not convert it.");
            }
            progress?.Report(new("Reading page count and chapter bookmarks…", 1, 3));
            var safeName = CleanText(Path.GetFileName(fileName.Replace('\\', '/')), 220);
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "Book.pdf";
            var book = await Task.Run(() => Inspect(path, safeName, id, total, cancellationToken), cancellationToken);
            await SaveBookAsync(book, cancellationToken);
            progress?.Report(new($"Imported {book.PageCount:N0} pages in {book.Chapters.Count:N0} sections. Nothing has been uploaded yet.", 3, 3));
            return book;
        }
        catch (OperationCanceledException) { TryDeleteDirectory(directory); throw; }
        catch (QuizGenerationException) { TryDeleteDirectory(directory); throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            TryDeleteDirectory(directory);
            throw new QuizGenerationException("The book could not be imported. Check available storage and use an unprotected, valid PDF.");
        }
    }

    public async Task<IReadOnlyList<StudyBook>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_directory)) return [];
        var banks = (await quizzes.ListAsync(cancellationToken)).ToDictionary(q => q.Id, StringComparer.Ordinal);
        var result = new List<StudyBook>();
        foreach (var directory in Directory.EnumerateDirectories(_directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory);
            if (!QuizValidator.IsValidId(id)) continue;
            try
            {
                var book = await LoadBookAsync(id, cancellationToken);
                result.Add(book with { Chapters = book.Chapters.Select(chapter => Reconcile(chapter, banks.GetValueOrDefault(chapter.QuizId))).ToList() });
            }
            catch (Exception e) when (e is IOException or JsonException or QuizStorageException or UnauthorizedAccessException) { /* Preserve damaged entries for recovery. */ }
        }
        return result.OrderByDescending(x => x.ImportedAt).ToArray();
    }

    public async Task<QuizDocument?> GetChapterQuizAsync(string bookId, string chapterId, CancellationToken cancellationToken = default)
    {
        var book = await LoadBookAsync(bookId, cancellationToken);
        var chapter = book.Chapters.FirstOrDefault(x => x.Id == chapterId)
            ?? throw new QuizStorageException("That chapter is no longer available.");
        return (await quizzes.ListAsync(cancellationToken)).FirstOrDefault(q => q.Id == chapter.QuizId);
    }

    public async Task<StudyBook> GenerateAsync(StudyBook book, IReadOnlyList<string> chapterIds, int questionsPerChapter,
        string apiKey, QuizGenerationOptions options, IProgress<GenerationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (questionsPerChapter is < 1 or > MaxQuestionsPerChapter)
            throw new QuizGenerationException("Choose between 1 and 1,000 questions per chapter.");
        QuizValidator.ValidateOptions(options);
        if (string.IsNullOrWhiteSpace(apiKey)) throw new QuizGenerationException("Add your Gemini API key in Settings first.");
        if (!await _generation.WaitAsync(0, cancellationToken))
            throw new QuizGenerationException("Another book is already being processed. Pause it before starting a new one.");
        try
        {
            book = await LoadBookAsync(book.Id, cancellationToken); // Never trust a stale UI snapshot as a checkpoint.
            var selected = chapterIds.ToHashSet(StringComparer.Ordinal);
            if (selected.Count == 0 || selected.Any(id => !book.Chapters.Any(c => c.Id == id)))
                throw new QuizGenerationException("Select at least one chapter from this book.");
            book = book with
            {
                LastMessage = "Generating questions",
                Chapters = book.Chapters.Select(c => selected.Contains(c.Id) ? c with { TargetQuestionCount = questionsPerChapter } : c).ToList()
            };
            await SaveBookAsync(book, cancellationToken);
            var banks = (await quizzes.ListAsync(cancellationToken)).ToDictionary(q => q.Id, StringComparer.Ordinal);
            var selectedCount = selected.Count;
            var finishedChapters = 0;
            foreach (var originalChapter in book.Chapters.Where(c => selected.Contains(c.Id)).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chapter = originalChapter;
                var bank = banks.GetValueOrDefault(chapter.QuizId);
                var noProgress = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var records = bank?.GenerationBatches ?? [];
                    var missing = FirstUncoveredPage(chapter, records.Concat(chapter.SkippedRanges));
                    var existingCount = bank?.Questions.Count ?? 0;
                    if (missing > chapter.EndPage && existingCount == 0)
                    {
                        chapter = chapter with { NoStudyMaterial = true };
                        break;
                    }
                    if (missing > chapter.EndPage && existingCount >= questionsPerChapter) break;
                    var usefulRanges = records.Where(r => r.QuestionCount > 0).DistinctBy(r => r.StartPage).ToList();
                    var repeat = usefulRanges.Count > 0 ? usefulRanges[records.Count % usefulRanges.Count] : null;
                    var start = missing <= chapter.EndPage ? missing : repeat?.StartPage ?? chapter.StartPage;
                    var end = missing <= chapter.EndPage ? Math.Min(chapter.EndPage, start + PagesPerBatch - 1) : repeat?.EndPage ?? chapter.EndPage;
                    var remainingSections = missing <= chapter.EndPage ? (chapter.EndPage - start + PagesPerBatch) / PagesPerBatch : 1;
                    var count = Math.Clamp((int)Math.Ceiling((double)Math.Max(1, questionsPerChapter - existingCount) / remainingSections), 1, Math.Min(options.QuestionCount, QuestionsPerBatch));
                    var prefix = $"{chapter.Title} · {existingCount:N0}/{questionsPerChapter:N0} questions";
                    progress?.Report(new($"{prefix} · Preparing PDF pages {start}–{end}…", finishedChapters, selectedCount));
                    var slice = await Task.Run(() => CreateSlice(book.Id, start, end, cancellationToken), cancellationToken);
                    try
                    {
                        await using var stream = File.OpenRead(slice.Path);
                        var forwarding = new ForwardProgress(p => progress?.Report(new($"{prefix} · PDF pages {start}–{slice.EndPage} · {p.Message}", finishedChapters, selectedCount)));
                        QuizDocument batch;
                        try
                        {
                            batch = await provider.GenerateAsync(stream, $"pages-{start}-{slice.EndPage}.pdf", apiKey,
                                options with { QuestionCount = count, ExcludedQuestionPrompts = bank?.Questions.Select(q => q.Prompt).TakeLast(200).ToList() ?? [] },
                                forwarding, cancellationToken);
                        }
                        catch (NoStudyMaterialException)
                        {
                            // Empty/non-study sections have no quiz file yet, so their coverage lives in the book index.
                            if (missing > chapter.EndPage)
                                throw new QuizGenerationException("This section has no further study material. Your saved questions remain available; lower the target before resuming.");
                            chapter = Reconcile(chapter with { SkippedRanges = [.. chapter.SkippedRanges, new(start, slice.EndPage, 0, DateTimeOffset.UtcNow)],
                                LastMessage = $"PDF pages {start}–{slice.EndPage}: no study material found" }, bank);
                            book = ReplaceChapter(book, chapter);
                            await SaveBookAsync(book, CancellationToken.None);
                            progress?.Report(new(chapter.LastMessage + "; continuing to the next pages.", finishedChapters, selectedCount, true));
                            continue;
                        }
                        QuizValidator.Validate(batch);
                        var seen = (bank?.Questions ?? []).Select(q => QuizValidator.NormalizeForComparison(q.Prompt)).ToHashSet(StringComparer.Ordinal);
                        var added = batch.Questions.Where(q => q.SourcePages.All(p => p <= slice.EndPage - start + 1))
                            .Where(q => seen.Add(QuizValidator.NormalizeForComparison(q.Prompt))).Take(count)
                            .Select(q => q with { SourcePages = q.SourcePages.Select(p => p + start - 1).ToList() }).ToList();
                        if (added.Count == 0 && bank is null)
                            throw new QuizGenerationException("No usable questions were returned for this section. Try a clearer PDF or another section.");
                        noProgress = added.Count == 0 ? noProgress + 1 : 0;
                        bank = (bank ?? batch) with
                        {
                            Id = chapter.QuizId,
                            Title = CleanText($"{book.Title} — {chapter.Title}", 250),
                            SourceFileName = book.SourceFileName,
                            DocumentPageCount = book.PageCount,
                            Questions = [.. bank?.Questions ?? [], .. added],
                            Warnings = (bank?.Warnings ?? []).Concat(batch.Warnings).Distinct().Take(19).Append("AI-generated study material. Check the original book; this is not clinical guidance. Page references use PDF page numbers.").ToList(),
                            GenerationBatches = [.. records, new(start, slice.EndPage, added.Count, DateTimeOffset.UtcNow)]
                        };
                        // The bank and its page checkpoint are one atomic document. Commit a completed batch even if Pause was just pressed.
                        await quizzes.SaveAsync(bank, CancellationToken.None);
                        banks[chapter.QuizId] = bank;
                        chapter = Reconcile(chapter, bank) with { LastMessage = $"Saved {bank.Questions.Count:N0} questions" };
                        book = ReplaceChapter(book, chapter) with { LastMessage = $"Saved {book.Chapters.Where(c => c.Id != chapter.Id).Sum(c => c.GeneratedQuestionCount) + chapter.GeneratedQuestionCount:N0} questions; generation continues" };
                        await SaveBookAsync(book, CancellationToken.None);
                        progress?.Report(new($"{chapter.Title}: {bank.Questions.Count:N0} questions saved. Ready to play while generation continues.", finishedChapters, selectedCount, true));
                        if (noProgress >= 3)
                            throw new QuizGenerationException("This section is producing repeated questions. Saved questions are ready to play. Lower its target or choose other chapters before continuing.");
                    }
                    finally { TryDeleteFile(slice.Path); }
                }
                chapter = Reconcile(chapter, bank) with { LastMessage = chapter.NoStudyMaterial ? "No study material · all section pages processed" : "Target reached · all chapter pages processed" };
                book = ReplaceChapter(book, chapter);
                await SaveBookAsync(book, CancellationToken.None);
                finishedChapters++;
                progress?.Report(new($"Completed {chapter.Title}. {finishedChapters}/{selectedCount} selected sections finished.", finishedChapters, selectedCount, true));
            }
            book = book with { LastMessage = "Selected sections complete · questions saved on this device" };
            await SaveBookAsync(book, CancellationToken.None);
            return book;
        }
        finally { _generation.Release(); }
    }

    public async Task DeleteAsync(string bookId, CancellationToken cancellationToken = default)
    {
        if (!await _generation.WaitAsync(0, cancellationToken))
            throw new QuizStorageException("Pause generation before deleting a book.");
        try
        {
            var book = await LoadBookAsync(bookId, cancellationToken);
            foreach (var chapter in book.Chapters) await quizzes.DeleteAsync(chapter.QuizId, cancellationToken);
            Directory.Delete(BookDirectory(bookId), true);
        }
        catch (IOException) { throw new QuizStorageException("The book could not be removed from this device. Try again."); }
        finally { _generation.Release(); }
    }

    private static StudyBook Inspect(string path, string name, string id, long bytes, CancellationToken cancellationToken)
    {
        using var pdf = PdfDocument.Open(path);
        if (pdf.NumberOfPages is < 1 or > MaxPageCount)
            throw new QuizGenerationException("This version accepts books with 1–5,000 pages. Split larger books into volumes first.");
        var chapters = new List<StudyChapter>();
        var pageSections = new HashSet<string>(StringComparer.Ordinal);
        var method = "25-page sections (no usable chapter bookmarks)";
        try
        {
            if (pdf.TryGetBookmarks(out var bookmarks))
            {
                // Choose the shallowest useful level. A single wrapper bookmark is ignored.
                var nodes = Flatten(bookmarks.Roots, cancellationToken).OfType<DocumentBookmarkNode>()
                    .Where(n => n.PageNumber >= 1 && n.PageNumber <= pdf.NumberOfPages && !string.IsNullOrWhiteSpace(n.Title)).ToList();
                var level = nodes.GroupBy(n => n.Level).OrderBy(g => g.Key)
                    .FirstOrDefault(g => g.Select(n => n.PageNumber).Distinct().Count() >= 2);
                if (level is not null)
                {
                    var starts = level.OrderBy(n => n.PageNumber).DistinctBy(n => n.PageNumber).ToList();
                    if (starts[0].PageNumber > 1)
                    {
                        var opening = new StudyChapter { Title = "Opening pages", StartPage = 1, EndPage = starts[0].PageNumber - 1 };
                        chapters.Add(opening);
                        pageSections.Add(opening.Id);
                    }
                    for (var i = 0; i < starts.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        chapters.Add(new() { Title = CleanText(starts[i].Title, 180), StartPage = starts[i].PageNumber,
                            EndPage = i + 1 < starts.Count ? starts[i + 1].PageNumber - 1 : pdf.NumberOfPages });
                    }
                    method = "PDF chapter bookmarks";
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException) { chapters.Clear(); pageSections.Clear(); }
        if (chapters.Count == 0)
        {
            for (var start = 1; start <= pdf.NumberOfPages; start += PagesPerSection)
            {
                var section = new StudyChapter { Title = $"Section {chapters.Count + 1} · pages {start}–{Math.Min(start + PagesPerSection - 1, pdf.NumberOfPages)}", StartPage = start, EndPage = Math.Min(start + PagesPerSection - 1, pdf.NumberOfPages) };
                chapters.Add(section);
                pageSections.Add(section.Id);
            }
        }
        chapters = SuggestSections(pdf, chapters, pageSections, cancellationToken);
        var title = CleanText(Path.GetFileNameWithoutExtension(name), 180);
        return new StudyBook { Id = id, Title = title.Length == 0 ? "Study book" : title, SourceFileName = name,
            PageCount = pdf.NumberOfPages, FileSizeBytes = bytes, ChapterDetection = method, Chapters = chapters };
    }

    private static List<StudyChapter> SuggestSections(PdfDocument pdf, List<StudyChapter> chapters,
        HashSet<string> pageSections, CancellationToken cancellationToken)
    {
        // Inspect only a small number of edge pages. Image-only/scanned pages are never
        // considered blank or non-study merely because local text extraction is empty.
        var pageHints = new Dictionary<int, SectionSuggestion>();
        var candidates = Enumerable.Range(1, Math.Min(8, pdf.NumberOfPages))
            .Concat(Enumerable.Range(Math.Max(1, pdf.NumberOfPages - 7), Math.Min(8, pdf.NumberOfPages))).Distinct();
        foreach (var number in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!chapters.Any(c => pageSections.Contains(c.Id) && number >= c.StartPage && number <= c.EndPage)) continue;
            try
            {
                var page = pdf.GetPage(number);
                if (page.Letters.Count > 10_000) continue;
                var hint = SuggestPage(ContentOrderTextExtractor.GetText(page));
                if (hint is not null) pageHints[number] = hint;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is not OutOfMemoryException) { /* A suggestion must never prevent import. */ }
        }

        var result = new List<StudyChapter>();
        foreach (var chapter in chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pageSections.Contains(chapter.Id) || !pageHints.Keys.Any(p => p >= chapter.StartPage && p <= chapter.EndPage))
            {
                result.Add(ApplyTitleSuggestion(chapter));
                continue;
            }
            // Split only the individually identified pages from a mixed fallback section.
            // Every original page remains present, once, and can be selected explicitly.
            for (var start = chapter.StartPage; start <= chapter.EndPage;)
            {
                var hint = pageHints.GetValueOrDefault(start);
                var end = start;
                while (end < chapter.EndPage && pageHints.GetValueOrDefault(end + 1) == hint) end++;
                result.Add(new StudyChapter
                {
                    Title = hint?.Heading ?? $"Study pages {start}–{end}", StartPage = start, EndPage = end,
                    SuggestedSkip = hint is not null, SuggestedSkipReason = hint?.Reason
                });
                start = end + 1;
            }
        }
        return result;
    }

    private static SectionSuggestion? SuggestPage(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 30_000) return null;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !Regex.IsMatch(line, @"^(?:[0-9]{1,5}|[ivxlcdm]{1,8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToArray();
        if (lines.Length == 0) return null;
        var hint = SuggestTitle(lines[0]);
        if (hint is null) return null;
        var body = lines.Skip(1).ToArray();
        // An explicit new study heading on the same page makes the page ambiguous.
        if (body.Any(line => NormalizeSectionTitle(line) is "introduction" or "appendix" or "glossary"
            || Regex.IsMatch(line, @"^(?:chapter|section|part)\s+[0-9ivxlcdm]+(?:\b|[.:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                && !Regex.IsMatch(line, @"\s[0-9]+$"))) return null;
        if (body.Length == 0) return hint;
        if (hint.Heading == "Cover / title page" && text.Length > 1000) return null;
        if (hint.Heading is "Contents" or "Index")
        {
            var entries = body.Count(line => Regex.IsMatch(line, @"(?:\s|\.{2,})[0-9ivxlcdm]+(?:[–—,-][0-9ivxlcdm]+)*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            if (entries < 2 || entries * 2 < body.Length) return null;
        }
        if (hint.Heading == "References")
        {
            var entries = body.Count(line => Regex.IsMatch(line, @"\b(?:18|19|20)[0-9]{2}\b|\bdoi\b|\bISBN\b|^\[[0-9]+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            if (entries < 2 || entries * 2 < body.Length) return null;
        }
        return hint;
    }

    private static StudyChapter ApplyTitleSuggestion(StudyChapter chapter)
    {
        var hint = SuggestTitle(chapter.Title);
        return hint is null ? chapter : chapter with { SuggestedSkip = true, SuggestedSkipReason = hint.Reason };
    }

    private static string NormalizeSectionTitle(string? title)
    {
        var value = (title ?? "").Trim().ToLowerInvariant();
        value = Regex.Replace(value, @"^(?:(?:chapter|section|part)\s+)?(?:[0-9]{1,4}|[ivxlcdm]{1,8})[\s.():\-–—]+", "", RegexOptions.CultureInvariant);
        return Regex.Replace(value.Replace("&", " and ", StringComparison.Ordinal), @"[^\p{L}\p{N}]+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static SectionSuggestion? SuggestTitle(string? title) => NormalizeSectionTitle(title) switch
    {
        "cover" or "front cover" or "back cover" or "cover page" or "title" or "title page" or "half title" or "half title page"
            or "viršelis" or "titulinis puslapis" => new("Cover / title page", "Cover or title-page material."),
        "contents" or "table of contents" or "brief contents" or "detailed contents" or "contents at a glance"
            or "list of figures" or "list of tables" or "list of illustrations" or "turinys" => new("Contents", "Contents or navigation pages."),
        "acknowledgements" or "acknowledgments" or "acknowledgement" or "acknowledgment" or "dedication"
            or "acknowledgements and dedication" or "acknowledgments and dedication" or "padėka" or "padėkos"
            => new("Acknowledgements", "Acknowledgements or dedication."),
        "index" or "subject index" or "author index" or "name index" or "general index" or "rodyklė" or "dalykinė rodyklė"
            => new("Index", "Index or navigation list."),
        "references" or "bibliography" or "selected references" or "further reading" or "suggested reading" or "recommended reading"
            or "references and further reading" or "references and bibliography" or "literatūra" or "literatūros sąrašas" or "bibliografija"
            => new("References", "Bibliography or reference-only section."),
        "copyright" or "copyright page" or "publication details" or "publishing information" or "imprint"
            or "contributors" or "list of contributors" or "about the authors" or "about the author"
            => new("Publication details", "Publication details or contributor information."),
        "preface" or "foreword" => new("Preface / foreword", "Preface or foreword; include it if useful for your study."),
        _ => null
    };

    private sealed record SectionSuggestion(string Heading, string Reason);

    private static IEnumerable<BookmarkNode> Flatten(IEnumerable<BookmarkNode> roots, CancellationToken cancellationToken)
    {
        var pending = new Stack<BookmarkNode>(roots.Reverse());
        var visited = 0;
        while (pending.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visited > 20_000) yield break;
            yield return node;
            foreach (var child in node.Children.Reverse()) pending.Push(child);
        }
    }

    private (string Path, int EndPage) CreateSlice(string bookId, int start, int end, CancellationToken cancellationToken)
    {
        var directory = BookDirectory(bookId);
        var output = Path.Combine(directory, $"slice-{Guid.NewGuid():N}.pdf");
        try
        {
            using var document = PdfDocument.Open(Path.Combine(directory, "source.pdf"));
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (var stream = new FileStream(output, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                using (var builder = new PdfDocumentBuilder(stream))
                {
                    for (var page = start; page <= end; page++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        builder.AddPage(document, page, new PdfDocumentBuilder.AddPageOptions { KeepAnnotations = false });
                    }
                    // Dispose finalizes the xref/trailer into the supplied file stream; no whole-book byte array.
                }
                var size = new FileInfo(output).Length;
                if (size <= PreferredBatchBytes || (start == end && size <= QuizValidator.MaxPdfBytes)) return (output, end);
                if (start == end) throw new QuizGenerationException($"PDF page {start} alone exceeds Gemini's 50 MB limit. Re-export a smaller PDF to continue.");
                end = start + (end - start) / 2;
            }
        }
        catch { TryDeleteFile(output); throw; }
    }

    private async Task<StudyBook> LoadBookAsync(string id, CancellationToken cancellationToken)
    {
        var path = Path.Combine(BookDirectory(id), "book.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 8_000_000)
            throw new QuizStorageException("That book is unavailable. Import it again if needed.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 8192, true);
        var book = await JsonSerializer.DeserializeAsync<StudyBook>(stream, JsonOptions, cancellationToken)
            ?? throw new QuizStorageException("The saved book index is unreadable.");
        if (book.Id != id || book.PageCount is < 1 or > MaxPageCount || book.Chapters is null || book.Chapters.Count is < 1 or > MaxPageCount
            || book.Chapters.Any(c => !QuizValidator.IsValidId(c.Id) || !QuizValidator.IsValidId(c.QuizId) || c.StartPage < 1 || c.EndPage > book.PageCount || c.StartPage > c.EndPage
                || c.SkippedRanges is null || c.SkippedRanges.Count > MaxPageCount || c.SkippedRanges.Any(r => r.StartPage < c.StartPage || r.EndPage > c.EndPage || r.EndPage < r.StartPage))
            || !File.Exists(Path.Combine(BookDirectory(id), "source.pdf")))
            throw new QuizStorageException("The saved book is incomplete. Import the original PDF again.");
        // Old indexes have neither suggestion field. Reconcile title-based hints without
        // changing their section IDs, ranges, saved banks, or persisted page evidence.
        return book with { Chapters = book.Chapters.Select(ApplyTitleSuggestion).ToList() };
    }

    private async Task SaveBookAsync(StudyBook book, CancellationToken cancellationToken)
    {
        var path = Path.Combine(BookDirectory(book.Id), "book.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            {
                await JsonSerializer.SerializeAsync(stream, book, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { TryDeleteFile(temporary); }
    }

    private string BookDirectory(string id)
    {
        if (!QuizValidator.IsValidId(id)) throw new QuizStorageException("That book identifier is invalid.");
        return Path.Combine(_directory, id);
    }
    private static StudyChapter Reconcile(StudyChapter chapter, QuizDocument? bank) => chapter with
    {
        GeneratedQuestionCount = bank?.Questions.Count ?? 0,
        CompletedBatches = bank?.GenerationBatches.Count ?? 0,
        ProcessedPageCount = FirstUncoveredPage(chapter, (bank?.GenerationBatches ?? []).Concat(chapter.SkippedRanges)) - chapter.StartPage,
        NoStudyMaterial = chapter.NoStudyMaterial && bank is null
    };
    private static StudyBook ReplaceChapter(StudyBook book, StudyChapter chapter) => book with
    { Chapters = book.Chapters.Select(c => c.Id == chapter.Id ? chapter : c).ToList() };
    internal static int FirstUncoveredPage(StudyChapter chapter, IEnumerable<QuizBatchRecord> records)
    {
        var next = chapter.StartPage;
        foreach (var range in records.OrderBy(r => r.StartPage))
        {
            if (range.StartPage > next) break;
            if (range.EndPage >= next) next = Math.Min(chapter.EndPage + 1, range.EndPage + 1);
        }
        return next;
    }
    private static string CleanText(string text, int limit)
    {
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > limit ? clean[..limit] : clean;
    }
    private static void TryDeleteFile(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private static void TryDeleteDirectory(string path) { try { Directory.Delete(path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private sealed class ForwardProgress(Action<GenerationProgress> report) : IProgress<GenerationProgress>
    { public void Report(GenerationProgress value) => report(value); }
}
