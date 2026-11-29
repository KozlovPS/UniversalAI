using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace UniversalAI.Services.Reports;

public sealed class ManualReportStore(string directory)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    private readonly string _directory = Path.GetFullPath(directory);

    public async Task<IReadOnlyList<SavedManualReport>> ListAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(_directory)) return [];
        List<SavedManualReport> reports = [];
        foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) &&
                await GetAsync(id, ct) is { } report)
                reports.Add(report);
        }
        return reports.OrderByDescending(report => report.CreatedAt).ThenByDescending(report => report.Id).ToArray();
    }

    public async Task<SavedManualReport?> GetAsync(Guid id, CancellationToken ct = default)
    {
        try
        {
            await using var file = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var report = await JsonSerializer.DeserializeAsync<SavedManualReport>(file, Json, ct);
            return report is { Summary: not null } && report.Id == id ? report
                : throw new InvalidDataException($"Файл сохранённой сводки {id:N} повреждён.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task<SavedManualReport?> FindLatestAsync(ManualReportPeriod period, CancellationToken ct = default) =>
        (await ListAsync(ct)).FirstOrDefault(report => report.Summary.Period == period);

    internal async Task SaveAsync(SavedManualReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_directory);
        string destination = PathFor(report.Id);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(file, report, Json, ct);
                await file.FlushAsync(ct);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Preserve the original failure. */ }
        }
    }

    private string PathFor(Guid id) => Path.Combine(_directory, $"{id:N}.json");
}
