using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Goal.Core;
using Goal.UI;

namespace Goal.Checks;

/// <summary>Offline executable regression checks; never calls Google or uses a real API key.</summary>
public static class CoreChecks
{
    private static readonly string FakeKey = "AQ.offline-test-only." + new string('x', 768) + ".not-a-real-credential";
    private const string FileUri = "https://generativelanguage.googleapis.com/v1beta/files/test1";
    private const string UploadUri = "https://generativelanguage.googleapis.com/upload/v1beta/files?upload_id=test-session";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nOffline mock PDF document contents\n%%EOF\n");

    public static async Task RunAsync()
    {
        ValidatorChecks();
        await ApiKeyCompatibilityAsync();
        await ProviderPipelineAsync();
        await ProviderCleanupOnMalformedOutputAsync();
        await ProviderCancellationCleansUpAsync();
        await ProviderQuotaAsync();
        await ProviderTransportBoundariesAsync();
        await StorageAsync();
        AttemptChecks();
        Console.WriteLine("PASS: schema checks; standard and authorization API-key compatibility; complete-PDF multi-pass requests; failure/cancellation cleanup; quota/Retry-After; upload origin and size bounds; atomic storage; answer shuffle/scoring.");
    }

    private static async Task ApiKeyCompatibilityAsync()
    {
        // These are synthetic inputs, never real Google credentials. No network is used.
        foreach (var expected in new[]
        {
            "AIza-offline-test-not-a-real-credential",
            FakeKey,
            "AQ." + new string('x', GeminiApiKey.MaximumLength - 3)
        })
        {
            var calls = 0;
            using var handler = new MockHandler((request, token) =>
            {
                calls++;
                Check.True(request.Headers.GetValues("x-goog-api-key").Single() == expected,
                    "An opaque key reaches the header intact, including dots and all characters of a long key.");
                Check.False(request.RequestUri!.AbsoluteUri.Contains(expected, StringComparison.Ordinal),
                    "Credentials never appear in request URLs.");
                Check.Equal(HttpMethod.Get, request.Method);
                return Task.FromResult(Response(HttpStatusCode.OK, "{\"supportedGenerationMethods\":[\"generateContent\"]}"));
            });
            using var client = new HttpClient(handler);
            using var provider = new GeminiQuizProvider(client);
            await provider.TestConnectionAsync(" \r\n" + expected + "\t ", "gemini-3.5-flash-lite");
            Check.Equal(1, calls);
        }

        foreach (var invalid in new string?[]
        {
            null, "", " \t\r\n", "AQ.synthetic key", "AQ.synthetic\r\nInjected: value",
            "AQ.synthetic\0key", "AQ.synthetic\u200Bkey", "AQ.synthetic\u007Fkey",
            new string('x', GeminiApiKey.MaximumLength + 1)
        })
        {
            var error = Check.Throws<QuizGenerationException>(() => GeminiApiKey.Normalize(invalid));
            Check.False(error.Message.Contains("synthetic", StringComparison.Ordinal), "Invalid input is not echoed in errors.");
        }
    }

    private static void ValidatorChecks()
    {
        QuizValidator.ValidateOptions(new());
        Check.Throws<QuizGenerationException>(() => QuizValidator.ValidateOptions(new() { QuestionCount = 0 }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.ValidateOptions(new() { QuestionCount = 31 }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.ValidateOptions(new() { ValidationPasses = 4 }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.ValidateOptions(new() { Model = "gemini-x/../../secrets" }));
        QuizValidator.Validate(SampleQuiz());
        Check.Throws<QuizGenerationException>(() => QuizValidator.Validate(SampleQuiz() with { Id = "../../outside" }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.Validate(SampleQuiz() with
        {
            Questions = [SampleQuestion() with { CorrectAnswerIndex = 4 }]
        }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.Validate(SampleQuiz() with
        {
            Questions = [SampleQuestion() with { Options = ["Same", " same. ", "Different", "Other"] }]
        }));
        QuizValidator.Validate(SampleQuiz() with
        {
            Questions = [SampleQuestion() with { Options = ["1 mg", "-1 mg", "x+y", "x-y"] }]
        });
        Check.Throws<QuizGenerationException>(() => QuizValidator.Validate(SampleQuiz() with
        {
            Questions = [SampleQuestion() with { SourcePages = [2] }]
        }));
        Check.Throws<QuizGenerationException>(() => QuizValidator.Validate(SampleQuiz() with
        {
            Questions = [SampleQuestion(), SampleQuestion() with { Prompt = "  which answer follows from the source?  " }]
        }));
        var bank = SampleQuiz() with
        {
            DocumentPageCount = 1500,
            Questions = Enumerable.Range(1, 150).Select(i => SampleQuestion() with { Prompt = $"Unique bank question {i}?", SourcePages = [1200] }).ToList()
        };
        QuizValidator.Validate(bank);
    }

    private static async Task ProviderPipelineAsync()
    {
        var generationCount = 0;
        var deletes = 0;
        var uploads = 0;
        var bytesUploaded = 0;
        var pdfUris = new List<string>();
        using var handler = new MockHandler(async (request, token) =>
        {
            Check.Equal(FakeKey, request.Headers.GetValues("x-goog-api-key").Single());
            Check.False(request.RequestUri!.AbsoluteUri.Contains(FakeKey, StringComparison.Ordinal), "No key is placed in a URL.");
            if (request.Method == HttpMethod.Delete)
            {
                deletes++;
                Check.Equal("/v1beta/files/test1", request.RequestUri.AbsolutePath);
                return Response(HttpStatusCode.NoContent);
            }
            if (request.RequestUri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                var command = request.Headers.GetValues("X-Goog-Upload-Command").Single();
                if (command == "start") return UploadStart();
                uploads++;
                Check.Equal("upload, finalize", command);
                Check.Equal("application/pdf", request.Content!.Headers.ContentType!.MediaType);
                var data = await request.Content.ReadAsByteArrayAsync(token);
                bytesUploaded = data.Length;
                Check.True(PdfBytes.SequenceEqual(data), "The complete original PDF is uploaded without truncation.");
                return Uploaded();
            }
            generationCount++;
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = payload.RootElement;
            var config = root.GetProperty("generationConfig");
            Check.Equal("application/json", config.GetProperty("responseMimeType").GetString());
            Check.Equal(JsonValueKind.Object, config.GetProperty("responseJsonSchema").ValueKind);
            var schemaText = config.GetProperty("responseJsonSchema").GetRawText();
            foreach (var bound in new[] { "minItems", "maxItems", "minimum", "maximum" })
                Check.False(schemaText.Contains('"' + bound + '"', StringComparison.Ordinal),
                    "API schemas stay structural to avoid Gemini grammar-state expansion; client validators enforce bounds.");
            Check.False(root.TryGetProperty("tools", out _), "No tools can be invoked from untrusted PDF text.");
            var parts = root.GetProperty("contents")[0].GetProperty("parts");
            pdfUris.Add(parts[0].GetProperty("fileData").GetProperty("fileUri").GetString()!);
            var prompt = parts[1].GetProperty("text").GetString()!;
            if (generationCount > 1) Check.True(prompt.Contains("Previously asked fact", StringComparison.Ordinal), "Prior batch questions are in exclusion context.");
            return Completion(generationCount == 1 ? AnalysisJson() : QuizJson());
        });
        using var client = new HttpClient(handler);
        using var provider = new GeminiQuizProvider(client);
        using var pdf = new NonSeekableStream(new MemoryStream(PdfBytes));
        var progress = new List<GenerationProgress>();
        var quiz = await provider.GenerateAsync(pdf, "../chapter.pdf", FakeKey,
            new() { QuestionCount = 1, ValidationPasses = 3, ExcludedQuestionPrompts = ["Previously asked fact"] },
            new InlineProgress<GenerationProgress>(progress.Add));
        Check.Equal(5, generationCount); // analysis + draft + three independent reviews
        Check.Equal(1, uploads);
        Check.Equal(PdfBytes.Length, bytesUploaded);
        Check.Equal(1, deletes);
        Check.True(pdfUris.All(x => x == FileUri), "Every pass receives the same entire PDF.");
        Check.Equal("chapter.pdf", quiz.SourceFileName);
        Check.Equal(1, quiz.Questions.Count);
        Check.Equal(3, quiz.ValidationPasses);
        Check.True(progress.Any(p => p.Message.Contains("review 3", StringComparison.Ordinal)), "All requested reviews report progress.");
        Check.True(pdf.CanRead, "The provider leaves the caller's PDF stream open.");
    }

    private static async Task ProviderCleanupOnMalformedOutputAsync()
    {
        var stage = 0;
        var deletes = 0;
        using var handler = PipelineHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Delete) { deletes++; return Response(HttpStatusCode.NoContent); }
            await Task.CompletedTask;
            stage++;
            if (stage == 1) return Completion(AnalysisJson());
            // Missing correctAnswerIndex must not silently become zero.
            return Completion("{\"questions\":[{\"prompt\":\"A?\",\"options\":[\"A\",\"B\",\"C\",\"D\"],\"explanation\":\"A\",\"sourcePages\":[1],\"evidence\":\"A\"}],\"warnings\":[]}");
        });
        using var client = new HttpClient(handler);
        using var provider = new GeminiQuizProvider(client);
        using var pdf = new MemoryStream(PdfBytes);
        var error = await Check.ThrowsAsync<QuizGenerationException>(() => provider.GenerateAsync(pdf, "chapter.pdf", FakeKey, new() { QuestionCount = 1 }));
        Check.False(error.Message.Contains(FakeKey, StringComparison.Ordinal), "Error messages contain no key.");
        Check.Equal(1, deletes);
    }

    private static async Task ProviderCancellationCleansUpAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var deletes = 0;
        using var handler = PipelineHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Check.False(token.IsCancellationRequested, "Cleanup has an independent cancellation token.");
                deletes++;
                return Response(HttpStatusCode.NoContent);
            }
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Unreachable");
        });
        using var client = new HttpClient(handler);
        using var provider = new GeminiQuizProvider(client);
        using var pdf = new MemoryStream(PdfBytes);
        await Check.ThrowsAsync<OperationCanceledException>(() => provider.GenerateAsync(pdf, "chapter.pdf", FakeKey, new(), cancellationToken: cancellation.Token));
        Check.Equal(1, deletes);
    }

    private static async Task ProviderQuotaAsync()
    {
        var calls = 0;
        using (var handler = new MockHandler((request, token) =>
        {
            calls++;
            var response = Response(HttpStatusCode.TooManyRequests, "{\"error\":\"do not expose this provider error or credential\"}");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        }))
        using (var client = new HttpClient(handler))
        using (var provider = new GeminiQuizProvider(client))
        {
            var error = await Check.ThrowsAsync<QuizGenerationException>(() => provider.TestConnectionAsync(FakeKey, "gemini-3.5-flash-lite"));
            Check.True(error.IsQuotaExceeded && error.IsTransient, "Quota failure is recognizable by the persistent coordinator.");
            Check.Equal(TimeSpan.Zero, error.RetryAfter);
            Check.Equal(3, calls);
            Check.False(error.Message.Contains("do not expose", StringComparison.Ordinal), "Raw API error content is not displayed.");
        }
        calls = 0;
        using (var handler = new MockHandler((request, token) =>
        {
            calls++;
            var response = Response(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(2));
            return Task.FromResult(response);
        }))
        using (var client = new HttpClient(handler))
        using (var provider = new GeminiQuizProvider(client))
        {
            var error = await Check.ThrowsAsync<QuizGenerationException>(() => provider.TestConnectionAsync(FakeKey, "gemini-3.5-flash-lite"));
            Check.Equal(TimeSpan.FromDays(2), error.RetryAfter);
            Check.Equal(1, calls); // Do not block for days inside the one-batch provider.
        }
    }

    private static async Task ProviderTransportBoundariesAsync()
    {
        var calls = 0;
        using (var handler = new MockHandler((request, token) =>
        {
            calls++;
            return Task.FromResult(UploadStart("https://untrusted.example/upload"));
        }))
        using (var client = new HttpClient(handler))
        using (var provider = new GeminiQuizProvider(client))
        using (var pdf = new MemoryStream(PdfBytes))
        {
            await Check.ThrowsAsync<QuizGenerationException>(() => provider.GenerateAsync(pdf, "a.pdf", FakeKey, new()));
            Check.Equal(1, calls); // Neither PDF nor API key is forwarded to the untrusted upload host.
        }
        calls = 0;
        using (var handler = new MockHandler((request, token) =>
        {
            calls++;
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        }))
        using (var client = new HttpClient(handler))
        using (var provider = new GeminiQuizProvider(client))
        {
            using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("This is not a PDF, even if its extension says so."));
            await Check.ThrowsAsync<QuizGenerationException>(() => provider.GenerateAsync(invalid, "a.pdf", FakeKey, new()));
            using var oversized = new SyntheticNonSeekableStream(QuizValidator.MaxPdfBytes + 1);
            await Check.ThrowsAsync<QuizGenerationException>(() => provider.GenerateAsync(oversized, "a.pdf", FakeKey, new()));
            Check.Equal(QuizValidator.MaxPdfBytes + 1, oversized.BytesRead);
            Check.Equal(0, calls);
        }
        using (var handler = new MockHandler((request, token) => Task.FromResult(Response(HttpStatusCode.OK,
            "{\"name\":\"models/gemini-3.5-flash-lite\",\"supportedGenerationMethods\":[\"generateContent\"]}"))))
        using (var client = new HttpClient(handler))
        using (var provider = new GeminiQuizProvider(client))
        {
            await provider.TestConnectionAsync(FakeKey, "gemini-3.5-flash-lite");
        }
    }

    private static async Task StorageAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "goal-checks-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "quizzes");
        try
        {
            var repository = new JsonQuizRepository(directory);
            var otherInstance = new JsonQuizRepository(directory);
            var document = SampleQuiz();
            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => (i % 2 == 0 ? repository : otherInstance).SaveAsync(document with { Title = "Version " + i })));
            var stored = await repository.ListAsync();
            Check.Equal(1, stored.Count);
            Check.Equal(document.Id, stored[0].Id);
            Check.False(Directory.EnumerateFiles(directory).Any(x => x.EndsWith(".tmp", StringComparison.Ordinal)), "Atomic saves leave no temporary files.");
            var corruptId = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(Path.Combine(directory, corruptId + ".json"), "{broken json");
            stored = await repository.ListAsync();
            Check.Equal(1, stored.Count);
            Check.Equal(1, repository.SkippedFileCount);
            Check.True(File.Exists(Path.Combine(directory, corruptId + ".json")), "Corrupt files remain recoverable.");
            var missingIndexId = Guid.NewGuid().ToString("N");
            var missingIndexJson = JsonSerializer.Serialize(document with { Id = missingIndexId }, JsonOptions)
                .Replace("\"correctAnswerIndex\":1,", "", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(directory, missingIndexId + ".json"), missingIndexJson);
            stored = await repository.ListAsync();
            Check.Equal(1, stored.Count);
            Check.Equal(2, repository.SkippedFileCount);
            await Check.ThrowsAsync<QuizStorageException>(() => repository.DeleteAsync("../outside"));
            await Check.ThrowsAsync<QuizGenerationException>(() => repository.SaveAsync(document with { Id = "../outside" }));

            var settingsPath = Path.Combine(root, "settings.json");
            var settings = new JsonSettingsStore(settingsPath);
            await settings.SaveAsync(new() { QuestionCount = 20, ExcludedQuestionPrompts = ["Runtime-only private source excerpt"] });
            var settingsJson = await File.ReadAllTextAsync(settingsPath);
            Check.False(settingsJson.Contains("private source excerpt", StringComparison.Ordinal), "Runtime exclusion context is not saved in preferences.");
            Check.Equal(20, (await settings.LoadAsync()).QuestionCount);
            await File.WriteAllTextAsync(settingsPath, "{damaged");
            Check.Equal(10, (await settings.LoadAsync()).QuestionCount);
            Check.True(settings.RecoveredInvalidSettings, "Corrupt preferences recover to usable defaults.");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Check.ThrowsAsync<OperationCanceledException>(() => repository.SaveAsync(document, canceled.Token));
            Check.Equal(1, (await repository.ListAsync()).Count);
            await repository.DeleteAsync(document.Id);
            Check.Equal(0, (await repository.ListAsync()).Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static void AttemptChecks()
    {
        var original = SampleQuiz() with
        {
            Questions = Enumerable.Range(0, 4).Select(i => SampleQuestion() with { Prompt = $"Question {i}?", CorrectAnswerIndex = i }).ToList()
        };
        var before = JsonSerializer.Serialize(original, JsonOptions);
        for (var seed = 0; seed < 100; seed++)
        {
            var attempt = new QuizAttempt(original, new Random(seed));
            Check.Equal(0, attempt.AnsweredCount);
            Check.Equal(0, attempt.CorrectCount);
            for (var i = 0; i < attempt.Count; i++)
            {
                var shown = attempt.Questions[i];
                Check.Equal(original.Questions[i].Options[original.Questions[i].CorrectAnswerIndex], shown.Options[shown.CorrectAnswerIndex]);
                attempt.SelectAnswer(i, shown.CorrectAnswerIndex);
            }
            Check.Equal(4, attempt.AnsweredCount);
            Check.Equal(4, attempt.CorrectCount);
            Check.Equal(0, attempt.UnansweredCount);
            attempt.SelectAnswer(0, (attempt.Questions[0].CorrectAnswerIndex + 1) % 4);
            Check.Equal(3, attempt.CorrectCount);
            attempt.Finish();
            Check.Throws<InvalidOperationException>(() => attempt.SelectAnswer(0, 0));
        }
        Check.Equal(before, JsonSerializer.Serialize(original, JsonOptions));
    }

    public static QuizQuestion SampleQuestion() => new()
    {
        Prompt = "Which answer follows from the source?",
        Options = ["Answer A", "Answer B", "Answer C", "Answer D"],
        CorrectAnswerIndex = 1,
        Explanation = "The source explicitly identifies answer B.",
        Evidence = "Answer B is the stated result.",
        SourcePages = [1]
    };

    public static QuizDocument SampleQuiz() => new()
    {
        Title = "Source study",
        SourceFileName = "source.pdf",
        Language = "English",
        Model = "gemini-3.5-flash-lite",
        DocumentPageCount = 1,
        ValidationPasses = 1,
        Questions = [SampleQuestion()]
    };

    private static string AnalysisJson() => JsonSerializer.Serialize(new
    {
        readable = true,
        title = "Source study",
        language = "English",
        pageCount = 1,
        topics = new[] { new { name = "Main topic", summary = "Study information from the complete source.", sourcePages = new[] { 1 } } },
        warnings = Array.Empty<string>()
    });

    private static string QuizJson() => JsonSerializer.Serialize(new { questions = new[] { SampleQuestion() }, warnings = Array.Empty<string>() }, JsonOptions);

    private static HttpResponseMessage Completion(string json) => Response(HttpStatusCode.OK, JsonSerializer.Serialize(new
    {
        candidates = new[] { new { finishReason = "STOP", content = new { parts = new[] { new { text = json } } } } }
    }));

    private static HttpResponseMessage UploadStart(string address = UploadUri)
    {
        var response = Response(HttpStatusCode.OK, "{}");
        response.Headers.Add("X-Goog-Upload-URL", address);
        return response;
    }

    private static HttpResponseMessage Uploaded() => Response(HttpStatusCode.OK,
        JsonSerializer.Serialize(new { file = new { name = "files/test1", uri = FileUri, state = "ACTIVE" } }));

    private static MockHandler PipelineHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> generation) => new((request, token) =>
    {
        if (request.RequestUri!.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            return Task.FromResult(request.Headers.GetValues("X-Goog-Upload-Command").Single() == "start" ? UploadStart() : Uploaded());
        return generation(request, token);
    });

    private static HttpResponseMessage Response(HttpStatusCode status, string body = "") => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class SyntheticNonSeekableStream(long size) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, size - BytesRead);
            Array.Clear(buffer, offset, read);
            if (BytesRead == 0 && read >= 8) Encoding.ASCII.GetBytes("%PDF-1.7").CopyTo(buffer, offset);
            BytesRead += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = (int)Math.Min(buffer.Length, size - BytesRead);
            buffer.Span[..read].Clear();
            if (BytesRead == 0 && read >= 8) Encoding.ASCII.GetBytes("%PDF-1.7").CopyTo(buffer.Span);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public static class Check
{
    public static void True(bool condition, string message = "Expected true.")
    {
        if (!condition) throw new InvalidOperationException("CHECK FAILED: " + message);
    }

    public static void False(bool condition, string message = "Expected false.") => True(!condition, message);

    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"CHECK FAILED: Expected {expected}; received {actual}.");
    }

    public static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"CHECK FAILED: Expected {typeof(T).Name}.");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"CHECK FAILED: Expected {typeof(T).Name}.");
    }
}
