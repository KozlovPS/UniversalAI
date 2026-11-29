using System.Diagnostics;
using System.Net.Http.Json;
using UniversalAI.Benchmarks.Reporting;
using UniversalAI.Benchmarks.Runtime;

namespace UniversalAI.Benchmarks;

/// <summary>A Web child owned by one benchmark, with its own data directory and loopback port.</summary>
internal sealed class Day18WebHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly HttpClient _http;
    private readonly Task _stdout;
    private readonly Task _stderr;

    private Day18WebHost(Process process, Uri address, Task stdout, Task stderr)
    {
        _process = process;
        _stdout = stdout;
        _stderr = stderr;
        _http = new(new HttpClientHandler { UseProxy = false }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
    }

    public int ProcessId => _process.Id;

    public static async Task<Day18WebHost> StartAsync(string directory, string logPath, CancellationToken ct)
    {
        string assembly = FindWebAssembly();
        string dotnet = ResolveDotnet();
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(assembly)!
        };
        foreach (string argument in new[] { assembly, "--report-benchmark-host", directory,
            "--urls", "http://127.0.0.1:0", "--Logging:LogLevel:Microsoft.Hosting.Lifetime", "Information" })
            start.ArgumentList.Add(argument);
        foreach (string key in start.Environment.Keys.Where(key => key.StartsWith("UNIVERSALAI_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["UNIVERSALAI_DATA_DIR"] = Path.Combine(directory, "web-data");
        start.Environment["UNIVERSALAI_SERVER_TOKEN"] = "";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";

        var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить контрольный Web.");
        var listening = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stdout = CaptureAsync(process.StandardOutput, logPath, listening);
        Task stderr = CaptureAsync(process.StandardError, logPath + ".stderr");
        try
        {
            Task exited = process.WaitForExitAsync(ct);
            Task first = await Task.WhenAny(listening.Task, exited).WaitAsync(TimeSpan.FromSeconds(20), ct);
            ct.ThrowIfCancellationRequested();
            if (first == exited)
                throw new InvalidOperationException($"Контрольный Web завершился с кодом {process.ExitCode}. См. {Path.GetFileName(logPath)}.");
            return new Day18WebHost(process, await listening.Task, stdout, stderr);
        }
        catch
        {
            await StopAsync(process, stdout, stderr);
            throw;
        }
    }

    public async Task<ReportDashboard> ReadAsync(CancellationToken ct) =>
        await _http.GetFromJsonAsync<ReportDashboard>("/api/reports", FileRunStore.Json, ct)
        ?? throw new InvalidDataException("Пустой снимок планировщика.");

    public async Task ConfigureAsync(ReportSettings settings, CancellationToken ct)
    {
        using var response = await _http.PutAsJsonAsync("/api/reports/settings", settings, FileRunStore.Json, ct);
        response.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await StopAsync(_process, _stdout, _stderr);
    }

    private static async Task StopAsync(Process process, Task stdout, Task stderr)
    {
        try
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { process.Dispose(); }
    }

    private static async Task CaptureAsync(StreamReader reader, string path, TaskCompletionSource<Uri>? listening = null)
    {
        await using var writer = new StreamWriter(path) { AutoFlush = true };
        while (await reader.ReadLineAsync() is { } line)
        {
            const string marker = "Now listening on: ";
            int position = line.IndexOf(marker, StringComparison.Ordinal);
            if (position >= 0 && Uri.TryCreate(line[(position + marker.Length)..].Trim(), UriKind.Absolute, out Uri? uri) &&
                uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.Port > 0)
                listening?.TrySetResult(uri);
            await writer.WriteLineAsync(line);
        }
    }

    private static string ResolveDotnet()
    {
        string? configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return Path.GetFullPath(configured);
        if (Environment.ProcessPath is { } process && Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return process;
        return "dotnet";
    }

    private static string FindWebAssembly()
    {
        string? configured = Environment.GetEnvironmentVariable("UNIVERSALAI_REPORT_BENCHMARK_WEB");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string path = Path.GetFullPath(configured);
            if (File.Exists(path) && Path.GetFileName(path).Equals("UniversalAI.Web.dll", StringComparison.OrdinalIgnoreCase)) return path;
            throw new FileNotFoundException("UNIVERSALAI_REPORT_BENCHMARK_WEB должен указывать на существующий UniversalAI.Web.dll.");
        }

        string current = Path.Combine(AppContext.BaseDirectory, "UniversalAI.Web.dll");
        if (File.Exists(current)) return current;

        var output = new DirectoryInfo(AppContext.BaseDirectory);
        string configuration = output.Name.StartsWith("net", StringComparison.Ordinal) ? output.Parent?.Name ?? "Debug" : output.Name;
        if (output.Parent?.Parent is { Name: "bin" } artifacts)
        {
            string sibling = Path.Combine(artifacts.FullName, "UniversalAI.Web", configuration, "UniversalAI.Web.dll");
            if (File.Exists(sibling)) return sibling;
        }
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (DirectoryInfo? parent = new(start); parent != null; parent = parent.Parent)
            {
                string framework = $"net{Environment.Version.Major}.0";
                string web = Path.Combine(parent.FullName, "src", "UniversalAI.Web", "bin", configuration, framework, "UniversalAI.Web.dll");
                if (File.Exists(web)) return web;
            }
        }
        throw new FileNotFoundException("Сборка UniversalAI.Web не найдена. Соберите решение или задайте UNIVERSALAI_REPORT_BENCHMARK_WEB.");
    }
}
