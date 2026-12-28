using System.CommandLine;

namespace FabricTools.Cli;

/// <summary>
/// Removes disabled options before parsing: a slash after the dashes (<c>-/t value</c>, <c>--/target=value</c>,
/// <c>-/s</c>) turns the option off, so it and its value are dropped as if never typed. An unknown name is kept so
/// the parser reports it; tokens after <c>--</c> are never touched.
/// </summary>
public static class DisabledOptions
{
    public static string[] Strip(Command root, IReadOnlyList<string> argv)
    {
        var result = new List<string>(argv.Count);
        var path = new List<Command> { root };
        for (var i = 0; i < argv.Count; i++)
        {
            var token = argv[i];
            if (token == "--")
            {
                result.AddRange(argv.Skip(i));
                break;
            }

            if (DisabledName(token) is var (name, inlineValue) && Find(path, name) is { } disabled)
            {
                if (!inlineValue && TakesValue(disabled) && i + 1 < argv.Count)
                {
                    // Also the rest of an unquoted `a, b, c` value (rejoin only knows the enabled flag names).
                    i++;
                    while (i + 1 < argv.Count && argv[i].TrimEnd().EndsWith(',') && argv[i + 1] is [not '-', ..])
                    {
                        i++;
                    }
                }

                continue;
            }

            result.Add(token);
            if (token.StartsWith('-'))
            {
                // Copy an enabled option's value as-is so it is never mistaken for a subcommand.
                if (!token.Contains('=') && Find(path, token) is { } option && TakesValue(option) && i + 1 < argv.Count)
                {
                    result.Add(argv[++i]);
                }
            }
            else if (path[^1].Subcommands.FirstOrDefault(c => c.Name == token || c.Aliases.Contains(token)) is { } sub)
            {
                path.Add(sub);
            }
        }

        return [.. result];
    }

    /// <summary><c>-/t</c> → <c>-t</c>, <c>--/target=x</c> → <c>--target</c> (with an inline value); otherwise null.</summary>
    private static (string Name, bool InlineValue)? DisabledName(string token)
    {
        var dashes = token.StartsWith("--/", StringComparison.Ordinal) ? 2 : token.StartsWith("-/", StringComparison.Ordinal) ? 1 : 0;
        if (dashes == 0 || token.Length == dashes + 1)
        {
            return null;
        }

        var rest = token[(dashes + 1)..];
        var eq = rest.IndexOf('=');
        return (new string('-', dashes) + (eq < 0 ? rest : rest[..eq]), eq >= 0);
    }

    /// <summary>Options of the current command, then those of its ancestors.</summary>
    private static Option? Find(List<Command> path, string name)
    {
        for (var i = path.Count - 1; i >= 0; i--)
        {
            if (path[i].Options.FirstOrDefault(o => o.Name == name || o.Aliases.Contains(name)) is { } option)
            {
                return option;
            }
        }

        return null;
    }

    private static bool TakesValue(Option option) => option.Arity.MaximumNumberOfValues > 0 && option.ValueType != typeof(bool);
}
