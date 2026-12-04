using System;
using System.IO;
using System.Text;

namespace Parley.Core
{
    internal sealed class ProjectSessionLeaseFiles
    {
        private readonly string _activePath;

        public string DirectoryPath { get; }

        public string GatePath { get; }

        public string TurnLockPath { get; }

        public ProjectSessionLeaseFiles(string projectRoot)
        {
            DirectoryPath = Path.Combine(projectRoot, ".parley");
            GatePath = Path.Combine(DirectoryPath, "session.lock");
            TurnLockPath = Path.Combine(DirectoryPath, "turn.lock");
            _activePath = Path.Combine(DirectoryPath, "active-session");
        }

        public SessionLeaseInfo? Read()
        {
            string active;
            try
            {
                active = File.ReadAllText(_activePath);
            }
            catch (FileNotFoundException)
            {
                return null;
            }

            var id = ParseId(active);
            var path = LeasePath(id);
            var generation = File.ReadAllText(path);
            return new SessionLeaseInfo(id, ParseId(generation));
        }

        public void Publish(SessionLeaseInfo lease, SessionLeaseInfo? previous)
        {
            var path = LeasePath(lease.SessionId);
            ReplaceText(path, lease.Generation);
            if (previous?.SessionId != lease.SessionId)
            {
                ReplaceText(_activePath, lease.SessionId);
            }
        }

        public void Clear(SessionLeaseInfo lease)
        {
            File.Delete(_activePath);
            var path = LeasePath(lease.SessionId);
            File.Delete(path);
        }

        public string OwnerPath(SessionLeaseInfo lease)
        {
            var directory = SessionDirectory(lease.SessionId);
            return Path.Combine(directory, $"owner-{lease.Generation:D}.lock");
        }

        private string LeasePath(Guid sessionId)
        {
            var directory = SessionDirectory(sessionId);
            return Path.Combine(directory, "lease");
        }

        private string SessionDirectory(Guid sessionId) =>
            Path.Combine(DirectoryPath, "sessions", sessionId.ToString("D"));

        private static Guid ParseId(string value)
        {
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
            {
                throw new InvalidDataException("Invalid session lease identifier.");
            }

            return id;
        }

        private static void ReplaceText(string path, Guid value)
        {
            var temporary = path + ".pending";
            try
            {
                var bytes = Encoding.UTF8.GetBytes(value.ToString("D"));
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
