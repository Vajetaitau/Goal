namespace Goal.Core;

/// <summary>A locally retained source PDF and its resumable chapter plan. No API credentials are stored here.</summary>
public sealed record StudyBook
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = "";
    public string SourceFileName { get; init; } = "";
    public DateTimeOffset ImportedAt { get; init; } = DateTimeOffset.UtcNow;
    public int PageCount { get; init; }
    public long FileSizeBytes { get; init; }
    public string ChapterDetection { get; init; } = "Page sections";
    public string LastMessage { get; init; } = "Ready to study";
    public List<StudyChapter> Chapters { get; init; } = [];
    public int GeneratedQuestionCount => Chapters.Sum(chapter => chapter.GeneratedQuestionCount);
}

public sealed record StudyChapter
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = "";
    public int StartPage { get; init; }
    public int EndPage { get; init; }
    public string QuizId { get; init; } = Guid.NewGuid().ToString("N");
    public int TargetQuestionCount { get; init; } = 40;
    public int GeneratedQuestionCount { get; init; }
    public int CompletedBatches { get; init; }
    public int ProcessedPageCount { get; init; }
    public List<QuizBatchRecord> SkippedRanges { get; init; } = [];
    public bool NoStudyMaterial { get; init; }
    /// <summary>A default-selection suggestion only. The user can still include this entire section.</summary>
    public bool SuggestedSkip { get; init; }
    public string? SuggestedSkipReason { get; init; }
    public string LastMessage { get; init; } = "Not started";
    public int PageCount => EndPage - StartPage + 1;
    public bool IsComplete => (GeneratedQuestionCount >= TargetQuestionCount || NoStudyMaterial) && ProcessedPageCount >= PageCount;
}
