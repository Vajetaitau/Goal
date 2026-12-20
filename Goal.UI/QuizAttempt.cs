using Goal.Core;

namespace Goal.UI;

/// <summary>A private answer sheet and shuffled copy; saved question banks are never changed.</summary>
public sealed class QuizAttempt
{
    private readonly int[] _answers;
    private readonly IReadOnlyList<QuizQuestion> _questions;

    public QuizAttempt(QuizDocument document, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Questions.Count == 0) throw new ArgumentException("The quiz has no questions.", nameof(document));
        Source = document;
        random ??= Random.Shared;
        var shuffled = new List<QuizQuestion>(document.Questions.Count);
        foreach (var question in document.Questions)
        {
            if (question.Options.Count != 4 || question.CorrectAnswerIndex is < 0 or > 3)
                throw new ArgumentException("The quiz contains an invalid question.", nameof(document));
            var order = Enumerable.Range(0, 4).ToArray();
            for (var i = order.Length - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            shuffled.Add(question with
            {
                Options = order.Select(index => question.Options[index]).ToList(),
                CorrectAnswerIndex = Array.IndexOf(order, question.CorrectAnswerIndex),
                SourcePages = question.SourcePages.ToList()
            });
        }
        _questions = shuffled.AsReadOnly();
        _answers = Enumerable.Repeat(-1, shuffled.Count).ToArray();
    }

    public QuizDocument Source { get; }
    public IReadOnlyList<QuizQuestion> Questions => _questions;
    public int Count => _questions.Count;
    public int AnsweredCount => _answers.Count(answer => answer >= 0);
    public int UnansweredCount => Count - AnsweredCount;
    public int CorrectCount => Enumerable.Range(0, Count).Count(i => _answers[i] == _questions[i].CorrectAnswerIndex);
    public bool IsFinished { get; private set; }
    public int GetAnswer(int questionIndex) => _answers[questionIndex];

    public void SelectAnswer(int questionIndex, int optionIndex)
    {
        if (IsFinished) throw new InvalidOperationException("This attempt is complete.");
        if (questionIndex < 0 || questionIndex >= Count) throw new ArgumentOutOfRangeException(nameof(questionIndex));
        if (optionIndex is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(optionIndex));
        _answers[questionIndex] = optionIndex;
    }

    public void Finish() => IsFinished = true;
}
