namespace Examen.Cli;

public sealed class CliUsageException : Exception
{
    public CliUsageException(string message)
        : base(message)
    {
    }
}

public sealed class ParsedCommand
{
    private readonly Dictionary<string, List<string>> _options;
    private readonly HashSet<string> _flags;

    public ParsedCommand(
        string name,
        Dictionary<string, List<string>> options,
        HashSet<string> flags)
    {
        Name = name;
        _options = options;
        _flags = flags;
    }

    public string Name { get; }

    public bool HasFlag(string flagName) => _flags.Contains(flagName);

    public string GetRequiredOption(string optionName)
    {
        var value = GetOptionalOption(optionName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new CliUsageException($"Missing required option '--{optionName}' for command '{Name}'.");
        }

        return value;
    }

    public string? GetOptionalOption(string optionName)
    {
        if (!_options.TryGetValue(optionName, out var values) || values.Count == 0)
        {
            return null;
        }

        if (values.Count > 1)
        {
            throw new CliUsageException($"Option '--{optionName}' can only be specified once for command '{Name}'.");
        }

        return values[0];
    }

    public IReadOnlyList<string> GetOptionValues(string optionName)
    {
        return _options.TryGetValue(optionName, out var values)
            ? values.AsReadOnly()
            : [];
    }

    public int? GetOptionalPositiveInt(string optionName)
    {
        var raw = GetOptionalOption(optionName);
        if (raw is null)
        {
            return null;
        }

        if (!int.TryParse(raw, out var parsed) || parsed < 1)
        {
            throw new CliUsageException($"Option '--{optionName}' must be a positive integer (got '{raw}').");
        }

        return parsed;
    }

    public void EnsureOnlyAllowed(
        IEnumerable<string> allowedOptions,
        IEnumerable<string>? allowedFlags = null)
    {
        var allowedOptionSet = new HashSet<string>(allowedOptions, StringComparer.OrdinalIgnoreCase);
        var allowedFlagSet = new HashSet<string>(allowedFlags ?? [], StringComparer.OrdinalIgnoreCase);

        var unknownOption = _options.Keys.FirstOrDefault(option => !allowedOptionSet.Contains(option));
        if (unknownOption is not null)
        {
            throw new CliUsageException($"Unknown option '--{unknownOption}' for command '{Name}'.");
        }

        var unknownFlag = _flags.FirstOrDefault(flag => !allowedFlagSet.Contains(flag));
        if (unknownFlag is not null)
        {
            throw new CliUsageException($"Unknown flag '--{unknownFlag}' for command '{Name}'.");
        }
    }
}

public static class CliArgumentParser
{
    private static readonly HashSet<string> KnownBooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "stub",
        "skip-review",
        "no-worktree",
        "allow-protected-paths",
        "stat",
        "merge",
        "return-to-spec",
        "discard-worktree",
        "no-adr",
        "force",
        "help",
        "json",
        "with-mcp",
        "version"
    };

    public static ParsedCommand Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0 || IsHelpCommand(args[0].Trim()))
        {
            return CreateHelpCommand();
        }

        var first = args[0].Trim();
        if (IsVersionCommand(first))
        {
            return CreateVersionCommand();
        }

        if (first.StartsWith('-'))
        {
            throw new CliUsageException($"Expected a subcommand first, got '{first}'. Run with '--help' for usage.");
        }

        var commandName = first.ToLowerInvariant();
        var options = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var index = 1;
        while (index < args.Length)
        {
            index = ParseNextArgument(args, index, commandName, options, flags);
        }

        return new ParsedCommand(commandName, options, flags);
    }

    private static bool IsHelpCommand(string token) => token is "-h" or "--help" or "help";

    private static bool IsVersionCommand(string token) => token is "-v" or "--version";

    private static ParsedCommand CreateHelpCommand() =>
        new(
            "help",
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static ParsedCommand CreateVersionCommand() =>
        new(
            "version",
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static int ParseNextArgument(
        string[] args,
        int index,
        string commandName,
        Dictionary<string, List<string>> options,
        HashSet<string> flags)
    {
        var token = args[index];
        if (token is "-h" or "--help")
        {
            flags.Add("help");
            return index + 1;
        }

        if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length <= 2)
        {
            throw new CliUsageException($"Unexpected argument '{token}' for command '{commandName}'. Use '--option value' syntax.");
        }

        var body = token[2..];
        var equalsIndex = body.IndexOf('=');
        if (equalsIndex >= 0)
        {
            ParseInlineOption(token, body, equalsIndex, options, flags);
            return index + 1;
        }

        if (KnownBooleanFlags.Contains(body))
        {
            flags.Add(body);
            return index + 1;
        }

        ParseSeparateOptionValue(args, index, body, options);
        return index + 2;
    }

    private static void ParseInlineOption(
        string token,
        string body,
        int equalsIndex,
        Dictionary<string, List<string>> options,
        HashSet<string> flags)
    {
        var key = body[..equalsIndex].Trim();
        var value = body[(equalsIndex + 1)..];
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new CliUsageException($"Malformed option '{token}'.");
        }

        if (!KnownBooleanFlags.Contains(key))
        {
            AddOption(options, key, value);
            return;
        }

        if (!bool.TryParse(value, out var boolVal))
        {
            throw new CliUsageException($"Flag '--{key}' does not accept value '{value}'.");
        }

        if (boolVal)
        {
            flags.Add(key);
        }
    }

    private static void ParseSeparateOptionValue(
        string[] args,
        int optionIndex,
        string optionKey,
        Dictionary<string, List<string>> options)
    {
        if (optionIndex + 1 >= args.Length)
        {
            throw new CliUsageException($"Option '--{optionKey}' requires a value.");
        }

        var nextToken = args[optionIndex + 1];
        if (nextToken.StartsWith("--", StringComparison.Ordinal))
        {
            throw new CliUsageException($"Option '--{optionKey}' requires a value (got '{nextToken}').");
        }

        AddOption(options, optionKey, nextToken);
    }

    private static void AddOption(Dictionary<string, List<string>> options, string key, string value)
    {
        if (!options.TryGetValue(key, out var list))
        {
            list = [];
            options[key] = list;
        }

        list.Add(value);
    }
}
