using System;

namespace Parley.Core.Codex
{
    public interface ICodexTemporaryHome : IAsyncDisposable
    {
        string DirectoryPath { get; }
    }
}
