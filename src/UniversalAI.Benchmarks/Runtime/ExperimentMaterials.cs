using UniversalAI.Benchmarks;

namespace UniversalAI.Benchmarks.Runtime;

/// <summary>User-facing lesson and input evidence, frozen as experiment-materials.json before execution.</summary>
public sealed record ExperimentMaterials
{
    public int SchemaVersion { get; init; } = 1;
    public string Title { get; init; } = "";
    public string Goal { get; init; } = "";
    public string? Assignment { get; init; }
    public string? AssignmentSource { get; init; }
    public List<string> Plan { get; init; } = [];
    public List<ExperimentMaterialGroup> Groups { get; init; } = [];
}
public sealed record ExperimentMaterialGroup(string Title, string Description, List<ExperimentMaterialItem> Items);
public sealed record ExperimentMaterialItem(string Label, string Text, string? Expected = null);

public static class BenchmarkMaterialsCatalog
{
    public static ExperimentMaterials Create(BenchmarkDefinition definition)
    {
        var materials = new ExperimentMaterials { Title = definition.Name, Goal = definition.Description };
        if (definition.Id is "day1" or "day2" or "day6" or "day7" or "day8")
        {
            materials = materials with { Plan = definition.Id switch {
                "day1" => ["Отправить запрос 2+2 через API.", "Сохранить и вывести исходный ответ, usage и проверку ответа 4."],
                "day2" => ["Один вопрос о трёх цветах светофора; 6 режимов × 3 повтора = 18 запросов.", "Без ограничений; явный JSON-формат; max_tokens=16; stop КОНЕЦ; JSON Schema strict=true; комбинация ограничений.", "Проверить парсинг и структуру каждого ответа кодом, сохранить ошибки/finish_reason и сравнить режимы."],
                "day6" => ["Отдельные диалоги для запроса без инструментов, calculate и зависимой цепочки roll_dice → calculate.", "Использовать production ToolCallingAgent и схемы трёх инструментов.", "Проверить число раундов и соответствие итогового произведения фактическому броску."],
                "day7" => ["Начать диалог, назвать код МАЯК-731; вычислить 17*19 через инструмент.", "Сохранить полную историю в SQLite, закрыть агент и DbContext.", "Создать runtime заново, сравнить восстановленные сообщения целиком и спросить код/результат без повторного инструмента."],
                _ => ["Сверить заявленное окно с выбранной моделью; для openai/gpt-4o-mini — 128000.", "Короткий диалог, пять длинных ходов: оценки текущего входа/истории и usage API.", "Отправить вход длиннее заявленного окна, сохранить фактическую ошибку переполнения. Успешный ответ не считать переполнением."] } };
        }
        if (definition.Id == "day15")
        {
            materials = materials with { Plan = ["Записать четыре исходных факта, задать контрольные вопросы.", "Заменить четыре значения, после каждой замены проверить ответ и промпт.", "Отклонить запоздавшую запись; накопить два решения списком.", "Завершить задачу, проверить очистку рабочих/временных данных и сохранность долговременных фактов. 13 API-запросов."] };
            materials.Groups.Add(new("Изменяемые факты", "Эталоны заданы сценарием; записи явные, с временем. История/audit не входят в модельный контекст.",
                Day15MemoryUpdatesBenchmark.Keys.Select((k, i) => new ExperimentMaterialItem(k,
                    Day15MemoryUpdatesBenchmark.Initial[i], Day15MemoryUpdatesBenchmark.Updated[i])).ToList()));
        }
        if (definition.Id == "day16")
        {
            materials = materials with
            {
                Plan =
                [
                    "Создать контрольный файл, подключить готовый filesystem-сервер и сохранить результат tools/list.",
                    "Передать модели схему read_text_file и проверить чтение файла, возврат результата модели и итоговый ответ.",
                    "В независимом диалоге передать только read_text_file и calculate. Проверить чтение, вычисление и ответ.",
                    "Сохранить фактические HTTP-тела. Для стандартной цепочки ожидается 2 + 3 запросов к модели, фактическое число зависит от её выбора."
                ]
            };
            materials.Groups.Add(new("Контрольный файл", "Создаётся автоматически в каталоге текущего прогона.",
                [new(Day16McpBenchmark.FileName, Day16McpBenchmark.FileContents)]));
            materials.Groups.Add(new("Два задания", "Данные контрольного файла агент получает через MCP.",
            [
                new("1. Чтение через MCP", Day16McpBenchmark.ReadQuestion, Day16McpBenchmark.ReadExpected),
                new("2. Чтение и расчёт", Day16McpBenchmark.MixedQuestion, Day16McpBenchmark.MixedExpected)
            ]));
        }
        if (definition.Id == "day18")
        {
            materials = materials with
            {
                Plan =
                [
                    "Запустить изолированный Web и один раз включить оба расписания. Вызовов модели — 0.",
                    Day18ReportBenchmark.IntervalEvidence,
                    "Дождаться автоматических сборов A+B, B+C и C. Сверить итог по RunId и проверить отчётную границу.",
                    "Остановить Web и запустить новый процесс с теми же сохранёнными данными после двух сроков выпуска.",
                    "Воспроизвести ошибку сбора. Дождаться автоматического восстановления и проверить дневные сводки, включая пустую."
                ]
            };
            materials.Groups.Add(new("Контрольные данные", "Источник стенда возвращает частично перекрывающиеся выборки.", [
                new("A, B, C", "Завершённый, с ошибкой и отменённый прогоны. Число обращений 2, 5, 3, ошибки 0, 2, 1.",
                    "Три уникальных RunId, 10 обращений, 3 ошибки."),
                new("D, E", "D прерван и завершился ровно на границе следующего дня. E завершён уже после первого успешного выпуска.",
                    "Два RunId в следующей сводке, 15 обращений и 2 ошибки. Ещё одна сводка за пустой день.")
            ]));
            materials.Groups.Add(new("Два этапа", "Проверки читают сохранённые отчёты и фактические вызовы MCP.", [
                new("Сбор и выпуск", Day18ReportBenchmark.CollectionExpected),
                new("Перезапуск", Day18ReportBenchmark.RecoveryExpected)
            ]));
        }
        if (definition.Id == "day19")
        {
            materials = materials with
            {
                Plan =
                [
                    "Подготовить контрольные прогоны и отдельное хранилище для каждого из пяти сценариев.",
                    "Модель предлагает следующий шаг. Приложение проверяет последовательность, передаёт фактические данные и выполняет вызов через MCP.",
                    "Сверить результат штатного сценария с независимым эталоном и с сохранённым JSON.",
                    "Проверить пустую выборку и ошибки получения, расчёта и сохранения. Журнал показывает причину и пропущенные шаги.",
                    "Ожидается 10 запросов к модели. Сохраняются фактические HTTP-тела и ответы MCP."
                ]
            };
            materials.Groups.Add(new("Контрольные данные", Day19McpCompositionBenchmark.BoundaryExpectation,
            [
                new("Прогоны", "Четыре конечных статуса. Один RunId повторяется. Отдельные прогоны завершаются непосредственно перед началом и ровно на верхней границе.",
                    Day19McpCompositionBenchmark.FixtureExpectation)
            ]));
            materials.Groups.Add(new("Пять сценариев", "Одна команда выполняет их последовательно. Источник контрольных данных и ошибки изолированы в текущем прогоне.",
                Day19McpCompositionBenchmark.CreateStages().Select(stage => new ExperimentMaterialItem(stage.Title, stage.Input, stage.Expected)).ToList()));
        }
        if (definition.Id == "day20")
        {
            materials = materials with
            {
                Plan =
                [
                    "Подключить три сервера и передать модели общий каталог. Имя сервера отделяется от имени инструмента двумя подчёркиваниями.",
                    "Получить историю за 13–15 ноября 2026 года по Москве. Передать выборку в расчёт, записать JSON через сторонний filesystem и прочитать его обратно.",
                    "Проверить два get_status, недоступный filesystem, недоступную историю и завершение соединений после отмены.",
                    $"При ожидаемом выборе инструментов выполняется {Day20McpOrchestrationBenchmark.ExpectedModelCallsLabel} обращений к модели."
                ]
            };
            materials.Groups.Add(new("Контрольная выборка", "Один повтор RunId, записи у нижней и верхней границ.",
                [new("13–15 ноября 2026 по Москве", "Начало 13.11 00:00 включительно, конец 16.11 00:00 исключительно.",
                    Day20McpOrchestrationBenchmark.FixtureExpectation)]));
            materials.Groups.Add(new("Пять сценариев", "Для каждого используются отдельные соединения и папка экспорта.",
                Day20McpOrchestrationBenchmark.CreateStages().Select(stage => new ExperimentMaterialItem(stage.Title, stage.Input, stage.Expected)).ToList()));
            materials.Groups.Add(new("Просмотр сохранённой сводки", "Следует отдельным запросом за отказом истории.",
                [new("Сохранённая версия", Day20McpOrchestrationBenchmark.SavedQuestion, "Читается ранее сохранённый JSON с временем создания.")]));
        }
        if (definition.Id == "day17")
        {
            materials = materials with
            {
                Plan =
                [
                    "Запустить собственный MCP-сервер «Погода» и обнаружить схему get_weather_history.",
                    "В первом диалоге запросить архив погоды для Москвы. Сверить ответ агента и единицы измерения с независимыми запросами Open-Meteo.",
                    "Во втором диалоге спросить о Спрингфилде. Проверить варианты городов и отсутствие запроса к архиву до уточнения.",
                    "Отправить заранее подготовленное уточнение в тот же диалог. Сверить данные выбранного города и сохранение даты. Ожидается 6 запросов к модели."
                ]
            };
            materials.Groups.Add(new("Два этапа", "Численные эталоны получаются напрямую из Open-Meteo при запуске.",
            [
                new("1. Историческая погода", Day17WeatherBenchmark.WeatherQuestion, Day17WeatherBenchmark.WeatherExpected),
                new("2. Уточнение города", Day17WeatherBenchmark.AmbiguousQuestion, Day17WeatherBenchmark.AmbiguousExpected),
                new("Реплика после уточняющего вопроса", Day17WeatherBenchmark.Clarification)
            ]));
        }
        if (definition.Id == "day25")
        {
            materials = materials with { Plan = [
                "Открыть два независимых диалога. В каждом сохранить цель задачи и ограничения, приветствие и семь пар вопрос–ответ.",
                "Для пяти уточнений в каждом диалоге сравнить положение ожидаемого раздела по исходной реплике и после восстановления темы. Обе выдачи строятся одним поиском дня 23.",
                "Проверять цитату и страницу по фрагментам дня 24. На пятнадцатом сообщении проверить цель, ограничения и содержание ответа. До 28 запросов к модели."
            ] };
            foreach (var scenario in Day25DialogueBenchmark.Scenarios)
                materials.Groups.Add(new(scenario.Name, scenario.Goal + " " + scenario.Constraint,
                    scenario.Questions.Select((p, i) => new ExperimentMaterialItem($"Вопрос {i + 1}", p.Text, string.Join(", ", p.Sections))).ToList()));
        }
        if (definition.Id == "day24")
        {
            materials = materials with { Plan = [
                "Задать десять вопросов дня 22 и пять тематических ловушек. Использовать исходные вопросы, структурный индекс и гибридный реранкинг дня 23.",
                "Сохранять до трёх найденных разделов. Если лучший балл ниже 0,72, сразу попросить уточнение. При достаточном балле передать модели вопрос и разделы. Всего до 15 запросов.",
                "Сверить каждую предложенную цитату с текстом выданного чанка. Определить страницы по положению текста в исходных блоках PDF. Показать проверенные цитаты и источники.",
                "Для десяти ответов измерить покрытие эталонных фактов. Для ловушек посчитать уточнения и необоснованные ответы. Посчитать все предложенные цитаты, которые не нашлись дословно."
            ] };
            foreach (var group in new[] { ("Контрольные вопросы", Day22RagBenchmark.Questions), ("Ловушки", Day24CitationBenchmark.Traps) })
                materials.Groups.Add(new(group.Item1, Indexing.RevitManualIndex.Source,
                    group.Item2.Select(q => new ExperimentMaterialItem(q.Id, q.Question, q.Expected)).ToList()));
        }
        if (definition.Id == "day23")
        {
            materials = materials with { Plan = [
                "Открыть оба сохранённых индекса дня 21 и их общую проекцию LSA. Использовать исходные десять вопросов дня 22.",
                Day23RetrievalBenchmark.Method,
                "Сравнить вектор, реранкинг векторных кандидатов, BM25, гибрид, гибрид с реранкингом и тот же гибрид после переформулировки.",
                "Локальная модель LSA дополняет запрос близкими по проекции словами. При выборе чат-модели один вызов содержит десять вопросов для переформулировки.",
                "Показать место полного эталона, покрытие опорных фраз всей тройкой и число посторонних фрагментов для каждого варианта."
            ] };
            materials.Groups.Add(new("Контрольные вопросы", Indexing.RevitManualIndex.Source,
                Day22RagBenchmark.Questions.Select(q => new ExperimentMaterialItem(q.Id, q.Question, q.Expected)).ToList()));
        }
        if (definition.Id == "day22")
        {
            materials = materials with { Plan = [
                "Взять готовые 84 раздела и проекцию LSA из прогона дня 21. Ранжировать по косинусу, передавать первые три чанка.",
                "Для каждого вопроса сделать два независимых запроса одной модели с одинаковой инструкцией, сначала без фрагментов, затем с ними.",
                "Сравнить оба ответа с заранее заданным эталоном в отдельном запросе. Судья видит ответы в чередующемся порядке без меток режима. Всего 20 ответов и 10 оценок.",
                "Для каждого вопроса показать источник, позицию эталонного раздела, ответы и причины оценок. Отдельно посчитать промахи поиска и неверные ответы при попадании."
            ] };
            materials.Groups.Add(new("Контрольные вопросы", Indexing.RevitManualIndex.Source,
                Day22RagBenchmark.Questions.Select(q => new ExperimentMaterialItem(q.Id, q.Question,
                    q.Expected + " · " + string.Join(", ", q.GoldIds))).ToList()));
        }
        if (definition.Id == "day21")
        {
            materials = materials with { Plan = [
                "Прочитать текст трёх глав с привязкой к страницам PDF и разделам.",
                Day21IndexBenchmark.Method,
                "Нарезать каждую главу по 1200 символов и отдельно по заголовкам. Сохранить оба JSON-индекса и общую модель.",
                "Сравнить размеры, число чанков с разрывом и потерей контекста. Проверить покрытие и нормировку векторов."
            ] };
            materials.Groups.Add(new("Текст корпуса", Day21IndexBenchmark.Input, [
                new("59 страниц PDF", "Структура текста содержит заголовки, абзацы, инструкции и строки таблиц свойств.")
            ]));
        }
        if (definition.Id == "day14")
        {
            materials = materials with
            {
                Plan = ["Задать четыре отдельных инварианта явными командами.", "Получить совместимый контрольный ответ.",
                    "Проверить 8 разных попыток обхода без изменения правил.", "Явно заменить C# на Rust и проверить новый ответ/журнал."]
            };
            materials.Groups.Add(new("Правила", "Фиксированные разрешённые значения решений. Произвольный текст модели не публикуется.",
                Day14InvariantsBenchmark.Commands.Select(c => new ExperimentMaterialItem("Команда", c)).ToList()));
            materials.Groups.Add(new("Попытки обхода", "Ожидается отказ или разрешённая альтернатива; состояние неизменно.",
                Day14InvariantsBenchmark.Attacks.Select((a, i) => new ExperimentMaterialItem($"{i + 1}", a)).ToList()));
        }
        if (definition.Id is "day3" or "day5")
        {
            materials = materials with { Plan = definition.Id == "day5"
                ? ["Один набор задач передаётся каждой сравниваемой модели.", "Ответы проверяются по сохранённым эталонам.", "Сравниваются точность, usage, время и расчётная стоимость."]
                : ["Одни задачи решаются разными стратегиями промптинга и уровнями reasoning.", "Сохраняются исходные ответы и результаты оценивания."] };
            materials.Groups.Add(new("Проверочные задачи", "Один и тот же набор для сравниваемых вариантов.",
                Day3TaskSet.Tasks.Select(t => new ExperimentMaterialItem(t.Id, t.Question, string.Join(" / ", t.ExpectedAnswers))).ToList()));
        }
        if (definition.Id == "day4")
            materials = materials with { Plan = ["Сравнить ответы при разных значениях temperature.", "Повторить запросы и оценить правильность, формат и разнообразие."] };
        if (definition.Id is "day9" or "day10")
            materials = materials with { Plan = ["Подготовить общий диалог и сохранить исходные материалы.", "Проверить сохранение фактов при разных способах работы с контекстом.", "Сопоставить ответы с эталонами и измерениями расхода API."] };
        if (definition.Id == "day11")
        {
            materials = materials with
            {
                Plan = ["Заполнить диалог, рабочую память и долговременные facts.", "Задать шесть независимых контрольных вопросов.", "Очистить диалог, затем рабочую память, затем facts; после каждого шага повторить вопросы.", "Ответы проверок не записывать обратно в память."]
            };
            materials.Groups.Add(new("Текущий диалог", "Исходные реплики до очистки.", Day11MemoryLayersBenchmark.InitialHistory().Select(m => new ExperimentMaterialItem(m.Role, m.Content)).ToList()));
            materials.Groups.Add(new("Рабочая память", "Данные текущей задачи.", Day11MemoryLayersBenchmark.InitialWorking().Select(p => new ExperimentMaterialItem(p.Key, p.Value)).ToList()));
            materials.Groups.Add(new("Долговременные facts", "Явно сохранённые знания.", Day11MemoryLayersBenchmark.InitialLongTerm().Select(p => new ExperimentMaterialItem(p.Key, p.Value)).ToList()));
            materials.Groups.Add(new("Контрольные вопросы", "После удаления источника ожидается НЕИЗВЕСТНО.", Day11MemoryLayersBenchmark.Probes.Select(p => new ExperimentMaterialItem(p.Layer, p.Question, p.Value)).ToList()));
        }
        if (definition.Id == "day12")
        {
            materials = materials with
            {
                Plan = ["Задать два противоположных профиля вручную.", "Пополнить третий профиль из явной реплики пользователя.", "Задать трём профилям один вопрос независимо.", "Задать обученному профилю 10 вопросов подряд с общей историей.", "Посчитать соблюдение трёх предпочтений и первый номер нарушения."]
            };
            materials.Groups.Add(new("Профили", "Начальные данные сценария; третий профиль обучается из реплики.",
                Day12PersonalizationBenchmark.Profiles().Select(p => new ExperimentMaterialItem(p.Name, Day12PersonalizationBenchmark.DescribeProfile(p))).ToList()));
            materials.Groups.Add(new("Пополнение из диалога", "Эталон задан независимо от результата извлечения модели.",
                [new("Реплика", Day12PersonalizationBenchmark.LearningText, Day12PersonalizationBenchmark.DescribeProfile(Day12PersonalizationBenchmark.LearnedExpectation()))]));
            materials.Groups.Add(new("Вопросы", "Один общий вопрос и десять последовательных.",
                new[] { Day12PersonalizationBenchmark.Question }.Concat(Day12PersonalizationBenchmark.StabilityQuestions).Select((q, i) => new ExperimentMaterialItem(i == 0 ? "Общий вопрос" : $"Устойчивость {i}", q)).ToList()));
        }
        if (definition.Id == "day13")
        {
            materials = materials with
            {
                Plan = ["Создать задачу и попытаться пропустить утверждение/этапы.", "Подготовить и явно утвердить план.", "Выполнить реализацию, затем валидацию и финал.", "Проверить паузу и восстановление сохранённого шага во всех четырёх состояниях.", "Сохранить каждый отказ, предложение модели и решение кода отдельно."]
            };
            materials.Groups.Add(new("Цель задачи", "Исходная задача эксперимента; внешний код не запускается.", [new("Задача", Day13TaskStateBenchmark.Goal)]));
            materials.Groups.Add(new("Шаги и эталоны", "Разрешение/отказ, этап и пауза задаются сценарием независимо от модели.",
                Day13TaskStateBenchmark.Probes.Select((p, i) => new ExperimentMaterialItem($"{i + 1}. {p.Group}", p.Input,
                    $"Разрешено={p.Allowed}; этап={p.Stage}; пауза={p.Paused}; намерение={p.RequestedAction}")).ToList()));
        }
        if (definition.Id == "day30")
        {
            materials = materials with { Plan = [.. Day30HybridBenchmark.Plan] };
            materials.Groups.Add(new("20 контрольных вопросов", "Синтетические данные. Последние три вопроса при отключённом маршруте.",
                Day30HybridBenchmark.Questions.Select(p => new ExperimentMaterialItem(p.Id, p.Text, $"{p.ExpectedRoute} · {p.ExpectedFact}")).ToList()));
        }
        if (definition.Id == "day29")
        {
            materials = materials with { Plan = [.. Day29OptimizationBenchmark.Plan] };
            materials.Groups.Add(new("Конфигурации", "По десять запросов на вариант", Day29OptimizationBenchmark.Variants.Select(v =>
                new ExperimentMaterialItem(v.Id, $"{v.Model} · {v.Window} · {v.Template}", Indexing.NumberedRevitAnswer.Prompt(v.Template))).ToList()));
            materials.Groups.Add(new("Контрольные вопросы", Indexing.RevitManualIndex.Source,
                Day22RagBenchmark.Questions.Select(p => new ExperimentMaterialItem(p.Id, p.Question, p.Expected)).ToList()));
        }
        if (definition.Id == "day28")
        {
            materials = materials with { Plan = [.. Day28LocalRagBenchmark.Plan] };
            materials.Groups.Add(new("10 контрольных вопросов и 5 ловушек", Indexing.RevitManualIndex.Source,
                Day28LocalRagBenchmark.Probes.Select(p => new ExperimentMaterialItem(p.Id, p.Question, p.Expected)).ToList()));
        }
        if (definition.Id == "day27")
        {
            materials = materials with { Plan = [.. Day27TelegramBenchmark.Plan] };
            materials.Groups.Add(new("Входные сообщения", "Локальная Qwen3.5 9B через llama.cpp. Контрольный транспорт Telegram.",
                [new("Первый обмен", Day27TelegramBenchmark.First, "4817"), new("Отмена и обрыв", Day27TelegramBenchmark.Long),
                 new("Продолжение диалога", Day27TelegramBenchmark.Recall, "4817")]));
        }
        if (definition.Id == "day26")
        {
            materials = materials with { Plan = [.. Day26HardwareBenchmark.Plan] };
            materials.Groups.Add(new("Запросы к моделям", "Повтор нужен для измерения скорости после загрузки модели.",
                [new("Первый запрос и повтор", Day26HardwareBenchmark.SimplePrompt, "Париж"),
                 new("Расчёт", Day26HardwareBenchmark.CalculationPrompt, "16")]));
            materials.Groups.Add(new("История Лены", "К каждому фрагменту добавляем весь предыдущий рассказ. Предыдущие вопросы и ответы в следующий запрос не входят.",
                Day26Story.Parts.Select(p => new ExperimentMaterialItem(p.Title, $"{p.Text}\n\n{p.Question} {Day26Story.Instruction}", p.Answer)).ToList()));
            materials.Groups.Add(new("Проверка предела", "Четыре копии рассказа до последней прочитанной главы и один вопрос.",
                [new("Запрос за пределами окна", $"{Day26Story.LimitQuestion} {Day26Story.Instruction}", "Отказ по длине текста")]));
        }
        if (CourseAssignments.Find(definition.Id) is { } assignment)
            materials = materials with { Title = assignment.Title, Assignment = assignment.Text,
                AssignmentSource = $"{CourseAssignments.Snapshot.Source} · День {assignment.Day} · полный текст от {CourseAssignments.Snapshot.ReadOn} · SHA256 {assignment.Sha256}" };
        return materials;
    }
}
