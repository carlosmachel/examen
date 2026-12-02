namespace Factory.Cli;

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

        foreach (var option in _options.Keys)
        {
            if (!allowedOptionSet.Contains(option))
            {
                throw new CliUsageException($"Unknown option '--{option}' for command '{Name}'.");
            }
        }

        foreach (var flag in _flags)
        {
            if (!allowedFlagSet.Contains(flag))
            {
                throw new CliUsageException($"Unknown flag '--{flag}' for command '{Name}'.");
            }
        }
    }
}

public static class CliArgumentParser
{
    private static readonly HashSet<string> KnownBooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "stub",
        "return-to-spec",
        "force",
        "help"
    };

    public static ParsedCommand Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return new ParsedCommand("help", new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var first = args[0].Trim();
        if (first is "-h" or "--help" or "help")
        {
            return new ParsedCommand("help", new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        if (first.StartsWith('-'))
        {
            throw new CliUsageException($"Expected a subcommand first, got '{first}'. Run with '--help' for usage.");
        }

        var commandName = first.ToLowerInvariant();
        var options = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token is "-h" or "--help")
            {
                flags.Add("help");
                continue;
            }

            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length <= 2)
            {
                throw new CliUsageException($"Unexpected argument '{token}' for command '{commandName}'. Use '--option value' syntax.");
            }

            var body = token[2..];
            var equalsIndex = body.IndexOf('=');
            if (equalsIndex >= 0)
            {
                var key = body[..equalsIndex].Trim();
                var value = body[(equalsIndex + 1)..];
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new CliUsageException($"Malformed option '{token}'.");
                }

                if (KnownBooleanFlags.Contains(key))
                {
                    if (bool.TryParse(value, out var boolVal))
                    {
                        if (boolVal)
                        {
                            flags.Add(key);
                        }

                        continue;
                    }

                    throw new CliUsageException($"Flag '--{key}' does not accept value '{value}'.");
                }

                AddOption(options, key, value);
                continue;
            }

            if (KnownBooleanFlags.Contains(body))
            {
                flags.Add(body);
                continue;
            }

            if (i + 1 >= args.Length)
            {
                throw new CliUsageException($"Option '--{body}' requires a value.");
            }

            var nextToken = args[++i];
            if (nextToken.StartsWith("--", StringComparison.Ordinal))
            {
                throw new CliUsageException($"Option '--{body}' requires a value (got '{nextToken}').");
            }

            AddOption(options, body, nextToken);
        }

        return new ParsedCommand(commandName, options, flags);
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
