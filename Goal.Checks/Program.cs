using Goal.Checks;

await CoreChecks.RunAsync();
await GeminiErrorChecks.RunAsync();
await BookChecks.RunAsync();
await SchedulerChecks.RunAsync();
Console.WriteLine("All core, transport, storage, book, scheduler, and quiz-attempt checks passed.");
