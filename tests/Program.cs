using WifiGatewayPin;

const string adapter = "Wi-Fi 2";
const string gateway = "192.168.1.1";
const string mac = "90-55-DE-42-83-40";

var tests = new (string Name, Action Run)[]
{
    ("A persistent Unreachable entry still counts as a pin", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", Row(mac, "Reachable"));
        fake.Show("persistent", Row(mac, "Unreachable"));
        var snapshot = new NeighborService(fake.Run).Read(adapter, gateway);
        Check(snapshot.Persistent.Exists, "The persistent entry was lost.");
        Check(snapshot.HasPin, "Persistent entries must count as pins regardless of their printed state.");
    }),
    ("Read consults both stores for the selected target", () =>
    {
        var fake = new FakeNetsh();
        new NeighborService(fake.Run).Read(adapter, gateway);
        Check(fake.Commands.Count == 2, "Read must query both stores.");
        Check(fake.Commands.All(args => args[2] == "show"), "Read unexpectedly mutated the neighbor table.");
        fake.AssertTargetedCommands(adapter, gateway);
        Check(fake.Commands.Select(Store).Order().SequenceEqual(new[] { "active", "persistent" }),
            "Read did not query the active and persistent stores.");
    }),
    ("A zero exit code cannot hide a retained active pin", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", Row(mac, "Permanent"));
        var result = new NeighborService(fake.Run).Release(adapter, gateway);
        Check(!result.Success, "Release reported success while the active entry was still Permanent.");
        Check(result.Snapshot?.Active.IsPermanent == true, "The retained active pin was not exposed to the UI.");
        Check(!string.IsNullOrWhiteSpace(result.Message), "Release failure needs a useful message.");
    }),
    ("A zero exit code cannot hide a retained persistent pin", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("persistent", Row(mac, "Unreachable"));
        var result = new NeighborService(fake.Run).Release(adapter, gateway);
        Check(!result.Success, "Release reported success while a persistent entry remained.");
        Check(result.Snapshot?.Persistent.Exists == true, "The retained saved pin was not exposed to the UI.");
    }),
    ("A dynamically relearned MAC is successfully released", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", Row(mac, "Reachable"));
        var result = new NeighborService(fake.Run).Release(adapter, gateway);
        Check(result.Success, result.Message);
        Check(result.Snapshot?.Active.Exists == true, "The dynamically relearned entry should remain visible.");
        Check(result.Snapshot?.HasPin == false, "A dynamic entry must not be presented as pinned.");
    }),
    ("Repeated release of an absent pin is safe", () =>
    {
        var fake = new FakeNetsh();
        var service = new NeighborService(fake.Run);
        Check(service.Release(adapter, gateway).Success, "First release of an absent entry failed.");
        Check(service.Release(adapter, gateway).Success, "Repeated release of an absent entry failed.");
    }),
    ("Release removes persistent before active and never broadens the target", () =>
    {
        var fake = new FakeNetsh();
        var result = new NeighborService(fake.Run).Release(adapter, gateway);
        Check(result.Success, result.Message);
        fake.AssertTargetedCommands(adapter, gateway);
        var deletes = fake.Commands.Where(args => args[2] == "delete").ToArray();
        Check(deletes.Length == 2, "Release must explicitly delete from both stores.");
        Check(Store(deletes[0]) == "persistent" && Store(deletes[1]) == "active",
            "Delete the saved entry before clearing the live cache.");
    }),
    ("An active-store read error prevents a success message", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", "Access is denied.", 1);
        Check(!new NeighborService(fake.Run).Release(adapter, gateway).Success,
            "Release treated an unreadable active store as an absent entry.");
    }),
    ("A persistent-store read error prevents a success message", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("persistent", "Access is denied.", 1);
        Check(!new NeighborService(fake.Run).Release(adapter, gateway).Success,
            "Release treated an unreadable persistent store as an absent entry.");
    }),
    ("Zero-exit help output is not interpreted as an empty neighbor table", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", "Usage: show neighbors [[interface=]<string>]");
        Check(!new NeighborService(fake.Run).Release(adapter, gateway).Success,
            "Usage output was mistaken for successful removal.");
    }),
    ("An unrecognized neighbor state is not interpreted as absence", () =>
    {
        var fake = new FakeNetsh();
        fake.Show("active", Row(mac, "UnknownTranslatedState"));
        ExpectFailure(() => new NeighborService(fake.Run).Read(adapter, gateway),
            "Unknown neighbor state was silently accepted as absent.");
    }),
    ("Pin must verify the live permanent entry after a successful add", () =>
    {
        var fake = new FakeNetsh();
        var result = new NeighborService(fake.Run).Pin(adapter, gateway, mac);
        Check(!result.Success, "Pin reported success with no verified live permanent entry.");
    }),
    ("Pin must verify the persistent entry after a successful add", () =>
    {
        var fake = new FakeNetsh();
        fake.AfterAdd("active", Row(mac, "Permanent"));
        var result = new NeighborService(fake.Run).Pin(adapter, gateway, mac);
        Check(!result.Success, "Pin reported success with no verified persistent entry.");
    }),
    ("Pin cannot succeed if Windows kept a different MAC", () =>
    {
        var fake = new FakeNetsh();
        fake.AfterAdd("active", Row("2C-B6-C2-36-AF-EA", "Permanent"));
        fake.AfterAdd("persistent", Row("2C-B6-C2-36-AF-EA", "Unreachable"));
        Check(!new NeighborService(fake.Run).Pin(adapter, gateway, mac).Success,
            "Pin reported success for a different verified MAC.");
    }),
    ("Pin verifies both stores and preserves exact interface arguments", () =>
    {
        var fake = new FakeNetsh();
        fake.AfterAdd("active", Row(mac.ToLowerInvariant(), "Permanent"));
        fake.AfterAdd("persistent", Row(mac.ToLowerInvariant(), "Unreachable"));
        var result = new NeighborService(fake.Run).Pin(adapter, gateway, mac);
        Check(result.Success, result.Message);
        Check(result.Snapshot?.IsPinnedTo(mac) == true, "Case-insensitive MAC verification failed.");
        fake.AssertTargetedCommands(adapter, gateway);
        var deletes = fake.Commands.Where(args => args[2] == "delete").ToArray();
        Check(deletes.Length == 2, "Pin cleanup must explicitly remove both old entries.");
        Check(Store(deletes[0]) == "persistent" && Store(deletes[1]) == "active",
            "Pin cleanup must remove persistent before active.");
        var add = fake.Commands.Single(args => args[2] == "add");
        Check(Store(add) == "persistent", "Pin must request persistence explicitly.");
        Check(add.Contains($"neighbor={mac}"), "Pin changed the requested gateway MAC.");
    }),
    ("A failed add cannot be presented as successful pinning", () =>
    {
        var fake = new FakeNetsh { AddResult = new CommandResult { ExitCode = 1, Output = "Access is denied." } };
        Check(!new NeighborService(fake.Run).Pin(adapter, gateway, mac).Success,
            "Pin ignored a failed add operation.");
    })
};

var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}: {exception.Message}");
    }
}

Console.WriteLine($"{tests.Length - failed}/{tests.Length} regression checks passed.");
return failed == 0 ? 0 : 1;

static string Row(string macAddress, string state) =>
    $"\r\nInterface 18: Wi-Fi 2\r\n\r\nInternet Address                              Physical Address   Type\r\n" +
    $"--------------------------------------------  -----------------  -----------\r\n192.168.1.1                                   {macAddress}  {state}\r\n";

static string Store(string[] args) => args.Single(arg => arg.StartsWith("store=", StringComparison.Ordinal))[6..];

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void ExpectFailure(Action action, string message)
{
    try
    {
        action();
    }
    catch
    {
        return;
    }
    throw new InvalidOperationException(message);
}

internal sealed class FakeNetsh
{
    private readonly Dictionary<string, Queue<CommandResult>> showResponses = new()
    {
        ["active"] = new(),
        ["persistent"] = new()
    };
    private readonly Dictionary<string, Queue<CommandResult>> afterAddResponses = new()
    {
        ["active"] = new(),
        ["persistent"] = new()
    };

    public List<string[]> Commands { get; } = new();
    public CommandResult AddResult { get; init; } = new() { ExitCode = 0 };

    public void Show(string store, string output, int exitCode = 0) =>
        showResponses[store].Enqueue(new CommandResult { ExitCode = exitCode, Output = output });

    public void AfterAdd(string store, string output, int exitCode = 0) =>
        afterAddResponses[store].Enqueue(new CommandResult { ExitCode = exitCode, Output = output });

    public CommandResult Run(string[] args)
    {
        Commands.Add(args.ToArray());
        if (args.Length < 4 || args[0] != "interface" || args[1] != "ipv4" || args[3] != "neighbors")
            throw new InvalidOperationException("Unexpected netsh command: " + string.Join(" ", args));

        var store = args.Single(arg => arg.StartsWith("store=", StringComparison.Ordinal))[6..];
        return args[2] switch
        {
            "show" => showResponses[store].TryDequeue(out var result) ? result : new CommandResult { ExitCode = 0, Output = "\r\n" },
            "delete" => new CommandResult { ExitCode = 0 },
            "add" => OnAdd(),
            _ => throw new InvalidOperationException("Unexpected netsh operation: " + args[2])
        };
    }

    private CommandResult OnAdd()
    {
        foreach (var (store, responses) in afterAddResponses)
            while (responses.TryDequeue(out var result))
                showResponses[store].Enqueue(result);
        return AddResult;
    }

    public void AssertTargetedCommands(string adapter, string address)
    {
        foreach (var args in Commands)
        {
            var nameTag = args[2] == "delete" ? "name=" : "interface=";
            if (!args.Contains(nameTag + adapter) || !args.Contains("address=" + address))
                throw new InvalidOperationException("Command did not target the exact adapter/address: " + string.Join(" ", args));
            if (args[2] == "delete" && args.Any(arg => arg.StartsWith("interface=", StringComparison.Ordinal)))
                throw new InvalidOperationException("Delete used interface= instead of the required name= tag.");
            if (args.Count(arg => arg.StartsWith("store=", StringComparison.Ordinal)) != 1)
                throw new InvalidOperationException("Command must explicitly target a single store.");
        }
    }
}
