using System;
using System.IO;
using System.Text;

namespace Parley.Core
{
    internal sealed class ProjectSessionLeaseFiles
    {
        private readonly string _projectDirectory;
        private readonly string _activePath;
        private readonly IStorageFileSystem _fileSystem;
        private readonly Guid? _sessionId;

        public string DirectoryPath { get; }

        public string GatePath { get; }

        public string TurnLockPath { get; }

        public ProjectSessionLeaseFiles(string projectRoot, IStorageFileSystem fileSystem)
            : this(Path.Combine(projectRoot, ".parley"), fileSystem, null)
        {
        }

        private ProjectSessionLeaseFiles(string projectDirectory, IStorageFileSystem fileSystem, Guid? sessionId)
        {
            _projectDirectory = projectDirectory;
            _fileSystem = fileSystem;
            _sessionId = sessionId;
            DirectoryPath = sessionId is Guid id ? SessionDirectory(id) : projectDirectory;
            GatePath = Path.Combine(DirectoryPath, "session.lock");
            TurnLockPath = Path.Combine(DirectoryPath, "turn.lock");
            _activePath = Path.Combine(DirectoryPath, "active-session");
        }

        public ProjectSessionLeaseFiles ForSession(Guid sessionId) =>
            new(_projectDirectory, _fileSystem, sessionId);

        public SessionLeaseInfo? Read()
        {
            if (_sessionId is Guid sessionId)
            {
                try
                {
                    return ReadSession(sessionId);
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
            }

            string active;
            try
            {
                active = _fileSystem.ReadAllText(_activePath);
            }
            catch (FileNotFoundException)
            {
                return null;
            }

            return ReadSession(ParseId(active));
        }

        public void Publish(SessionLeaseInfo lease, SessionLeaseInfo? previous)
        {
            var path = LeasePath(lease.SessionId);
            ReplaceText(path, lease.Generation);
            if (_sessionId is null && previous?.SessionId != lease.SessionId)
            {
                ReplaceText(_activePath, lease.SessionId);
            }
        }

        public void Clear(SessionLeaseInfo lease)
        {
            if (_sessionId is null)
            {
                _fileSystem.DeleteFile(_activePath);
            }

            var path = LeasePath(lease.SessionId);
            _fileSystem.DeleteFile(path);
        }

        private SessionLeaseInfo ReadSession(Guid sessionId)
        {
            var path = LeasePath(sessionId);
            var generation = _fileSystem.ReadAllText(path);
            return new SessionLeaseInfo(sessionId, ParseId(generation));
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
            Path.Combine(_projectDirectory, "sessions", sessionId.ToString("D"));

        private static Guid ParseId(string value)
        {
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
            {
                throw new InvalidDataException("Invalid session lease identifier.");
            }

            return id;
        }

        private void ReplaceText(string path, Guid value)
        {
            var text = value.ToString("D");
            var bytes = Encoding.UTF8.GetBytes(text);
            _fileSystem.ReplaceFileAtomically(path, bytes);
        }
    }
}
