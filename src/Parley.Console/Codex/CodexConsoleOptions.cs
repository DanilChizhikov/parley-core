using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class CodexConsoleOptions
{
    public string Executable { get; private set; } = "codex";
    public string Directory { get; private set; } = Environment.CurrentDirectory;
    public string? Model { get; private set; }
    public string? Resume { get; private set; }
    public string? KeyName { get; private set; }
    public bool Interactive { get; private set; }
    public PermissionMode Mode { get; private set; } = PermissionMode.Manual;
    public string Prompt { get; private set; } = string.Empty;

    public static CodexConsoleOptions Parse(string[] args)
    {
        var options = new CodexConsoleOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option == "--interactive")
            {
                options.Interactive = true;
                continue;
            }

            if (option == "--" || !option.StartsWith("--", StringComparison.Ordinal))
            {
                var start = option == "--" ? i + 1 : i;
                options.Prompt = string.Join(' ', args[start..]);
                return options;
            }

            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException("Missing Codex option value.");
            }

            options.Apply(option, args[i]);
        }

        return options;
    }

    private void Apply(string option, string value)
    {
        switch (option)
        {
            case "--cli":
                Executable = value;
                break;
            case "--cwd":
                Directory = Path.GetFullPath(value);
                break;
            case "--model":
                Model = value;
                break;
            case "--resume":
                Resume = value;
                break;
            case "--key-ref":
                KeyName = value;
                break;
            case "--mode":
                Mode = value switch
                {
                    "manual" => PermissionMode.Manual,
                    "accept-edits" => PermissionMode.AcceptEdits,
                    "plan" => PermissionMode.Plan,
                    _ => throw new ArgumentException("Unsupported Codex permission mode.")
                };
                break;
            default:
                throw new ArgumentException("Unsupported Codex option.");
        }
    }
}
