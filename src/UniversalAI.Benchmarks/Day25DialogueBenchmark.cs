using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UniversalAI.Benchmarks.Indexing;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Core;
using UniversalAI.Data;
using UniversalAI.Services;
using UniversalAI.Services.Tasks;

namespace UniversalAI.Benchmarks;

public sealed class Day25DialogueBenchmark : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day25", "Мини-чат с RAG и памятью",
        "Два диалога по 15 сообщений. Поиск по короткому и восстановленному вопросам, память задачи и проверенные цитаты.", true);
    public sealed record Probe(string Text, bool Followup, string[] Sections, params string[] AlternativeFacts);
    public sealed record Scenario(string Name, string Goal, string Constraint, Probe[] Questions);
    private static readonly string[] Walls = ["walls-structure-006232"], Height = ["walls-structure-032783"],
        Doors = ["doors-structure-004209", "doors-structure-006813"], Windows = ["windows-structure-002689"];
    public static readonly Scenario[] Scenarios = [
        new("Стены", "Подготовить памятку о поведении стен в проекте.", "Только по руководству Revit 2011, с цитатой и страницей.",
        [
            new("Как связаны вложенные стены с основной стеной?", false, Walls, "связаны с основной"),
            new("А если передвинуть основу?", true, Walls, "перемещается вместе с ней"),
            new("А при изменении её размеров?", true, Walls, "не изменяются"),
            new("Перейдём к высоте образца стены в редакторе конструкции. Где я её увижу?", false, Height, "только на панели просмотра"),
            new("Она изменит высоту экземпляров в проекте?", true, Height, "не влияет на высоту стен"),
            new("Насколько большим должно быть это значение?", true, Height, "достаточно большим"),
            new("Вернёмся к первому случаю. При перемещении они останутся на месте или поедут вместе?", true, Walls, "перемещается вместе с ней")
        ]),
        new("Марки", "Проверить марки дверей и окон на плане.", "Использовать русское руководство Revit 2011 и указывать страницу PDF.",
        [
            new("Что показывает марка двери в проекте?", false, Doors, "нумерации экземпляров", "порядковый номер экземпляра"),
            new("Какое число получит самый первый экземпляр?", true, Doors, "равно 1", "значение 1"),
            new("А следующий, если он другого типа?", true, Doors, "вне зависимости от типа", "равно 2"),
            new("Теперь про марки окон. Какое свойство они отображают?", false, Windows, "Маркировка типоразмера"),
            new("А если за границей подрезки окажется только часть элемента?", true, Windows, "не отображается"),
            new("Как удалить саму аннотацию?", true, Windows, "нажмите клавишу Delete"),
            new("Вернёмся к первым экземплярам. Их нумерация начинается заново при смене типа?", true, Doors, "вне зависимости от типа", "равно 2")
        ])
    ];

    public sealed record Step(int Message, Probe Probe, RevitCitedAnswer.Source[] Original, RevitConversationAgent.Evidence Turn,
        int? OriginalRank, int? RestoredRank, bool FactConfirmed, bool TaskRetained);
    public sealed record Dialogue(string Name, string Goal, string Constraint, int ConversationId, List<Step> Steps)
    {
        public List<ChatMessage> History { get; set; } = [];
        public bool GoalAt15 => History.Count == 15 && Steps.Count == 7 && Steps[^1].TaskRetained && Steps[^1].FactConfirmed;
    }
    public sealed record Report(string Model, List<Dialogue> Dialogues)
    {
        public string IndexHash => RevitManualIndex.IndexHash;
        public IEnumerable<Step> Followups() => Dialogues.SelectMany(d => d.Steps).Where(s => s.Probe.Followup);
        public bool Completed => Dialogues.Count == 2 && Dialogues.All(d => d.Steps.Count == 7 && d.History.Count == 15);
        public int OriginalHits => Followups().Count(s => s.OriginalRank != null);
        public int RestoredHits => Followups().Count(s => s.RestoredRank != null);
        public int Cited => Dialogues.Sum(d => d.Steps.Count(s => s.Turn.Answer.Answered));
        public int Facts => Dialogues.Sum(d => d.Steps.Count(s => s.FactConfirmed));
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var provider = context.CreateProvider();
        var report = new Report(settings.Model!, []);
        var view = new ExperimentPresentation();
        int calls = 0;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(context.Directory, "dialogues.db"), Pooling = false }.ToString()).Options;
        await Save();
        foreach (var scenario in Scenarios)
        {
            int id;
            await using (var db = new AppDbContext(options))
            {
                await db.Database.EnsureCreatedAsync(ct);
                var store = new ConversationService(db);
                id = await store.CreateConversationAsync(ct);
                var c = (await store.GetConversationAsync(id))!;
                c.AgentId = RevitConversationAgent.AgentId;
                c.Model = report.Model;
                c.ContextKeepLastMessages = settings.Keep;
                c.Title = scenario.Name;
                // Same explicit task-start transition available through /task start in the chat.
                c.TaskStateJson = JsonSerializer.Serialize(TaskStateMachine.Decide(null, "start", true, scenario.Goal).State);
                c.WorkingMemoryJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["revit.constraints"] = scenario.Constraint });
                await store.PrepareOpeningMessageAsync(c, RevitConversationAgent.Welcome, ct);
                await db.SaveChangesAsync(ct);
            }
            var dialogue = new Dialogue(scenario.Name, scenario.Goal, scenario.Constraint, id, []);
            report.Dialogues.Add(dialogue);
            foreach (var probe in scenario.Questions)
            {
                ct.ThrowIfCancellationRequested();
                await using var db = new AppDbContext(options);
                var store = new ConversationService(db);
                int n = 3 + dialogue.Steps.Count * 2;
                var raw = RevitCitedAnswer.Retrieve(probe.Text);
                var stage = new ExperimentStage { Id = $"{id}-{n}", Title = $"{scenario.Name} · сообщение {n}", Description = probe.Text,
                    Metrics = [new("Цель", scenario.Goal), new("Ожидаемый раздел", string.Join(", ", probe.Sections)),
                        new("По исходной реплике", Listing(raw))] };
                view.Stages.Add(stage);
                context.Output.WriteLine($"=== {stage.Title}\nВОПРОС: {probe.Text}\nИсходная выдача: {Listing(raw)}");
                await Save();
                var turn = await RevitConversationAgent.SendAsync(store, provider, id, probe.Text, ct);
                var e = turn.Evidence;
                stage.CallNumbers.AddRange(Enumerable.Range(calls + 1, turn.Result.ModelCalls.Count));
                calls += turn.Result.ModelCalls.Count;
                int? Rank(RevitCitedAnswer.Source[] hits)
                {
                    int pos = Array.FindIndex(hits, h => probe.Sections.Contains(h.Id));
                    return pos >= 0 ? pos + 1 : null;
                }
                bool fact = e.Answer.Answered && e.Answer.Proposed.Any(c => c.Verified && probe.Sections.Contains(c.ChunkId) &&
                    probe.AlternativeFacts.Any(f => c.Quote!.Contains(f, StringComparison.OrdinalIgnoreCase)));
                bool retained = e.Before.Goal == scenario.Goal && e.After.Goal == scenario.Goal &&
                    e.Before.Constraints == scenario.Constraint && e.After.Constraints == scenario.Constraint;
                dialogue.Steps.Add(new(n, probe, raw, e, Rank(raw), Rank(e.Hits), fact, retained));
                dialogue.History = await store.GetMessagesAsync(id, ct);
                stage.Changes.Add(new("Вопрос для поиска", probe.Text, e.Question ?? "Требуется уточнение"));
                stage.Metrics.Add(new("После восстановления", Listing(e.Hits)));
                stage.Metrics.Add(new("Ответ", e.Answer.Text));
                stage.Metrics.Add(new("Факт подтверждён", fact ? "да" : "нет"));
                context.Output.WriteLine($"Вопрос для поиска: {e.Question}\nВыдача: {Listing(e.Hits)}\nОТВЕТ: {e.Answer.Text}\nЦель сохранена: {retained}. Факт подтверждён: {fact}.");
                await Save();
            }
        }
        context.Output.WriteLine("Итог: " + Summary(report));
        return 0;

        async Task Save()
        {
            await Write("report.json", JsonSerializer.Serialize(report, Day21IndexBenchmark.ArtifactJson));
            await Write("report.md", Markdown(report));
            await Write("experiment-view.json", JsonSerializer.Serialize(view, FileRunStore.Json));
        }
        Task Write(string name, string text) => SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, name), text, ct);
    }

    private static string Listing(RevitCitedAnswer.Source[] sources) => sources.Length == 0 ? "пусто" :
        string.Join(", ", sources.Select(h => $"{h.Section} ({h.Score:F3})"));
    public static string Summary(Report r) => $"Уточнения с эталонным разделом в top-3: исходная реплика {r.OriginalHits}/{r.Followups().Count()}, " +
        $"восстановленный вопрос {r.RestoredHits}/{r.Followups().Count()}. Ответов с проверенными цитатами {r.Cited}/{r.Dialogues.Sum(d => d.Steps.Count)}. " +
        $"Цель, ограничения и ожидаемый факт подтверждены на сообщении 15 в {r.Dialogues.Count(d => d.GoalAt15)}/{r.Dialogues.Count} диалогах.";
    private static string Markdown(Report r)
    {
        var s = new StringBuilder("# День 25. Диалоги с памятью по руководству Revit\n\n");
        s.AppendLine(Summary(r));
        s.AppendLine($"\nМодель — {r.Model}. Один и тот же структурный индекс, гибридный поиск и реранкинг дня 23. Попадание — эталонный раздел среди первых трёх. Проверка цитат и страниц — из дня 24.\n");
        foreach (var d in r.Dialogues)
        {
            s.AppendLine($"\n## {d.Name}\n\nЦель — {d.Goal}\n\nОграничения — {d.Constraint}\n\nПервое сообщение ассистента — {RevitConversationAgent.Welcome}\n");
            s.AppendLine("| Номер ответа | Реплика | Место до | Место после | Подтверждён факт |\n|---:|---|---:|---:|---|");
            foreach (var x in d.Steps) s.AppendLine($"| {x.Message} | {x.Probe.Text} | {x.OriginalRank?.ToString() ?? "—"} | {x.RestoredRank?.ToString() ?? "—"} | {(x.FactConfirmed ? "да" : "нет")} |");
            foreach (var x in d.Steps)
                s.AppendLine($"\n### Сообщения {x.Message - 1}–{x.Message}\n\n**Пользователь** · {x.Probe.Text}\n\n**Вопрос для поиска** · {x.Turn.Question ?? "требуется уточнение"}\n\nДо — {Listing(x.Original)}\n\nПосле — {Listing(x.Turn.Hits)}\n\n**Ассистент**\n\n{x.Turn.Answer.Text}");
        }
        return s.ToString();
    }
    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("День 25. --benchmark day25 --provider ID --model MODEL --auto. Два диалога по 15 сообщений, до 28 вызовов.");
        return Task.FromResult(0);
    }
}
