using System;
using System.IO;

namespace Parley.Core
{
    public interface IStorageFileSystem : IFileSystem
    {
        StringComparison PathComparison { get; }

        string GetFullPath(string path);

        string NormalizeSystemAliases(string absolutePath);

        FileAttributes GetAttributes(string path);

        void CreateDirectory(string path);

        void MoveDirectory(string source, string destination);

        void DeleteDirectoryTree(string path);

        string ReadAllText(string path);

        void ReplaceFileAtomically(string path, ReadOnlyMemory<byte> content);

        void DeleteFile(string path);
    }
}
