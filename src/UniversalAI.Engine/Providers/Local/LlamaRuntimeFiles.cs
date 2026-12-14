using UniversalAI.Configuration;

namespace UniversalAI.Providers.Local;

public sealed record LlamaRuntimeFiles(string DirectoryPath, string Executable)
{
    public const string RuntimeVariable = "UNIVERSALAI_DAY26_RUNTIME";

    public static LlamaRuntimeFiles Find()
    {
        string? root = Environment.GetEnvironmentVariable(RuntimeVariable);
        if (string.IsNullOrWhiteSpace(root) && AppPaths.FindSolutionDirectory() is { } solution)
            root = Path.Combine(solution, ".local", "day26-runtime");
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException($"Укажите каталог подготовленных файлов через {RuntimeVariable}.");
        root = Path.GetFullPath(root);
        string bin = Path.Combine(root, "bin");
        string? executable = Directory.Exists(bin) ? Directory.EnumerateFiles(bin,
            OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server", SearchOption.AllDirectories).SingleOrDefault() : null;
        if (executable == null) throw new InvalidOperationException($"В {bin} отсутствует llama-server. Выполните scripts/Prepare-Day26Runtime.ps1.");
        return new(root, executable);
    }

    public FileInfo Weights(string model)
    {
        if (string.IsNullOrEmpty(model) || !char.IsAsciiLetterOrDigit(model[0]) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Для локального профиля укажите имя GGUF-файла без пути и расширения.");
        var file = new FileInfo(Path.Combine(DirectoryPath, model + ".gguf"));
        if (!file.Exists) throw new InvalidOperationException($"Отсутствует {file.Name}. Выполните scripts/Prepare-Day26Runtime.ps1.");
        return file;
    }
}
