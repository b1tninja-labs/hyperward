using System.ServiceProcess;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Wmi;

// hyperward-broker --config <file> [--audit-file <file>] [--ownership-file <file>] [--pipe <name>] [--fake --test-hooks] [--service]
//   Prototype of the privileged broker (Phase 0, spike 3). Run it as an account in Hyper-V
//   Administrators; callers need nothing but a place in the config file.
// hyperward-broker --client <op> [vm-id [action | name | checkpoint-id]] [--pipe <name>]
//   Sends one request to a running broker and prints the reply.
// hyperward-broker --pending | --approve <id> | --deny <id> [--pipe <name>]
//   The operator's side of approval. Connects to \\.\pipe\<name>-admin, which only an elevated Administrator and the
//   service account can open. --pending lists what is waiting, --approve lets the same caller repeat the identical
//   request once, --deny refuses it.
// hyperward-broker --direct
//   Lists VMs without the broker, to show what this account can do by itself.
string? configPath = null;
string? auditFile = null;
string? ownershipFile = null;
string? clientOp = null;
string? adminOp = null;
string? adminId = null;
string? clientVm = null;
string? clientAction = null;
var pipeName = "hyperward-broker";
var fake = false;
var testHooks = false;
var asService = false;
var direct = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config" when i + 1 < args.Length:
            configPath = args[++i];
            break;
        case "--audit-file" when i + 1 < args.Length:
            auditFile = args[++i];
            break;
        case "--ownership-file" when i + 1 < args.Length:
            ownershipFile = args[++i];
            break;
        case "--pipe" when i + 1 < args.Length:
            pipeName = args[++i];
            break;
        case "--client" when i + 1 < args.Length:
            clientOp = args[++i];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                clientVm = args[++i];
            }

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                clientAction = args[++i];
            }

            break;
        case "--approve" when i + 1 < args.Length:
        case "--deny" when i + 1 < args.Length:
            adminOp = args[i][2..];
            adminId = args[++i];
            break;
        case "--pending":
            adminOp = "pending";
            break;
        case "--fake":
            fake = true;
            break;
        case TestHooks.BrokerFlag:
            testHooks = true;
            break;
        case "--service":
            asService = true;
            break;
        case "--direct":
            direct = true;
            break;
        default:
            Console.Error.WriteLine("usage: hyperward-broker --config <file> [--audit-file <file>] [--ownership-file <file>] [--pipe <name>] [--fake --test-hooks] [--service] | --client <op> [vm [action|name|checkpoint-id]] | --pending | --approve <id> | --deny <id> | --direct");
            return 2;
    }
}

if (direct)
{
    return Report(() => new WmiBackend().ListVms().Count + " VMs listed directly");
}

if (adminOp is not null)
{
    return Report(() =>
    {
        using var client = BrokerClient.Connect(pipeName + BrokerServer.AdminPipeSuffix, 3000);
        var request = new System.Text.Json.Nodes.JsonObject { ["op"] = adminOp };
        if (adminId is not null)
        {
            request["id"] = adminId;
        }

        var result = client.Send(request);
        if (adminOp != "pending")
        {
            return result?.ToJsonString() ?? "null";
        }

        var rows = result!.AsArray();
        return rows.Count == 0
            ? "nothing is waiting"
            : Environment.NewLine + string.Join(Environment.NewLine, rows.Select(r =>
                $"{r!["id"]}  {r["state"]}  {r["seconds_left"]}s  {r["caller"]}  {r["summary"]}"));
    });
}

if (clientOp is not null)
{
    return Report(() =>
    {
        using var client = BrokerClient.Connect(pipeName, 3000);
        return client.Call(
            clientOp,
            clientVm is null ? null : Guid.Parse(clientVm),
            clientOp == "vm_power" ? clientAction : null,
            clientOp == "create_checkpoint" ? clientAction : null,
            clientOp is "apply_checkpoint" or "delete_checkpoint" && clientAction is not null ? Guid.Parse(clientAction) : null)?.ToJsonString() ?? "null";
    });
}

if (configPath is null)
{
    Console.Error.WriteLine("--config is required: the broker has no default callers.");
    return 1;
}

BrokerConfig config;
var startupWarnings = new List<string>();
if (fake)
{
    // --fake is a test hook: it replaces Hyper-V with an in-memory list. It needs --test-hooks beside it.
    try
    {
        TestHooks.Require("--fake", explicitOptIn: testHooks);
    }
    catch (HyperWardException ex)
    {
        Console.Error.WriteLine($"Cannot start: {ex.Message}");
        return 1;
    }
}

var loader = new ConfigLoader(w => startupWarnings.Add(w));
try
{
    config = loader.Load(configPath);
}
catch (Exception ex) when (ex is HyperWardException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Cannot start: {ex.Message}");
    return 1;
}

// The audit file: --audit-file, else the config's "audit_file", else next to the config file.
var auditPath = auditFile ?? config.AuditFile ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "hyperward-broker-audit.jsonl");
void Stderr(string line) => Console.Error.WriteLine($"{DateTime.UtcNow:O} {line}");
using var auditLog = new AuditLog(
    auditPath, minFreeBytes: (config.AuditMinFreeMb ?? (int)(AuditLog.DefaultMinFreeBytes / 1024 / 1024)) * 1024L * 1024, warn: Stderr);
try
{
    var dir = Path.GetDirectoryName(auditLog.Path)!;
    if (loader.UntrustedWriters(dir, directory: true) is { Count: > 0 } open)
    {
        startupWarnings.Add($"WARNING audit directory {dir} can be changed by an account that is not the service account, Administrators or SYSTEM: {string.Join("; ", open)}");
    }
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    startupWarnings.Add($"WARNING cannot read the ACL of the audit directory: {ex.Message}");
}

var started = new System.Text.Json.Nodes.JsonObject
{
    ["phase"] = "start",
    ["op"] = "broker_start",
    ["caller"] = WindowsIdentity.GetCurrent().Name,
    ["config"] = Path.GetFullPath(configPath),
};
if (!auditLog.TryAppend(started, out var auditError))
{
    Stderr($"WARNING audit file {auditLog.Path} cannot be written ({auditError}): destructive and provision requests will be refused until it can; reads continue.");
}

foreach (var warning in startupWarnings)
{
    Stderr(warning);
    auditLog.TryAppend(new System.Text.Json.Nodes.JsonObject { ["phase"] = "warning", ["op"] = "broker_start", ["message"] = warning }, out _);
}

// The disk ownership file: --ownership-file, else the config's "ownership_file", else next to the audit file. A damaged file
// does not stop the broker (reads work), but attach, create and detach of disks are refused until it is repaired.
var ownershipPath = ownershipFile ?? config.OwnershipFile ?? Path.Combine(Path.GetDirectoryName(auditLog.Path)!, "hyperward-broker-ownership.jsonl");
using var ownership = new JsonLinesDiskOwnership(ownershipPath);
if (ownership.IsDamaged)
{
    var text = $"WARNING disk ownership file {ownership.Path} is damaged ({string.Join("; ", ownership.Problems)}): disk create, attach and detach are refused until it is repaired or removed; reads continue.";
    Stderr(text);
    auditLog.TryAppend(new System.Text.Json.Nodes.JsonObject { ["phase"] = "warning", ["op"] = "broker_start", ["message"] = text }, out _);
}

IHyperVBackend backend = fake
    ? new InMemoryBackend([new VmInfo(Guid.Empty, "fake-vm", VmState.Off, 2, 0, 0)]) { PlannedMemoryMb = 2048, PlannedProcessors = 2 }
    : new WmiBackend();
// Opt-in: HYPERWARD_VM_EVENTS=wmi feeds subscribe from WMI event subscriptions (written, unverified on a host); unset keeps polling.
var eventSource = fake ? null : WmiVmEventSource.FromEnvironment(Environment.GetEnvironmentVariable, v => Stderr($"WARNING HYPERWARD_VM_EVENTS={v} is not recognised (only wmi); polling."));
var server = new BrokerServer(pipeName, backend, config, eventSource, Stderr, vhdInspector: config.CreateVhdInspector(), auditLog: auditLog, diskOwnership: ownership, isoInspector: config.CreateIsoInspector());
if (asService)
{
    // The SCM starts the process with the system directory as its working directory, so every path the service uses must be absolute.
    var service = new BrokerService(server);
    ServiceBase.Run(service);
    return service.ExitCode;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
Console.Error.WriteLine("hyperward-broker as " + WindowsIdentity.GetCurrent().Name + ", pipe " + @"\.\pipe\" + pipeName);
await server.RunAsync(cancel.Token);
return 0;

static int Report(Func<string> action)
{
    // One line: "<who> | ok: ..." or "<who> | <ExceptionType>: <message>", so a script can tabulate it.
    var who = WindowsIdentity.GetCurrent().Name;
    try
    {
        Console.WriteLine($"{who} | ok: {action()}");
        return 0;
    }
    catch (Exception ex)
    {
        var code = ex is HyperWardException h ? h.Code.ToString() : ex.GetType().Name;
        Console.WriteLine($"{who} | {code}: {ex.Message.ReplaceLineEndings(" ")}");
        return 1;
    }
}
