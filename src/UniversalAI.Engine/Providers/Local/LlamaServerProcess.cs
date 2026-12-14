using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace UniversalAI.Providers.Local;

/// <summary>One isolated CPU runner, one model, one context window.</summary>
public sealed class LlamaServerProcess : IAsyncDisposable
{
    private readonly Process _process;
    private SafeFileHandle? _job;
    public HttpClient Client { get; }
    private readonly Task<string> _stderr;
    private readonly Task _stdout;

    public string Model { get; }
    public int ProcessId => _process.Id;
    public bool HasExited => _process.HasExited;
    public long ModelBytes { get; }
    public int Window { get; }
    public static int Threads => Math.Min(8, Environment.ProcessorCount);
    public double StartupMs { get; private set; }
    public long PeakWorkingSetBytes { get { _process.Refresh(); return _process.PeakWorkingSet64; } }
    public long WorkingSetBytes
    {
        get
        {
            _process.Refresh();
            return _process.HasExited ? 0 : _process.WorkingSet64;
        }
    }

    private LlamaServerProcess(Process process, HttpClient http, FileInfo weights, int window)
    {
        _process = process;
        Client = http;
        Model = Path.GetFileNameWithoutExtension(weights.Name);
        ModelBytes = weights.Length;
        Window = window;
        _stderr = process.StandardError.ReadToEndAsync();
        _stdout = process.StandardOutput.ReadToEndAsync();
    }

    public static async Task<LlamaServerProcess> StartAsync(string executable, FileInfo weights, int window, CancellationToken ct,
        bool stopWithParent = false, TimeSpan? loadTimeout = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string key = Guid.NewGuid().ToString("N");
        foreach (string value in new[] { "-m", weights.FullName, "--alias", Path.GetFileNameWithoutExtension(weights.Name),
            "--host", "127.0.0.1", "--port", port.ToString(), "--api-key", key, "-np", "1",
            "-ngl", "0", "-t", Threads.ToString(), "-c", window.ToString(), "--reasoning", "off", "--no-context-shift", "--offline" })
            start.ArgumentList.Add(value);
        var clock = Stopwatch.StartNew();
        var process = Process.Start(start) ?? throw new IOException("Не удалось запустить llama-server.");
        var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromMinutes(10)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var server = new LlamaServerProcess(process, http, weights, window);
        try
        {
            if (stopWithParent && OperatingSystem.IsWindows()) server._job = WindowsProcessJob.Attach(process);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(loadTimeout ?? TimeSpan.FromMinutes(2));
            while (true)
            {
                if (process.HasExited)
                {
                    string diagnostic = await server._stderr;
                    throw new IOException($"llama-server завершился с кодом {process.ExitCode}. {diagnostic[^Math.Min(1500, diagnostic.Length)..]}");
                }
                try
                {
                    using var ready = await http.GetAsync("health", timeout.Token);
                    if (ready.IsSuccessStatusCode)
                    {
                        using var description = await http.GetAsync("v1/models", timeout.Token);
                        description.EnsureSuccessStatusCode();
                        using var models = JsonDocument.Parse(await description.Content.ReadAsStringAsync(timeout.Token));
                        if (models.RootElement.GetProperty("data").EnumerateArray().Any(m =>
                            m.GetProperty("id").GetString() == server.Model)) break;
                    }
                }
                catch (HttpRequestException) { /* Socket is not listening yet. */ }
                await Task.Delay(50, timeout.Token);
            }
            server.StartupMs = clock.Elapsed.TotalMilliseconds;
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public void Stop()
    {
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try
        {
            Stop();
            await _process.WaitForExitAsync();
            await Task.WhenAll(_stdout, _stderr);
        }
        finally { _job?.Dispose(); _process.Dispose(); }
    }
}
