using System.Text.RegularExpressions;

namespace WifiGatewayPin;

internal sealed class CommandResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = string.Empty;
}

internal sealed class NeighborStatus
{
    public bool Exists { get; init; }
    public string IpAddress { get; init; } = string.Empty;
    public string MacAddress { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public bool IsPermanent => State.Equals("Permanent", StringComparison.OrdinalIgnoreCase);
}

internal sealed class NeighborSnapshot
{
    public NeighborStatus Active { get; init; } = new();
    public NeighborStatus Persistent { get; init; } = new();

    // netsh can display saved entries as Unreachable. Their presence, not state,
    // determines whether Windows has a pin saved for the next restart.
    public bool HasPin => Active.IsPermanent || Persistent.Exists;

    public bool IsPinnedTo(string mac) => Active.IsPermanent &&
        Active.MacAddress.Equals(mac, StringComparison.OrdinalIgnoreCase) &&
        (!Persistent.Exists || Persistent.MacAddress.Equals(mac, StringComparison.OrdinalIgnoreCase));
}

internal sealed class NeighborOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public NeighborSnapshot? Snapshot { get; init; }
}

internal sealed class NeighborService(Func<string[], CommandResult> run)
{
    public NeighborSnapshot Read(string interfaceName, string address) => new()
    {
        Active = ReadStore(interfaceName, address, "active"),
        Persistent = ReadStore(interfaceName, address, "persistent")
    };

    public NeighborOperationResult Release(string interfaceName, string address)
    {
        try
        {
            // Delete the saved setting first, then its active copy. delete uses
            // name=, unlike add/show, which use interface=. netsh can return 0
            // even for invalid syntax, so exit codes alone cannot prove success.
            var saved = run(["interface", "ipv4", "delete", "neighbors",
                $"name={interfaceName}", $"address={address}", "store=persistent"]);
            var active = run(["interface", "ipv4", "delete", "neighbors",
                $"name={interfaceName}", $"address={address}", "store=active"]);
            var snapshot = Read(interfaceName, address);
            if (snapshot.HasPin)
            {
                var details = string.Join(" ", new[] { saved, active }
                    .Where(result => result.ExitCode != 0)
                    .Select(result => result.Output.Trim())
                    .Where(output => output.Length > 0)
                    .Distinct());
                return new NeighborOperationResult
                {
                    Snapshot = snapshot,
                    Message = "Release failed: a permanent or saved gateway mapping still exists." +
                        (details.Length > 0 ? " " + details : string.Empty)
                };
            }

            // Normal network traffic can relearn a dynamic entry immediately.
            // The same MAC reappearing dynamically does not mean it is pinned.
            return new NeighborOperationResult
            {
                Success = true,
                Snapshot = snapshot,
                Message = "Released and verified: no permanent or saved mapping remains. " +
                    "Windows can learn the gateway MAC dynamically again."
            };
        }
        catch (Exception ex)
        {
            return new NeighborOperationResult { Message = "Could not verify release: " + ex.Message };
        }
    }

    public NeighborOperationResult Pin(string interfaceName, string address, string mac)
    {
        var cleanup = Release(interfaceName, address);
        if (!cleanup.Success)
        {
            return new NeighborOperationResult
            {
                Snapshot = cleanup.Snapshot,
                Message = "Pin failed while removing the previous mapping. " + cleanup.Message
            };
        }

        try
        {
            var add = run(["interface", "ipv4", "add", "neighbors",
                $"interface={interfaceName}", $"address={address}", $"neighbor={mac}", "store=persistent"]);
            var snapshot = Read(interfaceName, address);
            var verified = add.ExitCode == 0 && snapshot.IsPinnedTo(mac) && snapshot.Persistent.Exists;
            return new NeighborOperationResult
            {
                Success = verified,
                Snapshot = snapshot,
                Message = verified
                    ? $"Pinned and verified: {address} -> {mac} (active and saved)."
                    : "Pin failed: could not verify the requested MAC in both Windows stores. " + add.Output.Trim()
            };
        }
        catch (Exception ex)
        {
            return new NeighborOperationResult { Message = "Could not verify pin: " + ex.Message };
        }
    }

    private NeighborStatus ReadStore(string interfaceName, string address, string store)
    {
        var result = run(["interface", "ipv4", "show", "neighbors",
            $"interface={interfaceName}", $"address={address}", $"store={store}"]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Could not read the {store} store: {result.Output.Trim()}");

        // A targeted query returns empty output when the entry is absent.
        if (string.IsNullOrWhiteSpace(result.Output))
            return new NeighborStatus();

        var rows = Regex.Matches(result.Output,
            @"(?im)^\s*(?<ip>\d{1,3}(?:\.\d{1,3}){3})\s+(?<mac>[0-9a-f]{2}(?:[-:][0-9a-f]{2}){5})\s+(?<state>\S+)\s*$");
        var match = rows.Cast<Match>().SingleOrDefault(row => row.Groups["ip"].Value == address);
        if (match is null)
            throw new InvalidOperationException($"Unexpected response from the {store} store: {result.Output.Trim()}");

        var state = match.Groups["state"].Value;
        if (store == "active" && !new[] { "Permanent", "Reachable", "Unreachable", "Stale", "Delay", "Probe", "Incomplete" }
            .Contains(state, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Cannot interpret the active neighbor state '{state}'.");
        }

        return new NeighborStatus
        {
            Exists = true,
            IpAddress = address,
            MacAddress = match.Groups["mac"].Value.Replace(':', '-').ToUpperInvariant(),
            State = state
        };
    }
}
