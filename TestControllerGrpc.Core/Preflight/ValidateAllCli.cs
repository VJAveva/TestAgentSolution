using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Preflight;

public sealed record ValidateAllCliOptions(string WatchList, string? Parameters, bool Full, string? Report);

/// <summary>
/// <c>TestControllerGrpc.exe --validate-all --watchlist &lt;path&gt; [--parameters &lt;folder&gt;] [--full] [--report out.md]</c>.
/// Exit code 0 = all OK, 1 = warnings only, 2 = any FAIL, 3 = could not validate (bad arguments, unreadable WatchList).
/// </summary>
public static class ValidateAllCli
{
    public const string Switch = "--validate-all";
    public const int CouldNotValidate = 3;

    public const string Usage =
        "Usage: TestControllerGrpc.exe --validate-all --watchlist <WatchList.xml> [--parameters <folder>] [--full] [--report <out.md>]\n" +
        "  --parameters  folder that stands in for " + @"C:\TestControllerService\Parameters" + " (e.g. a share or a release copy)\n" +
        "  --full        ask for the live checks; they need the running controller, so this run reports Quick and says so\n" +
        "Exit code: 0 = all OK, 1 = warnings only, 2 = any FAIL, 3 = could not validate";

    /// <summary>The folder every deployed WatchList points its Initialize files at.</summary>
    public static string LiveParametersRoot => Path.GetDirectoryName(GlobalVariablesConfig.DefaultPath)!;

    public static bool IsRequested(IReadOnlyList<string> args) =>
        args.Any(a => string.Equals(a, Switch, StringComparison.OrdinalIgnoreCase));

    public static bool TryParse(IReadOnlyList<string> args, out ValidateAllCliOptions? options, out string error)
    {
        options = null;
        error = "";
        string? watchList = null, parameters = null, report = null;
        var full = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].ToLowerInvariant();
            switch (arg)
            {
                case Switch: break;
                case "--full": full = true; break;
                case "--watchlist" or "--parameters" or "--report":
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"{args[i]} needs a value.";
                        return false;
                    }
                    var value = args[++i];
                    if (arg == "--watchlist") watchList = value;
                    else if (arg == "--parameters") parameters = value;
                    else report = value;
                    break;
                default:
                    error = $"Unknown argument '{args[i]}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(watchList))
        {
            error = "--watchlist is required.";
            return false;
        }

        options = new ValidateAllCliOptions(watchList, parameters, full, report);
        return true;
    }

    /// <summary>Parses, validates and prints. Never runs, contacts or changes anything except the --report file.</summary>
    public static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (!TryParse(args, out var options, out var error))
        {
            output.WriteLine(error);
            output.WriteLine(Usage);
            return CouldNotValidate;
        }
        return Run(options!, output);
    }

    public static int Run(ValidateAllCliOptions options, TextWriter output)
    {
        if (!File.Exists(options.WatchList))
        {
            output.WriteLine($"WatchList not found: {options.WatchList}");
            return CouldNotValidate;
        }
        if (options.Parameters is not null && !Directory.Exists(options.Parameters))
        {
            output.WriteLine($"Parameters folder not found: {options.Parameters}");
            return CouldNotValidate;
        }

        WatchListConfig config;
        try
        {
            config = WatchListXmlParser.Load(options.WatchList);
        }
        catch (Exception ex)
        {
            output.WriteLine($"WatchList could not be read: {ex.Message}");
            return CouldNotValidate;
        }

        if (options.Parameters is not null)
        {
            var moved = RebaseParameterFiles(config, LiveParametersRoot, options.Parameters);
            output.WriteLine($"Parameters: {LiveParametersRoot} -> {options.Parameters} ({moved} path(s))");
        }

        var result = new PipelineValidator().ValidateAll(config, options.Full ? ValidationMode.Full : ValidationMode.Quick);
        output.Write(result.ToPlainText());

        if (options.Report is not null)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(options.Report));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(options.Report, result.ToMarkdown());
                output.WriteLine($"Report written: {options.Report}");
            }
            catch (Exception ex)
            {
                output.WriteLine($"Report could not be written: {ex.Message}");
                return CouldNotValidate;
            }
        }

        output.WriteLine($"Exit code {result.ExitCode}");
        return result.ExitCode;
    }

    /// <summary>Points every Initialize file (and the GlobalVariablesFile attribute) under <paramref name="fromRoot"/> at <paramref name="toRoot"/>.</summary>
    internal static int RebaseParameterFiles(WatchListConfig config, string fromRoot, string toRoot)
    {
        var moved = 0;
        foreach (var node in config.WatchItems.SelectMany(w => w.Events).SelectMany(e => e.Children)
                     .Concat(config.Templates.SelectMany(t => t.Children)))
            moved += Rebase(node);

        if (TryRebase(config.GlobalVariablesFile, fromRoot, toRoot, out var globals))
        {
            config.GlobalVariablesFile = globals;
            moved++;
        }
        return moved;

        int Rebase(IActionNode node)
        {
            switch (node)
            {
                case InitializeConfig init when TryRebase(init.ParameterFile, fromRoot, toRoot, out var path):
                    init.ParameterFile = path;
                    return 1;
                case ActionGroupConfig group:
                    return group.Children.Sum(Rebase);
                default:
                    return 0;
            }
        }
    }

    /// <summary>
    /// The GlobalVariables.json this process should read: the host's configured (or default) file, moved under
    /// --parameters when one is given. Set by the exe, not here, because the resolver's path is process-wide.
    /// </summary>
    public static string GlobalVariablesFileFor(ValidateAllCliOptions options, string? configuredPath)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath) ? GlobalVariablesConfig.DefaultPath : configuredPath;
        return options.Parameters is not null && TryRebase(path, LiveParametersRoot, options.Parameters, out var rebased)
            ? rebased
            : path;
    }

    private static bool TryRebase(string path, string fromRoot, string toRoot, out string rebased)
    {
        rebased = path;
        var root = fromRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
        rebased = Path.Combine(toRoot, path[root.Length..]);
        return true;
    }
}
