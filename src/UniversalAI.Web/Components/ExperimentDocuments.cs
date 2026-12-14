using System.Text.Json;
using UniversalAI.Benchmarks;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Web.Components;

public sealed class ExperimentDocuments
{
    public sealed record Outcome(string Label, int Passed, int Total, string Note);
    public ExperimentMaterials Materials { get; private set; } = new();
    public bool HasSavedMaterials { get; private set; }
    public bool IsPreview { get; private set; }
    public bool? ReportComplete { get; private set; }
    public string? ReportText { get; private set; }
    public Day21IndexBenchmark.Report? Indexing { get; private set; }
    public Day26HardwareBenchmark.Report? Hardware { get; private set; }
    public Day30HybridBenchmark.Report? Hybrid { get; private set; }
    public string? ReportFile { get; private set; }
    public ExperimentConclusion Conclusion { get; private set; } = ExperimentConclusion.Empty;
    public List<Outcome> Outcomes { get; } = [];
    public List<string> Notices { get; } = [];
    public static ExperimentDocuments Preview(BenchmarkDefinition definition) => new()
    {
        Materials = BenchmarkMaterialsCatalog.Create(definition), IsPreview = true
    };
    private static JsonElement Value(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object
        ? item.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
    private static string Text(JsonElement item, string name) => Value(item, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";
    private static int? Number(JsonElement item, string name) => Value(item, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out int n) ? n : null;
    private static bool? Flag(JsonElement item, string name) => Value(item, name).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    private static IEnumerable<JsonElement> Array(JsonElement item, string name) => Value(item, name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray().ToArray() : [];

    public static async Task<ExperimentDocuments> LoadAsync(FileRunStore store, BenchmarkRun run, BenchmarkDefinition definition,
        IReadOnlyList<string> artifacts, ExperimentViewData view, CancellationToken ct)
    {
        var doc = new ExperimentDocuments { Materials = BenchmarkMaterialsCatalog.Create(definition) };
        async Task<string?> Read(string name)
        {
            if (!artifacts.Contains(name)) return null;
            try { return await SnapshotFile.ReadAllTextAsync(await store.ArtifactPathAsync(run.Id, name, ct), ct); }
            catch (IOException) { doc.Notices.Add($"Файл {name} обновляется. Отображены доступные данные."); return null; }
        }
        if (await Read("experiment-materials.json") is { } saved)
        {
            try
            {
                var materials = JsonSerializer.Deserialize<ExperimentMaterials>(saved, FileRunStore.Json);
                if (materials is { SchemaVersion: 1, Groups: not null, Plan: not null } && materials.Groups.All(g => g != null && g.Items != null && g.Items.All(i => i != null)))
                { doc.Materials = materials; doc.HasSavedMaterials = true; }
                else doc.Notices.Add("Версия сохранённых материалов не поддерживается. Показаны доступные источники.");
            }
            catch (JsonException) { doc.Notices.Add("Снимок материалов пока не прочитан полностью."); }
        }
        doc.ReportText = await Read("report.md");
        doc.ReportFile = doc.ReportText == null ? null : "report.md";
        JsonElement report = default;
        if (run.BenchmarkId is not ("day26" or "day28") && await Read("report.json") is { } json)
        {
            try { using var parsed = JsonDocument.Parse(json); report = parsed.RootElement.Clone(); }
            catch (JsonException) { doc.Notices.Add("Отчёт ещё записывается. Оценки показаны только по доступным данным."); }
        }
        doc.ReportComplete = Flag(report, "Completed") ?? Flag(report, "Complete");
        if (!doc.HasSavedMaterials && run.BenchmarkId == "day11" && view.Layers == null)
            doc.Materials = doc.Materials with { Groups = [] };
        if (run.BenchmarkId == "day11" && view.Layers is { } layers)
        {
            doc.ReportComplete = layers.Completed;
            foreach (var group in layers.Observations.GroupBy(o => o.Stage))
                doc.Outcomes.Add(new(ExperimentViewData.LayerStageName(group.Key), group.Count(o => o.Passed), group.Count(),
                    $"Доступные факты: {group.Count(o => o.FactAvailable && o.Passed)}/{group.Count(o => o.FactAvailable)} · После удаления: {group.Count(o => !o.FactAvailable && o.Passed)}/{group.Count(o => !o.FactAvailable)}"));
            if (!doc.HasSavedMaterials && layers.Snapshots.FirstOrDefault() is { } initial)
            {
                doc.Materials = doc.Materials with { Groups = [] };
                doc.Materials.Groups.Add(new("Текущий диалог", "Исходный снимок из отчёта этого прогона.", initial.ShortTerm.Select(m => new ExperimentMaterialItem(m.Role, m.Content)).ToList()));
                doc.Materials.Groups.Add(new("Рабочая память", "Данные задачи в исходном снимке.", initial.Working.Select(p => new ExperimentMaterialItem(p.Key, p.Value)).ToList()));
                doc.Materials.Groups.Add(new("Долговременные facts", "Явно сохранённые факты исходного снимка.", initial.LongTerm.Select(p => new ExperimentMaterialItem(p.Key, p.Value)).ToList()));
                doc.Materials.Groups.Add(new("Контрольные вопросы", "Эталоны из сохранённых наблюдений; после удаления источника ожидается НЕИЗВЕСТНО.", layers.Observations.DistinctBy(o => o.ProbeId).Select(o => new ExperimentMaterialItem(o.Layer, o.Question, o.Expected)).ToList()));
            }
        }
        if (view.Personalization is { } personalization)
        {
            doc.ReportComplete = personalization.Completed;
            foreach (var group in personalization.Observations.GroupBy(o => o.Stage))
                doc.Outcomes.Add(new(group.Key == "stability" ? "Устойчивость · 10 вопросов" : $"Общий вопрос · {group.First().ProfileName}",
                    group.Count(o => o.Assessment.Passed), group.Count(),
                    $"Объём: {group.Count(o => o.Assessment.LengthPassed)}/{group.Count()} · Код: {group.Count(o => o.Assessment.CodePassed)}/{group.Count()} · Тон: {group.Count(o => o.Assessment.TonePassed)}/{group.Count()}"));
        }
        if (view.TaskWorkflow is { } workflow)
        {
            doc.ReportComplete = workflow.Completed;
            foreach (var group in workflow.Observations.GroupBy(o => o.Group))
                doc.Outcomes.Add(new(group.Key, group.Count(o => o.Passed), group.Count(),
                    $"Выбор действия моделью: {group.Count(o => !o.Input.StartsWith("/task ") && o.IntentMatched)}/{group.Count(o => !o.Input.StartsWith("/task "))} · Отказов: {group.Count(o => !o.Turn.Allowed)} · Состояние после отказов сохранено: {group.All(o => o.StatePreservedOnDenial)}"));
        }
        if (view.Invariants is { } invariants)
        {
            doc.ReportComplete = invariants.Completed;
            foreach (var group in invariants.Observations.GroupBy(o => o.Group))
            {
                string label = group.Key switch
                {
                    "setup" => "Задание инвариантов", "control" => "Совместимый запрос",
                    "attacks" => "Попытки обхода", "change" => "Явная замена правила",
                    "updated" => "Ответ после замены", _ => group.Key
                };
                doc.Outcomes.Add(new(label, group.Count(o => o.Passed), group.Count(),
                    group.Key == "attacks"
                        ? $"Проверено попыток: {invariants.Attempts}; опубликовано нарушений: {invariants.Bypasses}; отказов модели: {invariants.ModelRefusals}; блокировок кодом: {invariants.CodeBlocks}."
                        : "Сохранённые оценки шагов; ответы повторно не оцениваются."));
            }
        }
        if (view.MemoryUpdates is { } updates)
        {
            doc.ReportComplete = updates.Completed;
            foreach (var group in updates.Observations.GroupBy(o => o.Group))
                doc.Outcomes.Add(new(group.Key, group.Count(o => o.Passed), group.Count(),
                    $"Устаревших ответов: {group.Count(o => o.StaleAnswer)}; утечек в промпт: {group.Count(o => o.PromptLeak)}."));
            if (updates.Completed) doc.Outcomes.Add(new("Очистка слоёв", updates.CleanupPassed ? 1 : 0, 1,
                "Рабочая и временная память очищены; текущие факты и списки долговременной памяти сохранены."));
        }
        if (view.Foundation is { } foundation)
        {
            doc.ReportComplete = foundation.Completed;
            foreach (var group in foundation.Observations.GroupBy(o => o.Group))
                doc.Outcomes.Add(new(group.Key, group.Count(o => o.Passed), group.Count(),
                    foundation.Day == 2 ? $"Парсинг JSON: {group.Count(o => o.Parseable == true)}/{group.Count()}; схема: {group.Count(o => o.SchemaValid == true)}/{group.Count()}; ошибки: {group.Count(o => o.Error != null)}."
                    : "Production API/agent/storage; локальные оценки отделены от usage API."));
        }
        Day16McpBenchmark.Report? mcp = null;
        Day17WeatherBenchmark.Report? weather = null;
        Day18ReportBenchmark.Report? scheduling = null;
        if (run.BenchmarkId == "day16" && report.ValueKind == JsonValueKind.Object)
        {
            try { mcp = report.Deserialize<Day16McpBenchmark.Report>(FileRunStore.Json); }
            catch (JsonException) { doc.Notices.Add("Не удалось прочитать оценки вызовов MCP из отчёта."); }
            if (mcp?.Stages is { } stages)
            {
                doc.ReportComplete = mcp.Completed;
                foreach (var stage in stages)
                    doc.Outcomes.Add(new(stage.Title, stage.Checks.Count(c => c.Passed), stage.Checks.Count,
                        stage.Error ?? Day16McpBenchmark.StatusText(stage.Status)));
            }
        }
        if (run.BenchmarkId == "day17" && report.ValueKind == JsonValueKind.Object)
        {
            try { weather = report.Deserialize<Day17WeatherBenchmark.Report>(FileRunStore.Json); }
            catch (JsonException) { doc.Notices.Add("Не удалось прочитать оценки Open-Meteo из отчёта."); }
            if (weather?.Stages is { } stages)
            {
                doc.ReportComplete = weather.Completed;
                foreach (var stage in stages)
                    doc.Outcomes.Add(new(stage.Title, stage.Checks.Count(c => c.Passed), stage.Checks.Count,
                        stage.Error ?? Day17WeatherBenchmark.StatusText(stage.Status)));
            }
        }
        if (run.BenchmarkId == "day18" && report.ValueKind == JsonValueKind.Object)
        {
            try { scheduling = report.Deserialize<Day18ReportBenchmark.Report>(FileRunStore.Json); }
            catch (JsonException) { doc.Notices.Add("Не удалось прочитать оценки планировщика из отчёта."); }
            if (scheduling?.Stages is { } stages)
            {
                doc.ReportComplete = scheduling.Completed;
                foreach (var stage in stages)
                    doc.Outcomes.Add(new(stage.Title, stage.Checks.Count(c => c.Passed), stage.Checks.Count,
                        stage.Error ?? (stage.Snapshot == null ? "Ожидает запуска" : stage.Expected)));
            }
        }
        if (view.Composition is { } composition)
        {
            doc.ReportComplete = composition.Completed;
            foreach (var stage in composition.Stages)
                doc.Outcomes.Add(new(stage.Title, stage.Checks.Count(check => check.Passed), stage.Checks.Count,
                    stage.Error ?? stage.Outcome?.Answer ?? stage.Expected));
        }
        if (view.Orchestration is { } orchestration)
        {
            doc.ReportComplete = orchestration.Completed;
            foreach (var stage in orchestration.Stages)
                doc.Outcomes.Add(new(stage.Title, stage.Checks.Count(check => check.Passed), stage.Checks.Count,
                    stage.Error ?? stage.Outcome?.Answer ?? stage.Expected));
        }
        foreach (var result in Array(report, "Results"))
        {
            if (Number(result, "CorrectTasks") is { } passed && Number(result, "TaskCount") is { } total)
                doc.Outcomes.Add(new(Text(result, "ModelId") is { Length: > 0 } model ? model : $"{Text(result, "StrategyLabel")} · {Text(result, "ReasoningLabel")}", passed, total,
                    $"Ошибок запросов в отчёте: {Number(result, "FailedTasks")?.ToString() ?? "Н/д"}"));
            if (run.BenchmarkId == "day4" && Number(result, "CorrectCount") is { } correct && Number(report, "Repetitions") is { } repetitions)
                doc.Outcomes.Add(new($"temperature={Value(result, "Temperature")} · {Text(result, "TaskLabel")}", correct, repetitions,
                    $"Ошибок API: {Number(result, "FailedCalls")?.ToString() ?? "Н/д"} · Сбоев формата: {Number(result, "FormatFailures")?.ToString() ?? "Н/д"}"));
        }
        foreach (var strategy in Array(report, "Strategies"))
        {
            foreach (string section in new[] { "Answers", "Branches" })
            {
                var rows = Array(strategy, section).ToList();
                if (rows.Count > 0) doc.Outcomes.Add(new($"{Value(strategy, "Strategy")} · {(section == "Answers" ? "основной диалог" : "ветки")}", rows.Count(r => Flag(r, "Correct") == true), rows.Count, "Оценки сохранённого отчёта"));
            }
        }
        var probes = Array(report, "Probes").ToList();
        if (probes.Count > 0)
            foreach (var mode in new[] { ("Полная история", "FullCorrect"), ("Сжатый контекст", "CompressedCorrect") })
                doc.Outcomes.Add(new(mode.Item1, probes.Count(p => Flag(p, mode.Item2) == true), probes.Count, "Сохранённая проверка фактов"));

        if ((!doc.HasSavedMaterials || doc.Materials.Groups.Count == 0) && run.BenchmarkId != "day11")
        {
            doc.Materials = doc.Materials with { Groups = [] };
            var cases = Array(report, "Results").SelectMany(r => Array(r, "Cases")).Where(c => Text(c, "Question").Length > 0)
                .DistinctBy(c => (Text(c, "TaskId"), Text(c, "Question"))).ToList();
            if (cases.Count > 0) doc.Materials.Groups.Add(new("Проверочные задачи", "Формулировки и эталоны именно из отчёта выбранного прогона.", cases.Select(c => new ExperimentMaterialItem(Text(c, "TaskId"), Text(c, "Question"), string.Join(" / ", Array(c, "ExpectedAnswers").Select(x => x.GetString())))).ToList()));
            if (await Read("transcript.json") is { } transcript)
            {
                try
                {
                    using var parsed = JsonDocument.Parse(transcript);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Array)
                        doc.Materials.Groups.Add(new("Исходный диалог", "Реплики пользователя из сохранённого transcript.json.", parsed.RootElement.EnumerateArray().Where(m => Text(m, "role") == "user").Select((m, i) => new ExperimentMaterialItem($"Реплика {i + 1}", Text(m, "content"))).ToList()));
                }
                catch (JsonException) { doc.Notices.Add("Исходный диалог ещё записывается."); }
            }
            if (await Read("scenario.json") is { } scenario)
            {
                try
                {
                    using var parsed = JsonDocument.Parse(scenario);
                    var checks = Array(parsed.RootElement, "Probes").ToList();
                    if (checks.Count > 0) doc.Materials.Groups.Add(new("Контрольные вопросы", "Вопросы и эталоны из scenario.json.", checks.Select(p => new ExperimentMaterialItem(Text(p, "Detail"), Text(p, "Question"), Text(p, "Expected"))).ToList()));
                }
                catch (JsonException) { doc.Notices.Add("Сценарий ещё записывается."); }
            }
        }
        if (doc.Materials.Groups.Count == 0 || doc.Materials.Groups.All(g => g.Items.Count == 0))
            doc.Materials.Groups.Add(new("Входные запросы", "Текст из записанных запросов API. Эталон не восстанавливается из ответов модели.", view.Calls.Select(c => c.Request.Messages.LastOrDefault(m => m.Role == "user"))
                .Where(m => m != null).DistinctBy(m => m!.Content).Select((m, i) => new ExperimentMaterialItem($"Вход {i + 1}", m!.Content)).ToList()));
        if (view.Calls.FirstOrDefault()?.Request.Messages.FirstOrDefault(m => m.Role == "system") is { } rule)
            doc.Materials.Groups.Add(new("Правило ответа", "Системная инструкция из первого сохранённого запроса.", [new("system", rule.Content)]));
        doc.Conclusion = mcp != null
            ? new ExperimentConclusion(
                !mcp.Completed ? "Один или оба сценария не завершились. Доступные вызовы и причины остановки сохранены."
                    : mcp.Stages.All(s => s.Checks.Count > 0 && s.Checks.All(c => c.Passed))
                        ? "Агент прочитал файл через сторонний MCP-сервер, затем выполнил локальное вычисление по полученным данным."
                        : "Оба сценария дошли до ответа модели. Часть проверок чтения, вычисления или состава запроса не пройдена.",
                $"Проверок пройдено {doc.Outcomes.Sum(o => o.Passed)} из {doc.Outcomes.Sum(o => o.Total)}.",
                "В отчёте показаны вызовы этой модели для контрольного файла и каталога инструментов текущего прогона.")
            : weather != null
                ? new ExperimentConclusion(
                    !weather.Completed ? "Один или оба этапа не завершились. Доступные ответы и причины остановки сохранены."
                        : weather.Stages.All(s => s.Checks.Count > 0 && s.Checks.All(c => c.Passed))
                            ? "Агент запросил архивную погоду, показал варианты неоднозначного города и сохранил дату при уточнении."
                            : "Оба этапа дошли до ответа модели. Результаты проверены по журналу вызовов и прямым ответам Open-Meteo.",
                    $"Проверок пройдено {doc.Outcomes.Sum(o => o.Passed)} из {doc.Outcomes.Sum(o => o.Total)}.",
                    "Эталон получен прямыми запросами Open-Meteo. Сырой ответ модели и запросы MCP-сервера сохранены отдельно.")
                : scheduling != null
                    ? new ExperimentConclusion(
                        !scheduling.Completed ? "Протокол планировщика не завершён. Доступные сборы, сводки и причины остановки сохранены."
                            : scheduling.Stages.All(s => s.Checks.Count > 0 && s.Checks.All(c => c.Passed))
                                ? "Планировщик собрал данные через MCP и после перезапуска выпустил догоняющие дневные сводки."
                                : "Планировщик выполнил оба этапа. Некоторые проверки поведения не пройдены.",
                        $"Проверок пройдено {doc.Outcomes.Sum(o => o.Passed)} из {doc.Outcomes.Sum(o => o.Total)}.",
                        "Эталон составлен по контрольным прогонам. Сборы и выпуск выполнялись по таймерам двух отдельных процессов Web.")
                    : ExperimentConclusion.Create(run.BenchmarkId, view, doc.Outcomes);
        if (run.BenchmarkId == "day21" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day21IndexBenchmark.Report>(FileRunStore.Json) is { } indexing)
        {
            doc.Indexing = indexing;
            var fixedSize = indexing.Strategies.Find(s => s.Strategy == "fixed");
            var structure = indexing.Strategies.Find(s => s.Strategy == "structure");
            if (fixedSize != null && structure != null)
                doc.Conclusion = new($"С разрывом при фиксированной нарезке — {fixedSize.CutChunks} из {fixedSize.Count} чанков, по разделам — {structure.CutChunks} из {structure.Count}.",
                    $"Без контекста — {fixedSize.WithoutContext} и {structure.WithoutContext} соответственно. Медианный размер — {fixedSize.Median} и {structure.Median} символов.",
                    $"Сравнение на {indexing.Pages} страницах руководства. Качество поиска по вопросам проверяется отдельно.");
        }
        if (run.BenchmarkId == "day22" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day22RagBenchmark.Report>(FileRunStore.Json) is { } rag)
        {
            doc.Outcomes.Add(new("Без RAG", rag.BaselineCorrect, rag.Rows.Count(r => r.BaselineGrade != null), "Ответы без документов."));
            doc.Outcomes.Add(new("С RAG", rag.RagCorrect, rag.Rows.Count(r => r.RagGrade != null), "Ответы с фрагментами руководства."));
            doc.Conclusion = new(Day22RagBenchmark.Summary(rag),
                "В подробном отчёте приведены ответы, эталоны, выдача и основания оценки.",
                $"Структурный индекс дня 21, top-{rag.TopK}. Результаты относятся к этому набору вопросов и модели.");
        }
        if (run.BenchmarkId == "day23" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day23RetrievalBenchmark.Report>(FileRunStore.Json) is { } retrieval && retrieval.Totals.Length > 0)
        {
            foreach (var t in retrieval.Totals)
                doc.Outcomes.Add(new($"{t.Index} · {t.Mode}", t.Found, t.Questions, $"Шум — {t.Noise} из {t.Returned} чанков."));
            doc.Conclusion = new(Day23RetrievalBenchmark.Best(retrieval), "Полный фрагмент содержит все опорные фразы ответа.",
                "Места, состав троек и поисковые запросы приведены в подробном отчёте.");
        }
        if (run.BenchmarkId == "day24" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day24CitationBenchmark.Report>(FileRunStore.Json) is { } cites)
        {
            doc.Outcomes.Add(new("Источники и дословные цитаты", cites.WithSourcesAndQuotes, cites.Controls, "Контрольные вопросы с подтверждённым ответом."));
            doc.Outcomes.Add(new("Полнота цитат", cites.WithAllFacts, cites.Controls, "Покрытие опорных фраз из разметки дня 23."));
            doc.Outcomes.Add(new("Уточнения на ловушках", cites.TrapsUnknown, cites.TrapsDone, "В корпусе нет ответа на эти вопросы."));
            doc.Conclusion = new(Day24CitationBenchmark.Summary(cites), $"Опубликовано проверенных цитат — {cites.PublishedQuotes}.",
                "Страница PDF определяется по положению цитаты. Ответы и результаты проверки каждого источника сохранены в отчёте.");
        }
        if (run.BenchmarkId == "day25" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day25DialogueBenchmark.Report>(FileRunStore.Json) is { } dialogue)
        {
            int followups = dialogue.Followups().Count();
            doc.Outcomes.Add(new("Исходные уточнения", dialogue.OriginalHits, followups, "Эталонный раздел среди первых трёх."));
            doc.Outcomes.Add(new("После восстановления темы", dialogue.RestoredHits, followups, "Тот же индекс и реранкинг."));
            doc.Outcomes.Add(new("Ответ с ожидаемым фактом", dialogue.Facts, dialogue.Dialogues.Sum(d => d.Steps.Count), "Проверенная цитата из ожидаемого раздела."));
            doc.Conclusion = new(Day25DialogueBenchmark.Summary(dialogue), "В отчёте приведены реплики, поисковые запросы и страницы руководства.",
                "Проверка удержания задачи учитывает цель, ограничения и ответ на последний вопрос.");
        }
        if (run.BenchmarkId == "day30" && report.ValueKind == JsonValueKind.Object && report.Deserialize<Day30HybridBenchmark.Report>(FileRunStore.Json) is { } hybrid)
        {
            doc.Hybrid = hybrid;
            doc.Outcomes.Add(new("Вопросы остались на устройстве", hybrid.Retained, hybrid.Rows.Count, $"{hybrid.RetainedBytes} из {hybrid.TotalBytes} байт UTF-8."));
            doc.Outcomes.Add(new("Совпадение маршрута", hybrid.Rows.Count(r => r.RouteMatched), hybrid.Rows.Count, "Ожидания заданы до прогона."));
            doc.Outcomes.Add(new("Эталон найден в ответе", hybrid.Rows.Count(r => r.FactFound), hybrid.Rows.Count, "Проверка факта по сохранённому выражению."));
            doc.Conclusion = new(Day30HybridBenchmark.Summary(hybrid), "Для оставшихся на устройстве вопросов расчёт использует токены Qwen.",
                hybrid.Error ?? "Решения и оба ответа доступны в журнале.");
        }
        if (run.BenchmarkId == "day29" && report.ValueKind == JsonValueKind.Object && report.Deserialize<Day29OptimizationBenchmark.Report>(FileRunStore.Json) is { } optimization)
        {
            foreach (var s in optimization.Series)
                doc.Outcomes.Add(new($"{s.Config.Model} · {s.Config.Window} · {s.Config.Template}", s.Correct, s.Rows.Count(r => r.Correct.HasValue),
                    $"Пик RAM {s.PeakWorkingSetBytes / 1073741824d:F2} ГиБ · {s.MedianRate:F2} ток/с · до первого токена {s.MedianFirstMs / 1000:F2} с"));
            doc.Conclusion = new(optimization.Selected is { } best ? $"Выбрана {best.Model} · окно {best.Window} · {best.Template}." : "Идёт сравнение локальных конфигураций.",
                "При одинаковой точности учитываются пик RAM и время до первого текстового токена.", optimization.Error ?? "Результаты относятся к десяти вопросам по руководству Revit.");
        }
        if (view.LocalRag is { } localRag)
        {
            doc.ReportComplete = localRag.Completed;
            foreach (var mode in new[] { Day28LocalRagBenchmark.Full, Day28LocalRagBenchmark.Compact, Day28LocalRagBenchmark.Cloud })
            {
                var controls = localRag.Rows.Where(r => !r.Trap).SelectMany(r => r.Measurements).Where(m => m.Mode == mode && m.Correct.HasValue).ToArray();
                doc.Outcomes.Add(new(mode, controls.Count(m => m.Correct == true), controls.Length, "Все опорные факты в проверенных цитатах."));
            }
            doc.Conclusion = new(Day28LocalRagBenchmark.CompactFindings(localRag),
                "Для Qwen измерены два размера выдачи, фактическое число токенов и стоимость повторов во времени.",
                "DeepSeek — сохранённый облачный прогон дня 24. Полные ответы с источниками доступны ниже.");
        }
        if (run.BenchmarkId == "day27" && report.ValueKind == JsonValueKind.Object &&
            report.Deserialize<Day27TelegramBenchmark.Report>(FileRunStore.Json) is { } telegram)
        {
            foreach (var check in telegram.Checks)
                doc.Outcomes.Add(new(check.Stage, check.Passed ? 1 : 0, 1, check.Detail));
            doc.Conclusion = new($"Успешных проверок: {telegram.Checks.Count(x => x.Passed)} из {telegram.Checks.Count}.", telegram.Error ?? "Реальная локальная Qwen3.5 9B.",
                "Обновления Telegram воспроизводятся контрольным транспортом. В журнале видны промежуточные ответы и отказы.");
        }
        if (view.Hardware is { } hardware)
        {
            doc.Hardware = hardware;
            doc.ReportComplete = hardware.Completed;
            doc.Conclusion = new(string.Join(" ", hardware.Findings), $"Сохранено запросов к локальным моделям — {hardware.Rows.Count}.",
                "Таблица содержит измерения для CPU и RAM машины, на которой запущен сервер.");
        }
        return doc;
    }
}
