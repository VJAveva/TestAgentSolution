namespace TestControllerGrpc.Services;

/// <summary>
/// Waiting on agents: a restart must be seen going down AND coming back, and a stage may wait until a whole group is
/// online. Probe and delay are passed in, so the rules are tested without a network or a clock.
/// </summary>
public static class AgentWait
{
    public enum RebootResult { BackOnline, NeverWentOffline, NotBack }

    public sealed record RebootWait(RebootResult Outcome, int Probes);

    /// <summary>
    /// A delayed restart (<c>shutdown /r /t 120</c>) leaves the agent answering for minutes, so "answers" alone proves
    /// nothing: first wait for it to stop answering, then for it to answer again. Each phase has its own budget.
    /// </summary>
    public static async Task<RebootWait> WaitForRebootAsync(
        Func<CancellationToken, Task<bool>> isReachable, TimeSpan poll, TimeSpan offlineBudget, TimeSpan backBudget,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var probes = 0;
        async Task<bool> Until(bool reachable, TimeSpan budget)
        {
            for (var waited = TimeSpan.Zero; waited < budget; waited += poll)
            {
                await delay(poll, ct);
                probes++;
                if (await isReachable(ct) == reachable) return true;
            }
            return false;
        }

        if (!await Until(reachable: false, offlineBudget)) return new(RebootResult.NeverWentOffline, probes);
        return new(await Until(reachable: true, backBudget) ? RebootResult.BackOnline : RebootResult.NotBack, probes);
    }

    /// <summary>Command name of the built-in controller step: <c>WaitForAgents &lt;agents&gt; [/poll:s] [/timeout:s] [/settle:s]</c>.</summary>
    public const string CommandName = "WaitForAgents";

    public sealed record WaitRequest(IReadOnlyList<string> Agents, TimeSpan Poll, TimeSpan Timeout, TimeSpan Settle);

    /// <summary>
    /// True when <paramref name="command"/> is the built-in. <paramref name="error"/> is set when it is, but the
    /// parameters are unusable. Agents are separated by spaces, ',' or ';' and may be quoted, as [_AgentsGroup] is.
    /// </summary>
    public static bool TryParse(string? command, string? parameters, out WaitRequest? request, out string? error)
    {
        request = null;
        error = null;
        if (!string.Equals(command?.Trim(), CommandName, StringComparison.OrdinalIgnoreCase)) return false;

        var agents = new List<string>();
        int poll = 15, timeout = 1200, settle = 300;
        foreach (var token in (parameters ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith('/'))
            {
                var parts = token[1..].Split(':', 2);
                if (parts.Length != 2 || !int.TryParse(parts[1], out var seconds) || seconds < 0)
                {
                    error = $"{CommandName}: '{token}' is not /poll:, /timeout: or /settle: with whole seconds.";
                    return true;
                }
                switch (parts[0].ToLowerInvariant())
                {
                    case "poll": poll = Math.Max(1, seconds); break;
                    case "timeout": timeout = seconds; break;
                    case "settle": settle = seconds; break;
                    default:
                        error = $"{CommandName}: unknown option '{token}'.";
                        return true;
                }
                continue;
            }

            agents.AddRange(token.Split([',', ';', '"'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(a => !a.Contains('[')));
        }

        if (agents.Count == 0)
        {
            error = $"{CommandName}: no agent named - pass [_AgentsGroup] or agent names.";
            return true;
        }

        request = new WaitRequest(agents.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            TimeSpan.FromSeconds(poll), TimeSpan.FromSeconds(timeout), TimeSpan.FromSeconds(settle));
        return true;
    }

    /// <summary>Polls until every agent is online, then settles. Returns the agents still offline at the timeout (empty = all online).</summary>
    public static async Task<IReadOnlyList<string>> WaitForAgentsAsync(
        WaitRequest request, Func<string, CancellationToken, Task<bool>> isOnline,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        async Task<List<string>> Offline(IEnumerable<string> names)
        {
            var still = new List<string>();
            foreach (var name in names)
                if (!await isOnline(name, ct)) still.Add(name);
            return still;
        }

        var offline = await Offline(request.Agents);
        for (var waited = TimeSpan.Zero; offline.Count > 0 && waited < request.Timeout; waited += request.Poll)
        {
            await delay(request.Poll, ct);
            offline = await Offline(offline);
        }

        if (offline.Count == 0 && request.Settle > TimeSpan.Zero)
            await delay(request.Settle, ct);
        return offline;
    }

    public static string OfflineMessage(WaitRequest request, IReadOnlyList<string> offline) =>
        $"Agents still offline after {request.Timeout.TotalMinutes:0.#} min: {string.Join(", ", offline)}";
}
