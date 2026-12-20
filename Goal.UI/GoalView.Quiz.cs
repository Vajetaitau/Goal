using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Goal.Core;

namespace Goal.UI;

public sealed partial class GoalView
{
    private async Task RefreshSavedAsync()
    {
        _savedQuizzes = await AppServices.QuizRepository.ListAsync(_lifetime.Token);
        if (_disposed) return;
        _savedPage = Math.Clamp(_savedPage, 0, Math.Max(0, (_savedQuizzes.Count - 1) / 12));
        if (_currentPage == "Quizzes") RenderSaved();
    }

    private void RenderSaved()
    {
        _savedContent.Children.Clear();
        _savedContent.Children.Add(Eyebrow("READY WHEN YOU ARE"));
        _savedContent.Children.Add(Text("Your question banks", 30, Ink, FontWeight.Bold));
        _savedContent.Children.Add(Text("Saved questions work offline. Every practice attempt shuffles the answers; your original question bank stays intact.", 16, Muted));
        _savedContent.Children.Add(Button("Refresh saved questions", RefreshSavedAsync));
        if (AppServices.QuizRepository is JsonQuizRepository { SkippedFileCount: > 0 } repository)
            _savedContent.Children.Add(Card(Text($"{repository.SkippedFileCount} unreadable saved file(s) were skipped. Other quizzes are ready to use.", 14, Warning), PaleWarning));
        if (_savedQuizzes.Count == 0)
        {
            var empty = Stack(12);
            empty.Children.Add(Text("Your first study session starts here", 22, Ink, FontWeight.SemiBold));
            empty.Children.Add(Text("Import a PDF in Books, choose its chapters, and generate questions. Each completed batch appears here automatically.", 15, Muted));
            empty.Children.Add(Button("Go to Books", () => { Navigate("Books"); return Task.CompletedTask; }, primary: true));
            _savedContent.Children.Add(Card(empty));
            return;
        }
        _savedContent.Children.Add(Text($"{_savedQuizzes.Count} saved question bank{(_savedQuizzes.Count == 1 ? "" : "s")}", 13, Muted));
        foreach (var quiz in _savedQuizzes.Skip(_savedPage * 12).Take(12))
        {
            var panel = Stack(10);
            panel.Children.Add(Text(quiz.Title, 20, Ink, FontWeight.SemiBold));
            panel.Children.Add(Text($"{quiz.Questions.Count:N0} questions · {quiz.Difficulty} · {quiz.Language}", 13, Teal));
            panel.Children.Add(Text(quiz.SourceFileName, 13, Muted));
            panel.Children.Add(Text(quiz.CreatedAt.ToLocalTime().ToString("d MMM yyyy"), 12, Muted));
            panel.Children.Add(Button(quiz.Questions.Count > 20 ? "Practice 20 questions" : "Start quiz", () => { StartQuiz(PracticeSample(quiz, 20)); return Task.CompletedTask; }, primary: true));
            if (quiz.Questions.Count > 20)
                panel.Children.Add(Button("Practice the full bank", () => { StartQuiz(quiz); return Task.CompletedTask; }));
            if (!IsBookQuiz(quiz.Id))
            {
                if (_deleteQuizId == quiz.Id)
                {
                    panel.Children.Add(Text("Remove this saved quiz from your device?", 14, Error));
                    panel.Children.Add(Button("Confirm delete", async () =>
                    {
                        await AppServices.QuizRepository.DeleteAsync(quiz.Id, _lifetime.Token);
                        _deleteQuizId = null;
                        await RefreshSavedAsync();
                        ShowNotice("Saved quiz deleted.");
                    }));
                    panel.Children.Add(Button("Keep quiz", () => { _deleteQuizId = null; RenderSaved(); return Task.CompletedTask; }));
                }
                else
                    panel.Children.Add(Button("Delete quiz", () => { _deleteQuizId = quiz.Id; RenderSaved(); return Task.CompletedTask; }));
            }
            _savedContent.Children.Add(Card(panel));
        }
        if (_savedQuizzes.Count > 12)
        {
            _savedContent.Children.Add(Text($"Page {_savedPage + 1} of {(_savedQuizzes.Count + 11) / 12}", 13, Muted));
            if (_savedPage > 0)
                _savedContent.Children.Add(Button("Previous banks", () => { _savedPage--; RenderSaved(); _savedView.Offset = default; return Task.CompletedTask; }));
            if ((_savedPage + 1) * 12 < _savedQuizzes.Count)
                _savedContent.Children.Add(Button("More banks", () => { _savedPage++; RenderSaved(); _savedView.Offset = default; return Task.CompletedTask; }));
        }
    }

    private static QuizDocument PracticeSample(QuizDocument document, int maximum)
    {
        if (document.Questions.Count <= maximum) return document;
        var questions = document.Questions.ToArray();
        for (var index = questions.Length - 1; index > 0; index--)
        {
            var other = Random.Shared.Next(index + 1);
            (questions[index], questions[other]) = (questions[other], questions[index]);
        }
        return document with { Questions = questions.Take(maximum).ToList() };
    }

    private void StartQuiz(QuizDocument document, bool replaceAttempt = false)
    {
        if (!replaceAttempt && _attempt is { IsFinished: false, AnsweredCount: > 0 })
        {
            var confirm = Stack(18);
            confirm.Children.Add(Text("Start a new attempt?", 28, Ink, FontWeight.Bold));
            confirm.Children.Add(Text("Your current answers will be replaced. All saved question banks remain available.", 16, Muted));
            confirm.Children.Add(Button("Start new attempt", () => { StartQuiz(document, true); return Task.CompletedTask; }, primary: true));
            confirm.Children.Add(Button("Return to my current quiz", () => { ShowAttempt(); return Task.CompletedTask; }));
            _page.Content = Scroll(confirm);
            _currentPage = "Quiz";
            return;
        }
        _attempt = new QuizAttempt(document);
        _questionIndex = 0;
        _reviewing = false;
        _confirmFinish = false;
        _notice.IsVisible = false;
        UpdateEnabledState();
        ShowAttempt();
    }

    private void ShowAttempt()
    {
        if (_attempt is null) return;
        _currentPage = "Quiz";
        foreach (var button in _navigation.Values) button.Background = Brushes.Transparent;
        if (_attempt.IsFinished && !_reviewing) RenderResults();
        else if (_attempt.IsFinished) RenderReview();
        else RenderQuestion();
    }

    private void RenderQuestion()
    {
        var attempt = _attempt!;
        var question = attempt.Questions[_questionIndex];
        var panel = Stack(17);
        panel.Children.Add(Eyebrow("A MOMENT TO FOCUS"));
        panel.Children.Add(Text(attempt.Source.Title, 19, Ink, FontWeight.SemiBold));
        var count = Text($"Question {_questionIndex + 1:N0} of {attempt.Count:N0} · {attempt.AnsweredCount:N0} answered", 13, Muted);
        panel.Children.Add(count);
        panel.Children.Add(new ProgressBar { Minimum = 0, Maximum = attempt.Count, Value = _questionIndex + 1, Height = 5, Foreground = Teal });
        var content = Stack(15);
        content.Children.Add(Text(question.Prompt, 22, Ink, FontWeight.SemiBold));
        content.Children.Add(Text("Choose one answer.", 13, Muted));
        var optionCards = new List<Border>();
        for (var optionIndex = 0; optionIndex < question.Options.Count; optionIndex++)
        {
            var choiceIndex = optionIndex;
            var radio = new RadioButton
            {
                GroupName = "question-" + _questionIndex,
                Content = Text(question.Options[optionIndex], 16),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                MinHeight = 48,
                Padding = new Thickness(6),
                IsChecked = attempt.GetAnswer(_questionIndex) == optionIndex
            };
            AutomationProperties.SetName(radio, $"Answer {optionIndex + 1}: {question.Options[optionIndex]}");
            var optionCard = new Border
            {
                Background = radio.IsChecked == true ? PaleTeal : Brushes.White,
                BorderBrush = radio.IsChecked == true ? Teal : Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 7),
                Child = radio
            };
            optionCards.Add(optionCard);
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked != true || attempt.IsFinished) return;
                attempt.SelectAnswer(_questionIndex, choiceIndex);
                count.Text = $"Question {_questionIndex + 1:N0} of {attempt.Count:N0} · {attempt.AnsweredCount:N0} answered";
                for (var i = 0; i < optionCards.Count; i++)
                {
                    optionCards[i].Background = i == choiceIndex ? PaleTeal : Brushes.White;
                    optionCards[i].BorderBrush = i == choiceIndex ? Teal : Line;
                }
                _confirmFinish = false;
            };
            content.Children.Add(optionCard);
        }
        panel.Children.Add(Card(content));
        var navigation = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        var back = Button("Back", () => { _questionIndex--; _confirmFinish = false; RenderQuestion(); return Task.CompletedTask; });
        back.IsEnabled = _questionIndex > 0;
        navigation.Children.Add(back);
        var next = Button(_questionIndex == attempt.Count - 1 ? "Finish quiz" : "Next question", () =>
        {
            if (_questionIndex == attempt.Count - 1) FinishAttempt();
            else { _questionIndex++; _confirmFinish = false; RenderQuestion(); }
            return Task.CompletedTask;
        }, primary: true);
        Grid.SetColumn(next, 1);
        navigation.Children.Add(next);
        panel.Children.Add(navigation);
        if (_confirmFinish)
        {
            var warning = Stack(10);
            warning.Children.Add(Text($"{attempt.UnansweredCount:N0} question{(attempt.UnansweredCount == 1 ? " is" : "s are")} unanswered. Unanswered questions count as incorrect in your score.", 14, Warning));
            warning.Children.Add(Button("Finish with unanswered questions", () => { CompleteAttempt(); return Task.CompletedTask; }));
            warning.Children.Add(Button("Keep answering", () => { _confirmFinish = false; RenderQuestion(); return Task.CompletedTask; }));
            panel.Children.Add(Card(warning, PaleWarning));
        }
        else if (_questionIndex != attempt.Count - 1)
            panel.Children.Add(Button("Finish this attempt", () => { FinishAttempt(); return Task.CompletedTask; }));
        panel.Children.Add(Text("Answers and explanations appear after you finish. You can move between questions or visit Books without losing this attempt while the app stays open.", 13, Muted));
        _page.Content = Scroll(panel);
    }

    private void FinishAttempt()
    {
        if (_attempt!.UnansweredCount > 0) { _confirmFinish = true; RenderQuestion(); }
        else CompleteAttempt();
    }

    private void CompleteAttempt()
    {
        _attempt!.Finish();
        _reviewing = false;
        _confirmFinish = false;
        RenderResults();
    }

    private void RenderResults()
    {
        var attempt = _attempt!;
        var panel = Stack(18);
        panel.Children.Add(Eyebrow("ONE STEP FURTHER"));
        panel.Children.Add(Text("You made time to learn", 30, Ink, FontWeight.Bold));
        panel.Children.Add(Text(attempt.Source.Title, 16, Muted));
        var score = Stack(9);
        score.Children.Add(Text($"{attempt.CorrectCount:N0} / {attempt.Count:N0}", 52, Teal, FontWeight.Bold));
        score.Children.Add(Text($"{Math.Round(attempt.CorrectCount * 100.0 / attempt.Count):0}% correct", 20, Ink, FontWeight.SemiBold));
        score.Children.Add(Text($"{attempt.AnsweredCount:N0} answered · {attempt.UnansweredCount:N0} unanswered", 14, Muted));
        panel.Children.Add(Card(score, PaleTeal));
        panel.Children.Add(Button("Review answers & sources", () => { _questionIndex = 0; _reviewing = true; RenderReview(); return Task.CompletedTask; }, primary: true));
        panel.Children.Add(Button("Retake with shuffled answers", () => { StartQuiz(attempt.Source, true); return Task.CompletedTask; }));
        panel.Children.Add(Button("Back to Books", () => { Navigate("Books"); return Task.CompletedTask; }));
        if (attempt.Source.Warnings.Count > 0)
        {
            var notes = Stack(7);
            notes.Children.Add(Text("Notes from the AI review", 17, Warning, FontWeight.SemiBold));
            foreach (var warning in attempt.Source.Warnings.Take(6)) notes.Children.Add(Text(warning, 14, Warning));
            panel.Children.Add(Card(notes, PaleWarning));
        }
        panel.Children.Add(Text("The score follows the AI-generated answer key. Check any uncertain answer against the cited PDF pages. These quizzes support study and are not clinical guidance.", 13, Muted));
        _page.Content = Scroll(panel);
    }

    private void RenderReview()
    {
        var attempt = _attempt!;
        var question = attempt.Questions[_questionIndex];
        var selected = attempt.GetAnswer(_questionIndex);
        var correct = selected == question.CorrectAnswerIndex;
        var panel = Stack(17);
        panel.Children.Add(Eyebrow("UNDERSTAND THE WHY"));
        panel.Children.Add(Text($"Review {_questionIndex + 1:N0} of {attempt.Count:N0}", 24, Ink, FontWeight.Bold));
        panel.Children.Add(Text(selected < 0 ? "Unanswered" : correct ? "Correct" : "A chance to learn", 15, correct ? Teal : Warning, FontWeight.SemiBold));
        panel.Children.Add(Text(question.Prompt, 21, Ink, FontWeight.SemiBold));
        for (var i = 0; i < question.Options.Count; i++)
        {
            var option = Stack(4);
            if (i == question.CorrectAnswerIndex) option.Children.Add(Text("CORRECT ANSWER" + (i == selected ? " · YOUR CHOICE" : ""), 11, Teal, FontWeight.Bold));
            else if (i == selected) option.Children.Add(Text("YOUR ANSWER", 11, Error, FontWeight.Bold));
            option.Children.Add(Text(question.Options[i], 16));
            panel.Children.Add(Card(option, i == question.CorrectAnswerIndex ? PaleTeal : i == selected ? PaleError : null));
        }
        var explanation = Stack(10);
        explanation.Children.Add(Text("Why this answer?", 19, Ink, FontWeight.SemiBold));
        explanation.Children.Add(Text(question.Explanation, 16));
        explanation.Children.Add(Text("PDF page" + (question.SourcePages.Count == 1 ? " " : "s ") + string.Join(", ", question.SourcePages), 13, Teal, FontWeight.SemiBold));
        explanation.Children.Add(Text("Evidence in the source", 14, Ink, FontWeight.SemiBold));
        explanation.Children.Add(Text(question.Evidence, 14, Muted));
        explanation.Children.Add(Text("Page numbers refer to the PDF’s page order. AI citations can be imperfect; verify them in your original PDF.", 12, Muted));
        panel.Children.Add(Card(explanation));
        var navigation = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10 };
        var back = Button("Previous", () => { _questionIndex--; RenderReview(); return Task.CompletedTask; });
        back.IsEnabled = _questionIndex > 0;
        navigation.Children.Add(back);
        var next = Button(_questionIndex == attempt.Count - 1 ? "See score" : "Next answer", () =>
        {
            if (_questionIndex == attempt.Count - 1) { _reviewing = false; RenderResults(); }
            else { _questionIndex++; RenderReview(); }
            return Task.CompletedTask;
        }, primary: true);
        Grid.SetColumn(next, 1);
        navigation.Children.Add(next);
        panel.Children.Add(navigation);
        panel.Children.Add(Button("Back to score", () => { _reviewing = false; RenderResults(); return Task.CompletedTask; }));
        _page.Content = Scroll(panel);
    }
}
