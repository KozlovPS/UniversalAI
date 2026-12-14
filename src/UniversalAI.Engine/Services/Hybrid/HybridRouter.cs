using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using UniversalAI.Core;
using UniversalAI.Providers;

namespace UniversalAI.Services.Hybrid;

public sealed record HybridReply(string Route, string Reason, ChatResult? Local, ChatResult? Cloud,
    bool CloudAttempted, string? LocalError = null, string? CloudError = null)
{
    public string Answer => Cloud?.Content ?? Local?.Content ?? "";
}

public sealed class HybridRouter(IAIProvider local, Func<IAIProvider> cloud, string cloudModel,
    Func<CancellationToken, Task<bool>> reachable)
{
    public const string LocalModel = "Qwen3-4B-Instruct-2507-Q4_K_M";
    public const string LocalRoute = "Локально", PrivateRoute = "Приватно", OfflineRoute = "Офлайн",
        CloudRoute = "Облако", CloudFailed = "Облако недоступно";
    public const string SystemPrompt = "Ответь по-русски кратко и точно. Соблюдай указанный формат.";
    private static readonly Regex Sensitive = new(
        @"[\w.+-]+@[\w.-]+\.\w{2,}|(?:\+7|\b8)[\s(-]*\d{3}[\s)\-]*\d{3}[\s-]*\d{2}[\s-]*\d{2}|\b(?:парол\w*|паспорт\w*|конфиденциал\w*|секрет\w*|приватн\w*|токен доступа|api[-_ ]?key|bearer\s+\S+|sk-[\w-]{8,})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Review = new(@"докажи|доказательств|повышенн\w* точност|с высокой точностью|сравни|обоснуй|проверь расч[её]т|проанализируй",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IntegerSum = new(@"^\s*(?:(?:сколько будет|вычисли)\s+)?(?<first>[0-9]+)(?:\s*(?<op>[+−-])\s*(?<term>[0-9]+))+\s*[?=.]?\s*(?:только число\.?)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsPrivate(string text) => Sensitive.IsMatch(text);

    public async Task<HybridReply> AskAsync(string text, bool allowCloud, bool offline, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        bool isPrivate = !allowCloud || IsPrivate(text);
        ChatResult? first = null;
        string? localError = null;
        try { first = await local.SendMessageAsync(Request(LocalModel, text), ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsProviderError(ex)) { localError = ex.GetType().Name; }
        ct.ThrowIfCancellationRequested();
        string? review = ReviewReason(text, first);
        if (offline || isPrivate)
            return new(offline ? OfflineRoute : PrivateRoute, (offline ? "Облако отключено." : "Приватный ввод.") + Detail(review), first, null, false, localError);
        if (review == null) return new(LocalRoute, "Локальный ответ прошёл проверку.", first, null, false);
        if (!await reachable(ct))
            return new(OfflineRoute, "Нет связи с облаком. " + review, first, null, false, localError);
        try
        {
            var answer = await cloud().SendMessageAsync(Request(cloudModel, text), ct);
            if (string.IsNullOrWhiteSpace(answer.Content))
                return new(CloudFailed, review + " Облако вернуло пустой ответ.", first, null, true, localError, "EmptyResponse");
            return new(CloudRoute, review, first, answer, true, localError);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsProviderError(ex))
        {
            return new(CloudFailed, review + " Облачный вызов не удался.", first, null, true, localError,
                ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name);
        }
    }

    private static bool IsProviderError(Exception ex) => ex is HttpRequestException or OperationCanceledException or
        InvalidOperationException or JsonException or IOException or ArgumentException or KeyNotFoundException;
    private static string Detail(string? review) => review == null ? "" : " Локальному ответу нужна проверка. " + review;
    private static ChatRequest Request(string model, string text) => new() { Model = model, Messages =
        [new() { Role = "system", Content = SystemPrompt }, new() { Role = "user", Content = text }] };

    private static string? ReviewReason(string text, ChatResult? result)
    {
        if (result == null || string.IsNullOrWhiteSpace(result.Content) || result.FinishReason == "length")
            return "Локальный ответ пуст или прерван.";
        if (text.Length >= 1800) return "Длинный ввод (от 1800 символов) требует независимой проверки.";
        if (Review.IsMatch(text)) return "Для сравнения, обоснования или точного расчёта нужна вторая модель.";
        if (result.Content.Contains("не знаю", StringComparison.OrdinalIgnoreCase) ||
            result.Content.Contains("недостаточно данных", StringComparison.OrdinalIgnoreCase))
            return "Локальная модель сообщила о недостатке сведений.";
        if (text.Contains("только JSON", StringComparison.OrdinalIgnoreCase))
        {
            try { using var json = JsonDocument.Parse(result.Content); }
            catch (JsonException) { return "Ответ не разбирается как JSON."; }
        }
        if (text.Contains("только число", StringComparison.OrdinalIgnoreCase) &&
            !Regex.IsMatch(result.Content.Trim(), @"^[+−-]?\d+(?:[.,]\d+)?$"))
            return "Ответ содержит текст помимо запрошенного числа.";
        var sum = IntegerSum.Match(text);
        if (sum.Success && text.Contains("только число", StringComparison.OrdinalIgnoreCase))
        {
            var value = BigInteger.Parse(sum.Groups["first"].Value, CultureInfo.InvariantCulture);
            var terms = sum.Groups["term"].Captures;
            for (int i = 0; i < terms.Count; i++)
            {
                var term = BigInteger.Parse(terms[i].Value, CultureInfo.InvariantCulture);
                value += sum.Groups["op"].Captures[i].Value == "+" ? term : -term;
            }
            if (!BigInteger.TryParse(result.Content.Trim().Replace('−', '-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual) || actual != value)
                return "Ответ расходится с независимым пересчётом выражения.";
        }
        return null;
    }

    // A HEAD request carries neither a prompt nor credentials. Any HTTP response proves connectivity.
    public static async Task<bool> IsReachableAsync(HttpClient client, string baseUrl, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        using var request = new HttpRequestMessage(HttpMethod.Head, baseUrl.TrimEnd('/') + "/models");
        try { using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); return true; }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException) { return false; }
    }
}
