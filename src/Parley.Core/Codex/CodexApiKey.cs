namespace Parley.Core.Codex
{
    public sealed record CodexApiKey(string SecretName, ISecretStore Store, ICodexTemporaryHome Home);
}
