using Parley.Core.Codex;

namespace Parley.ConsoleHost;

internal sealed class CodexTemporaryHome : ICodexTemporaryHome
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("parley-codex-");

    public string DirectoryPath => _directory.FullName;

    public ValueTask DisposeAsync()
    {
        _directory.Delete(recursive: true);
        return ValueTask.CompletedTask;
    }
}
