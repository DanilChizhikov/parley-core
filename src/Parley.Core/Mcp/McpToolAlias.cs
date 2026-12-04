using System;
using System.Security.Cryptography;
using System.Text;

namespace Parley.Core.Mcp
{
    internal static class McpToolAlias
    {
        internal static string Create(string server, string name)
        {
            var key = server + "\0" + name;
            var bytes = Encoding.UTF8.GetBytes(key);
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(bytes);
            var size = Math.Min(8, server.Length);
            var label = server.Substring(0, size);
            var hash = BitConverter.ToString(digest, 0, 15).Replace("-", "").ToLowerInvariant();
            return McpHub.ToolNamePrefix + label + "__" + hash;
        }
    }
}
