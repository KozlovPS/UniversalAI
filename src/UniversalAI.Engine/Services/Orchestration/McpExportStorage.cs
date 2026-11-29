namespace UniversalAI.Services.Orchestration;

public sealed class McpExportStorage(string rootDirectory)
{
    private const string Prefix = "report-";
    private const string Suffix = ".json";
    private const int IdLength = 32;
    private readonly string _rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

    public McpExportTarget CreateTarget()
    {
        string fileName = FileName(Guid.NewGuid());
        return new(fileName, fileName);
    }

    public string PathFor(string fileName)
    {
        if (!IsValidFileName(fileName))
            throw new ArgumentException("Укажите имя сводки из папки экспорта.", nameof(fileName));

        VerifyDirectory();
        string path = Path.Combine(_rootDirectory, fileName);
        VerifyNotLink(path);
        return path;
    }

    internal static bool IsValidFileName(string fileName) => fileName.Length == Prefix.Length + IdLength + Suffix.Length &&
        fileName.StartsWith(Prefix, StringComparison.Ordinal) && fileName.EndsWith(Suffix, StringComparison.Ordinal) &&
        Guid.TryParseExact(fileName.AsSpan(Prefix.Length, IdLength), "N", out var id) &&
        string.Equals(fileName, FileName(id), StringComparison.Ordinal);

    private static string FileName(Guid id) => $"{Prefix}{id:N}{Suffix}";

    public ValueTask<Stream?> OpenReadAsync(string fileName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string path = PathFor(fileName);
        try
        {
            Stream result = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return ValueTask.FromResult<Stream?>(result);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return ValueTask.FromResult<Stream?>(null);
        }
    }

    internal string PrepareDirectory()
    {
        VerifyDirectory();
        Directory.CreateDirectory(_rootDirectory);
        VerifyDirectory();
        return _rootDirectory;
    }

    private void VerifyDirectory()
    {
        for (DirectoryInfo? directory = new(_rootDirectory); directory != null; directory = directory.Parent)
            VerifyNotLink(directory.FullName);
    }

    private static void VerifyNotLink(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("Ссылки на файлы и папки экспорта не поддерживаются.");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // The export directory or the new report can be created on its first use.
        }
    }
}
