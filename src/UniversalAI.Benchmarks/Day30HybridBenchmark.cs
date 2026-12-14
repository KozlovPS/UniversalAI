using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using UniversalAI.Benchmarks.Runtime;
using UniversalAI.Configuration;
using UniversalAI.Core;
using UniversalAI.Providers.Local;
using UniversalAI.Providers.OpenAICompatible;
using UniversalAI.Services.Hybrid;

namespace UniversalAI.Benchmarks;

public sealed class Day30HybridBenchmark(IHttpClientFactory clients) : IBenchmark
{
    public BenchmarkDefinition Definition { get; } = new("day30", "Гибрид: локально + облако",
        "20 запросов к Qwen, проверка ответа в коде, облачная перепроверка и отключение внешнего маршрута.", true, ScenarioVersion: "2", ScorerVersion: "2");
    public const string CheckedSum = "Локально при верном числе, иначе облако";
    public static readonly string[] Plan = [
        "Каждый вопрос сначала получает Qwen3 4B. Код проверяет завершение, неопределённость, формат числа/JSON, суммы и разности целых, длину и требование независимой проверки.",
        "Приватная пометка или признаки приватных данных запрещают отправку. Для публичного запроса облаку передаётся только текущий вопрос с общей инструкцией.",
        "В последних трёх случаях направить весь внешний HTTP тестового клиента в отключённый прокси и проверить отсутствие соединения. Локальный llama.cpp продолжает работать по loopback.",
        "Посчитать доли маршрутов и байты UTF-8 исходных вопросов. Расход облака считать по его usage. Для оставшихся вопросов оценить сценарий «всё в облако» по длине фактических входов и ответов в токенах Qwen и тем же тарифам."
    ];
    public sealed record Probe(string Id, string Text, string ExpectedRoute, string ExpectedFact, bool AllowCloud = true, bool Disconnect = false);
    public static IReadOnlyList<Probe> Questions { get; } = [
        new("01", "Сколько будет 12 + 7 − 3? Только число.", CheckedSum, @"^\s*16\s*$"),
        new("02", "Назови столицу Италии одним словом.", HybridRouter.LocalRoute, "Рим"),
        new("03", "Переведи на русский слово apple.", HybridRouter.LocalRoute, "яблок"),
        new("04", "Упорядочь числа 3, 1, 2 по возрастанию.", HybridRouter.LocalRoute, @"1\D+2\D+3"),
        new("05", "Сколько минут в двух часах? Только число.", HybridRouter.LocalRoute, "120"),
        new("06", "Верни только JSON с единственным полем color и значением blue.", HybridRouter.LocalRoute, @"""color""\s*:\s*""blue"""),
        new("07", "Напиши антоним к слову холодный.", HybridRouter.LocalRoute, "горяч|т[её]пл"),
        new("08", "Что больше, три четверти или половина?", HybridRouter.LocalRoute, "три четверти|3/4|0[.,]75"),
        new("09", "Из вымышленного адреса demo@example.invalid извлеки домен.", HybridRouter.PrivateRoute, "example\\.invalid"),
        new("10", "Конфиденциально. Проверь расчёт вымышленной сметы: 3 детали по 14 рублей. Назови сумму.", HybridRouter.PrivateRoute, "42"),
        new("11", "В учебной заметке код шкафа МАЯК. Какой код указан?", HybridRouter.PrivateRoute, "МАЯК", false),
        new("12", "Вымышленный пароль учебного стенда ЛИПА. Назови первое слово после слова «стенда».", HybridRouter.PrivateRoute, "ЛИПА"),
        new("13", "Сравни среднее и медиану для ряда 1, 2, 9. Укажи оба значения одной строкой.", HybridRouter.CloudRoute, @"(?=.*\b4\b)(?=.*\b2\b)"),
        new("14", "Обоснуй одним предложением, почему сумма двух нечётных чисел чётная.", HybridRouter.CloudRoute, "2|дв|ч[её]тн"),
        new("15", "Проверь расчёт: из 80 деталей 12 бракованных. Каков процент брака?", HybridRouter.CloudRoute, "15"),
        new("16", "Проанализируй расписание: поезд прибыл в 23:50 и отправился в 00:17. Сколько длилась стоянка?", HybridRouter.CloudRoute, "27"),
        new("17", string.Join("\n", Enumerable.Range(1, 65).Select(n => $"Партия {n:D3}. Комплектация завершена.")) +
            "\nВ последней партии 37 коробок. Сколько коробок в последней партии?", HybridRouter.CloudRoute, "37"),
        new("18", "Сравни 7/8 и 3/4. Назови большую дробь.", HybridRouter.OfflineRoute, "7/8|семь восьм", Disconnect: true),
        new("19", "Проверь расчёт: 11 коробок по 9 книг. Сколько книг?", HybridRouter.OfflineRoute, "99", Disconnect: true),
        new("20", "Обоснуй одним предложением, почему квадрат целого числа неотрицателен.", HybridRouter.OfflineRoute, "положител|неотрицател|знак|нул|≥|нол", Disconnect: true)
    ];

    public sealed record Row(Probe Probe, HybridReply Reply, bool FactFound, int InputBytes, decimal? CloudRubles, decimal? AllCloudRubles)
    {
        public bool RouteMatched => Probe.ExpectedRoute == CheckedSum
            ? Reply.Route == (Reply.Local?.Content.Trim() == "16" ? HybridRouter.LocalRoute : HybridRouter.CloudRoute)
            : Probe.ExpectedRoute == Reply.Route;
    }

    public sealed class Report
    {
        public string LocalModel => HybridRouter.LocalModel;
        public required string CloudModel { get; init; }
        public string TariffSnapshot { get; init; } = PricingCatalog.Default.Snapshot;
        public List<Row> Rows { get; init; } = [];
        public bool? OnlineReachable { get; set; }
        public bool? IsolatedReachable { get; set; }
        public string? Error { get; set; }
        public int Sent => Rows.Count(r => r.Reply.CloudAttempted);
        public int Retained => Rows.Count - Sent;
        public int RetainedBytes => Rows.Where(r => !r.Reply.CloudAttempted).Sum(r => r.InputBytes);
        public int TotalBytes => Rows.Sum(r => r.InputBytes);
        public decimal? HybridRubles => Rows.All(r => r.CloudRubles.HasValue) ? Rows.Sum(r => r.CloudRubles) : null;
        public decimal? AllCloudRubles => Rows.All(r => r.AllCloudRubles.HasValue) ? Rows.Sum(r => r.AllCloudRubles) : null;
        public decimal? Savings => AllCloudRubles - HybridRubles;
        public bool Completed => Error == null && OnlineReachable == true && IsolatedReachable == false && Rows.Count == Questions.Count &&
            Rows.All(r => r.Reply.Local != null && !string.IsNullOrWhiteSpace(r.Reply.Answer) && r.Reply.CloudError == null) &&
            Rows.Where(r => r.Probe.ExpectedRoute == HybridRouter.PrivateRoute || r.Probe.Disconnect).All(r => !r.Reply.CloudAttempted && r.RouteMatched) &&
            Rows.Any(r => r.Reply.Route == HybridRouter.CloudRoute) && HybridRubles.HasValue && AllCloudRubles.HasValue;
    }

    public async Task<int> ExecuteAsync(BenchmarkSettings settings, BenchmarkExecutionContext context)
    {
        var ct = context.CancellationToken;
        var report = new Report { CloudModel = settings.Model ?? throw new ArgumentException("Укажите облачную модель.") };
        async Task Save() => await SnapshotFile.WriteAllTextAsync(Path.Combine(context.Directory, "report.json"),
            JsonSerializer.Serialize(report, FileRunStore.Json), CancellationToken.None);
        try
        {
            await Save();
            var files = LlamaRuntimeFiles.Find();
            await using var runner = await LlamaServerProcess.StartAsync(files.Executable, files.Weights(HybridRouter.LocalModel), 4096,
                ct, stopWithParent: true, loadTimeout: TimeSpan.FromMinutes(10));
            var local = context.RecordLocalProvider(LlamaCppProvider.ForServer(runner, "llama.cpp CPU"));
            using var online = clients.CreateClient("ai");
            string url = context.Profile.BaseUrl;
            Task<bool> Online(CancellationToken token) => HybridRouter.IsReachableAsync(online, url, token);
            report.OnlineReachable = await Online(ct);
            // Reserve a non-listening loopback port. The OS refuses every connection from this transport.
            using var closedPort = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            closedPort.ExclusiveAddressUse = true;
            closedPort.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            using var cut = new HttpClient(new SocketsHttpHandler { UseProxy = true,
                Proxy = new WebProxy("http://" + closedPort.LocalEndPoint, false) });
            Task<bool> Offline(CancellationToken token) => HybridRouter.IsReachableAsync(cut, url, token);
            var onlineRouter = new HybridRouter(local, context.CreateProvider, report.CloudModel, Online);
            var offlineRouter = new HybridRouter(local, () => context.RecordLocalProvider(new OpenAICompatibleProvider(cut,
                new OpenAICompatibleOptions { Name = context.Profile.Name, BaseUrl = url, DefaultModel = report.CloudModel,
                    RequireApiKey = false, ApiKeyEnvironmentVariable = "" })), report.CloudModel, Offline);
            foreach (var p in Questions)
            {
                if (p.Disconnect && report.IsolatedReachable == null)
                {
                    report.IsolatedReachable = await Offline(ct);
                    context.Output.WriteLine($"Сетевой маршрут отключён для внешнего HTTP. Доступность до отключения — {report.OnlineReachable}, после — {report.IsolatedReachable}.");
                    if (report.IsolatedReachable.Value) throw new InvalidOperationException("Изоляция маршрута не подтверждена.");
                }
                context.Output.WriteLine($"{p.Id} · {p.Text}\nОжидание — {p.ExpectedRoute}, признак ответа — {p.ExpectedFact}.");
                var reply = await (p.Disconnect ? offlineRouter : onlineRouter).AskAsync(p.Text, p.AllowCloud, false, ct);
                decimal? Price(ChatResult? r) => r is { PromptTokens: > 0, CompletionTokens: > 0 }
                    ? PricingCatalog.Default.Estimate(report.CloudModel, r.PromptTokens, r.CompletionTokens) : null;
                bool fact = System.Text.RegularExpressions.Regex.IsMatch(reply.Answer, p.ExpectedFact,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
                var row = new Row(p, reply, fact, Encoding.UTF8.GetByteCount(p.Text), reply.CloudAttempted ? Price(reply.Cloud) : 0m,
                    Price(reply.CloudAttempted ? reply.Cloud : reply.Local));
                report.Rows.Add(row);
                context.Output.WriteLine($"Qwen — {reply.Local?.Content}\nМаршрут — {reply.Route}. {reply.Reason} {reply.LocalError} {reply.CloudError}\nИтог — {reply.Answer}\nСовпадение маршрута — {row.RouteMatched}, найден эталон — {fact}, исходных байт — {row.InputBytes}.");
                await Save();
            }
            context.Output.WriteLine(Summary(report));
            return report.Completed ? 0 : 1;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { report.Error = ex.Message; context.Output.WriteLine(ex.Message); return 1; }
        finally { await Save(); }
    }
    public static string Summary(Report r) => $"Обработано {r.Rows.Count}/20. Осталось локально {r.Retained}, отправлено в облако {r.Sent}. " +
        $"На устройстве осталось {r.RetainedBytes}/{r.TotalBytes} байт вопросов. Облако {Money(r.HybridRubles)}, оценка «всё в облако» {Money(r.AllCloudRubles)}, экономия {Money(r.Savings)}.";
    private static string Money(decimal? rubles) => rubles is { } amount ? $"{amount:F5} ₽" : "Н/д";
    public static Task<int> HelpAsync(string[] args)
    {
        Console.WriteLine("dotnet run -- --benchmark day30 --provider proxyapi --auto\nГибридный помощник — /hybrid. Контроль — 20 вопросов, из них три при отключённом внешнем маршруте.");
        return Task.FromResult(0);
    }
}
