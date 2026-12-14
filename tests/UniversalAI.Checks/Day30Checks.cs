using UniversalAI.Benchmarks;
using UniversalAI.Core;
using UniversalAI.Core.Capabilities;
using UniversalAI.Providers;
using UniversalAI.Services.Hybrid;

internal static class Day30Checks
{
    public static async Task RunAsync()
    {
        var local = new Stub();
        var cloud = new Stub();
        bool available = true;
        int checks = 0;
        var router = new HybridRouter(local, () => cloud, "cloud", _ => { checks++; return Task.FromResult(available); });
        async Task<HybridReply> Ask(string question, bool allow = true, bool offline = false) =>
            await router.AskAsync(question, allow, offline, default);
        Require((await Ask("Сколько будет два плюс два?")).Route == HybridRouter.LocalRoute, "простой запрос локален");
        foreach (var question in new[] { "Обоснуй ответ для demo@example.invalid", "Сравни числа. Пароль учебный.", "Проверь расчёт для +7 (999) 555-23-23." })
            Require((await Ask(question)).Route == HybridRouter.PrivateRoute, "приватный текст блокирует облако");
        Require((await Ask("Сравни дроби", false)).Route == HybridRouter.PrivateRoute &&
            (await Ask("Сравни дроби", offline: true)).Route == HybridRouter.OfflineRoute && checks == 0 && cloud.Requests.Count == 0,
            "при приватной пометке и явном офлайне сеть не проверяется");
        var reviewed = await Ask("Верни только JSON");
        Require(reviewed.Route == HybridRouter.CloudRoute && reviewed.Local?.Content == local.Text &&
            cloud.Requests.Single().Messages.Select(m => m.Content).SequenceEqual([HybridRouter.SystemPrompt, "Верни только JSON"]) &&
            local.Requests.Last().Model == HybridRouter.LocalModel, "ошибка формата запускает облако только с текущим вопросом");
        available = false;
        var lost = await Ask(new string('а', 1800));
        Require(lost.Route == HybridRouter.OfflineRoute && !lost.CloudAttempted && lost.Answer == local.Text, "при потере сети длинный вопрос получает локальный ответ");
        available = true; cloud.Fail = true;
        var failed = await Ask("Проверь расчёт");
        Require(failed.Route == HybridRouter.CloudFailed && failed.CloudAttempted && failed.CloudError != null && failed.Answer == local.Text,
            "ошибка после отправки сохраняет Qwen и считается попыткой передачи");
        local.Text = "26"; cloud.Fail = false;
        Require((await Ask("Сколько будет 12 + 7 − 3? Только число.")).Route == HybridRouter.CloudRoute,
            "число с неверным значением требует облачной проверки");
        local.Text = "16";
        Require((await Ask("Сколько будет 12 + 7 − 3? Только число.")).Route == HybridRouter.LocalRoute,
            "корректный результат суммы и разности остаётся локальным");
        Require(Day30HybridBenchmark.Questions.Count == 20 && Day30HybridBenchmark.Questions.Count(p => p.Disconnect) == 3,
            "полный пакет содержит 20 вопросов и три сетевых отказа");
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException("Day30: " + detail);
        Console.WriteLine("OK: Day30: " + detail);
    }

    private sealed class Stub : IAIProvider
    {
        public string Name => "test";
        public ProviderCapabilities Capabilities { get; } = new();
        public List<ChatRequest> Requests { get; } = [];
        public string Text { get; set; } = "4 рубля";
        public bool Fail { get; set; }
        public Task<ChatResult> SendMessageAsync(ChatRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Fail) throw new HttpRequestException("test");
            return Task.FromResult(new ChatResult { Content = Text, FinishReason = "stop" });
        }
        public IAsyncEnumerable<string> StreamMessageAsync(ChatRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
