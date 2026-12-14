using System.Diagnostics;
using System.Text;
using UniversalAI.Core;

namespace UniversalAI.Providers.Local;

public enum LocalTurnStatus { Completed, Busy, Cancelled, LoadFailed, Interrupted, ContextFull }
public sealed record LocalTurn(LocalTurnStatus Status, string Text, string? Detail = null,
    int? InputTokens = null, int? OutputTokens = null);

/// <summary>One CPU slot. Only a completed SSE stream commits an answer.</summary>
public sealed class LocalChatGeneration(string model, Func<CancellationToken, Task<LlamaServerProcess>> start,
    Func<IAIProvider, IAIProvider>? record = null, Action<string>? tracePacket = null)
{
    public const string Model = "Qwen3.5-9B-Q4_K_M";
    private int _busy;
    private readonly SemaphoreSlim _lease = new(1, 1);
    private LlamaServerProcess? _runner;
    private bool _keepWarm;
    private long _lastUse;
    public bool IsLoaded => Volatile.Read(ref _runner) != null;

    // The live bot starts this worker alongside polling. Isolated benchmarks keep per-turn ownership.
    public async Task KeepWarmAsync(TimeSpan idleTimeout, CancellationToken ct)
    {
        await _lease.WaitAsync(ct);
        _keepWarm = true;
        try
        {
            try
            {
                _runner = await start(ct);
                Console.WriteLine($"Telegram: Qwen загружена за {_runner.StartupMs / 1000:F1} с.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Telegram: ошибка предварительной загрузки ({ex.GetType().Name}). Повтор при запросе.");
            }
            finally { _lastUse = Stopwatch.GetTimestamp(); _lease.Release(); }

            var delay = idleTimeout;
            while (true)
            {
                await Task.Delay(delay, ct);
                await _lease.WaitAsync(ct);
                try
                {
                    delay = idleTimeout - Stopwatch.GetElapsedTime(_lastUse);
                    if (delay <= TimeSpan.Zero)
                    {
                        await UnloadAsync();
                        delay = idleTimeout;
                    }
                }
                finally { _lease.Release(); }
            }
        }
        finally
        {
            await _lease.WaitAsync();
            try { _keepWarm = false; await UnloadAsync(); }
            finally { _lease.Release(); }
        }
    }

    private async Task UnloadAsync()
    {
        var runner = Interlocked.Exchange(ref _runner, null);
        if (runner != null) await runner.DisposeAsync();
    }

    public static Task<LlamaServerProcess> StartModelAsync(string modelId, CancellationToken ct)
    {
        var files = LlamaRuntimeFiles.Find();
        return LlamaServerProcess.StartAsync(files.Executable, files.Weights(modelId), LlamaCppProvider.ContextWindow, ct, stopWithParent: true);
    }

    public async Task<LocalTurn> ReplyAsync(IReadOnlyList<ChatMessage> messages, Func<Task> loading,
        Func<string, Task> append, CancellationToken ct, Action<string>? requestTrace = null, Action<string>? responseTrace = null)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return new(LocalTurnStatus.Busy, "");
        var output = new StringBuilder();
        bool ready = false, acquired = false, completed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            await loading();
            await _lease.WaitAsync(ct);
            acquired = true;
            if (_runner?.HasExited == true) await UnloadAsync();
            var runner = _runner ??= await start(ct);
            ready = true;
            var stream = new LlamaStreamingProvider(runner, model, async chunk =>
            {
                output.Append(chunk);
                await append(chunk);
            }, responseTrace ?? tracePacket);
            var request = new ChatRequest { Model = model, Messages = [.. messages], ObserveHttpBody = requestTrace };
            var result = await (record?.Invoke(stream) ?? stream).SendMessageAsync(request, ct);
            completed = true;
            return new(LocalTurnStatus.Completed, result.Content, null, result.PromptTokens, result.CompletionTokens);
        }
        catch (LlamaContextFullException) { return new(LocalTurnStatus.ContextFull, "", "Превышено окно модели."); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return new(LocalTurnStatus.Cancelled, output.ToString()); }
        catch (Exception ex) when (!ready)
        {
            string reason = ex switch
            {
                OutOfMemoryException => "Не хватило оперативной памяти.",
                _ when ex.Message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase) => "Не хватило оперативной памяти.",
                _ when ex is FileNotFoundException || ex.Message.Contains("отсутствует", StringComparison.OrdinalIgnoreCase) =>
                    "Отсутствует файл модели или llama-server. Выполните Prepare-Day26Runtime.ps1 на компьютере бота.",
                _ => "Проверьте рантайм llama.cpp и доступную RAM на компьютере бота."
            };
            return new(LocalTurnStatus.LoadFailed, "", reason);
        }
        catch (Exception ex) { return new(LocalTurnStatus.Interrupted, output.ToString(), ex.Message); }
        finally
        {
            try
            {
                if (acquired && (!_keepWarm || !completed)) await UnloadAsync();
            }
            finally
            {
                if (acquired) { _lastUse = Stopwatch.GetTimestamp(); _lease.Release(); }
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}
