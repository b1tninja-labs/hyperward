using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Guest;

namespace HyperWard.Broker;

/// <summary>
/// The privileged side. It runs as an account that holds the Hyper-V rights (in production a
/// virtual service account in Hyper-V Administrators) and serves callers that hold none, over a
/// named pipe. Three layers, each of which fails closed:
/// <list type="number">
/// <item>The pipe's access control list names the callers, so anyone else cannot connect, and denies network clients.</item>
/// <item>The caller's identity is read from the connection (impersonation), never from the request.</item>
/// <item>Every request is checked against that caller's policy before the backend is touched.</item>
/// </list>
/// Requests are one JSON object per line: <c>{"op":"list_vms"}</c>, <c>{"op":"vm_power","vm":"guid","action":"start"}</c>,
/// <c>{"op":"whoami"}</c>, and the checkpoint requests <c>list_checkpoints</c>, <c>create_checkpoint</c> (optional <c>name</c>),
/// <c>apply_checkpoint</c> and <c>delete_checkpoint</c> (with <c>vm</c> and <c>checkpoint</c>). Replies are <c>{"ok":true,"result":...}</c> or <c>{"ok":false,"code":3,"error":"..."}</c>.
/// </summary>
public sealed class BrokerServer
{
    /// <summary>The longest request line accepted, in characters.</summary>
    public const int MaxRequestChars = 64 * 1024;

    /// <summary>The most records one <c>audit_tail</c> returns.</summary>
    public const int MaxAuditTail = 200;

    /// <summary>The records <c>audit_tail</c> returns when it is not told a limit.</summary>
    public const int DefaultAuditTail = 50;

    private readonly string _pipeName;
    private readonly IHyperVBackend _backend;
    private readonly BrokerConfig _config;
    private readonly Action<string> _audit;
    private readonly GuestSessionTable _guests;
    private readonly IVhdInspector _vhd;
    private readonly IIsoInspector _iso;
    private readonly AuditLog? _auditLog;
    private readonly IDiskOwnership _ownership;
    private readonly BadRequestLimiter _badRequests;
    private readonly ApprovalStore _approvals;
    private readonly string _serviceSid;
    private readonly string _serviceName;
    private readonly VmEventHub _events;
    private readonly object[] _vmLocks = Enumerable.Range(0, VmLockStripes).Select(_ => new object()).ToArray();

    /// <summary>How many locks the state-changing operations on one VM are spread over. Fixed, so a caller's choice of VM ids cannot grow it.</summary>
    private const int VmLockStripes = 64;

    /// <summary>The source of <c>subscribe</c> events. A test polls it by hand (<see cref="BrokerConfig.EventPollInterval"/> of zero).</summary>
    internal VmEventHub Events => _events;

    /// <summary>The suffix of the operator's pipe: <c>\\.\pipe\&lt;name&gt;-admin</c>.</summary>
    public const string AdminPipeSuffix = BrokerAdminClient.PipeSuffix;

    /// <summary>The longest a guest read may wait, in milliseconds.</summary>
    public const int MaxGuestReadMs = 60_000;

    /// <summary>
    /// Creates a broker. <paramref name="audit"/> receives one line per decision. <paramref name="guests"/> holds
    /// guest sessions for callers (default: Hyper-V sockets, closing a session left untouched for the config's <see cref="BrokerConfig.GuestIdleTimeout"/>).
    /// <paramref name="vhdInspector"/> reads an existing disk's parent chain before it is attached (default: <see cref="NoVhdInspector"/>).
    /// <paramref name="auditLog"/> is the durable audit file: with it, every request gets a record, destructive and provision
    /// operations get a "started" record first, and they are refused while the file cannot be written. Without it only <paramref name="audit"/> lines exist.
    /// <paramref name="isoInspector"/> checks an ISO before it is inserted (default: <see cref="NoIsoInspector"/>, which checks nothing).
    /// <paramref name="diskOwnership"/> records which VM and which caller each disk file belongs to (default: an in-memory store that lasts as long as this server).
    /// </summary>
    public BrokerServer(string pipeName, IHyperVBackend backend, BrokerConfig config, Action<string>? audit = null, GuestSessionTable? guests = null, IVhdInspector? vhdInspector = null, AuditLog? auditLog = null, IDiskOwnership? diskOwnership = null, Func<DateTimeOffset>? approvalClock = null, IIsoInspector? isoInspector = null)
        : this(pipeName, backend, config, null, audit, guests, vhdInspector, auditLog, diskOwnership, approvalClock, isoInspector)
    {
    }

    /// <summary>As the public constructor, with the <see cref="IVmEventSource"/> that feeds <c>subscribe</c> (null: the hub polls).</summary>
    internal BrokerServer(string pipeName, IHyperVBackend backend, BrokerConfig config, IVmEventSource? eventSource, Action<string>? audit = null, GuestSessionTable? guests = null, IVhdInspector? vhdInspector = null, AuditLog? auditLog = null, IDiskOwnership? diskOwnership = null, Func<DateTimeOffset>? approvalClock = null, IIsoInspector? isoInspector = null)
    {
        if (config.UsesApproval && auditLog is null)
        {
            // An approval nobody can later find in the audit file is not accountable, so approval does not run without the file.
            throw new HyperWardException(ErrorCode.InvalidArgument, "Approval needs an audit file: every approval event is written to it, and a request that needs approval is refused while it cannot be written.");
        }

        _auditLog = auditLog;
        _ownership = diskOwnership ?? new InMemoryDiskOwnership();
        _badRequests = new BadRequestLimiter(config.BadRequestsPerMinute ?? BadRequestLimiter.DefaultPerMinute);
        using (var self = WindowsIdentity.GetCurrent())
        {
            _serviceSid = self.User!.Value;
            _serviceName = self.Name;
        }

        _approvals = new ApprovalStore(config.ApprovalLifetime, config.ApprovalMaxPending, e => Write(ApprovalRecord(e)), approvalClock);
        _vhd = vhdInspector ?? NoVhdInspector.Instance;
        _iso = isoInspector ?? NoIsoInspector.Instance;
        _pipeName = pipeName;
        _backend = backend;
        _config = config;
        _audit = audit ?? (_ => { });
        _events = new VmEventHub(backend, config.EventPollInterval, config.MaxSubscriptionsPerCaller, config.SubscriberQueueEvents, text => _audit(text), eventSource);
        _guests = guests ?? new GuestSessionTable(idleTimeout: config.GuestIdleTimeout);
        WarmUp();
    }

    /// <summary>How long the session table lets a guest session go untouched.</summary>
    internal TimeSpan GuestIdleTimeout => _guests.IdleTimeout;

    /// <summary>
    /// Serializes once, on the starting thread, before any client connects. Observed: when the
    /// first JSON write happened on a connection thread after <c>RunAsClient</c>, the runtime
    /// failed to load System.IO.Pipelines (FileNotFoundException) and the reply was lost, in a
    /// standalone process (the test host hides it). Loading the assembly up front avoids it. The
    /// root cause is not identified; the standalone-process check in scripts/verify-broker.ps1
    /// guards the fix.
    /// </summary>
    private static void WarmUp()
    {
        _ = new JsonObject { ["warm"] = true }.ToJsonString();
        _ = JsonSerializer.SerializeToNode<IReadOnlyList<VmInfo>>([], HyperWardJsonContext.Default.IReadOnlyListVmInfo);
    }

    /// <summary>Builds the pipe's access list: the listed callers may read and write; the server account owns it; the network is denied.</summary>
    public static PipeSecurity BuildSecurity(IEnumerable<string> callerSids)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var self = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        foreach (var sid in callerSids)
        {
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// The access list of the operator's pipe: only Administrators (an elevated token; a filtered one carries the group deny-only and
    /// is refused) and the service account may connect, and the network is denied. Callers listed in the config are not on it.
    /// </summary>
    public static PipeSecurity BuildAdminSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var self = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    /// <summary>Accepts connections until cancelled. Each connection is served on its own task.</summary>
    public async Task RunAsync(CancellationToken cancel)
    {
        var security = BuildSecurity(_config.Sids);
        _ = Task.Run(() => ExpireLoopAsync(cancel), CancellationToken.None);
        if (_config.UsesApproval)
        {
            // Created here, not in the task, so a name already taken stops the broker instead of leaving approvals unreachable.
            var adminSecurity = BuildAdminSecurity();
            var first = CreateAdminPipe(adminSecurity, first: true);
            _ = Task.Run(() => RunAdminAsync(first, adminSecurity, cancel), CancellationToken.None);
        }

        // The first instance must be the first on the name, so a local user cannot have made the pipe before the service
        // started and be answering as it.
        NamedPipeServerStream Create(PipeOptions options) =>
            NamedPipeServerStreamAcl.Create(
                _pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, options, 0, 0, security);

        await AcceptAsync(
            Create(PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance),
            () => Create(PipeOptions.Asynchronous),
            pipe => ServeAsync(pipe, cancel),
            cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits on <paramref name="pipe"/> and on each instance after it, serving every connection on its own task, until cancelled.
    /// The next instance always exists before the one before it can be closed, so the name is never left without one: a client
    /// would be told that no broker is listening, and another local process could take the name.
    /// </summary>
    private static async Task AcceptAsync(
        NamedPipeServerStream pipe, Func<NamedPipeServerStream> next, Func<NamedPipeServerStream, Task> serve, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            var connected = true;
            try
            {
                await pipe.WaitForConnectionAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                // The client connected and left before this wait began ("the pipe is being closed"). That is the client's doing and
                // ends nothing but its own connection.
                connected = false;
            }

            var accepted = pipe;
            pipe = next();
            if (connected)
            {
                _ = Task.Run(() => serve(accepted), CancellationToken.None);
            }
            else
            {
                await accepted.DisposeAsync().ConfigureAwait(false);
            }
        }

        await pipe.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Closes guest sessions nobody has touched for the table's idle timeout, until cancelled; closes all on the way out.</summary>
    private async Task ExpireLoopAsync(CancellationToken cancel)
    {
        var period = TimeSpan.FromSeconds(Math.Clamp(_guests.IdleTimeout.TotalSeconds / 4, 1, 30));
        using var timer = new PeriodicTimer(period);
        try
        {
            while (await timer.WaitForNextTickAsync(cancel).ConfigureAwait(false))
            {
                // A session opened before the audit file failed must not outlive it, even if nobody calls the broker meanwhile.
                if (_auditLog is not null && !_auditLog.IsHealthy(out _))
                {
                    CloseGuestsAfterAuditFailure();
                }

                var closed = _guests.ExpireIdle();
                if (closed > 0)
                {
                    _audit($"expired {closed} idle guest session(s)");
                }

                var lapsed = _approvals.Sweep();
                if (lapsed > 0)
                {
                    _audit($"expired {lapsed} approval(s)");
                }
            }
        }
        catch (OperationCanceledException)
        {
            _guests.Dispose();
            _events.Dispose();
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancel)
    {
        await using (pipe)
        {
            try
            {
                Caller? caller = null;
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                while (!cancel.IsCancellationRequested)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    var line = await ReadLineAsync(reader, timeout.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        return;
                    }

                    // Impersonation needs at least one read to have happened, so identify after the first line.
                    caller ??= Identify(pipe);
                    // Observed: after Identify's RunAsClient, the thread that handles the next request carries the client's
                    // Identification-level token, and with it every file check (File.Exists, Directory.Exists) reports "no".
                    // A request must run as the service, never as its caller, so drop any thread token for its duration.
                    var stream = new StreamSlot();
                    var pumping = false;
                    try
                    {
                        var reply = WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () => Handle(caller, line, stream));
                        await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), cancel).ConfigureAwait(false);
                        await pipe.FlushAsync(cancel).ConfigureAwait(false);
                        if (stream.Subscription is { } subscription)
                        {
                            // The connection now only pushes events. It ends when either side closes it, and the subscription with it.
                            pumping = true;
                            await PumpEventsAsync(caller, stream, subscription, pipe, reader, cancel).ConfigureAwait(false);
                            return;
                        }
                    }
                    finally
                    {
                        // A subscription whose reply could not be written was never handed to the pump, which is the only thing that
                        // releases it: without this its slot (and its place in the hub) would stay taken until the broker restarts.
                        if (!pumping && stream.Subscription is { } orphan)
                        {
                            EndOrphanedSubscription(caller, stream, orphan);
                        }
                    }

                    if (caller.Policy is null)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
            {
                _audit($"connection ended: {ex.GetType().Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                // Identify throws for a client that offers no usable identity (Anonymous impersonation level): the connection is
                // dropped and the drop is recorded, rather than the exception ending an unobserved task with no trace.
                _audit($"connection dropped, caller could not be identified: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken cancel)
    {
        var sb = new StringBuilder();
        var one = new char[1];
        while (true)
        {
            if (await reader.ReadAsync(one.AsMemory(), cancel).ConfigureAwait(false) == 0)
            {
                return sb.Length == 0 ? null : sb.ToString();
            }

            if (one[0] == '\n')
            {
                return sb.ToString().TrimEnd('\r');
            }

            sb.Append(one[0]);
            if (sb.Length > MaxRequestChars)
            {
                throw new InvalidDataException("Request line too long.");
            }
        }
    }

    private Caller Identify(NamedPipeServerStream pipe)
    {
        Caller? found = null;
        pipe.RunAsClient(() =>
        {
            using var id = WindowsIdentity.GetCurrent();
            var sids = new List<string> { id.User!.Value };
            sids.AddRange(id.Groups!.Select(g => g.Value));
            found = new Caller(id.Name, sids, null);
        });
        var caller = found!;
        var policy = _config.PolicyFor(caller.Sids, out var matched);
        _audit(policy is null ? $"refused caller {caller.Name}: not in the broker config" : $"caller {caller.Name}");
        if (matched > 1)
        {
            _audit($"WARNING caller {caller.Name} matches {matched} config entries; the most restrictive combination of them applies");
        }

        if (policy is null)
        {
            Write(Outcome(caller, "connect", Guid.NewGuid().ToString("N")[..12], null, ErrorCode.PolicyDenied, null));
        }

        return caller with { Policy = policy, Matched = matched };
    }

    /// <summary>The id ownership records use for a caller: its user SID (the first SID Identify collected).</summary>
    private static string OwnerId(Caller caller) => caller.Sids.First();

    /// <summary>Handles one request line for an identified caller and returns the reply line (no newline).</summary>
    internal string Handle(Caller caller, string line, StreamSlot? stream = null)
    {
        if (caller.Policy is null)
        {
            return Fail(ErrorCode.PolicyDenied, "This account is not allowed to use the broker.");
        }

        // What a request calls itself is the caller's text: only an op this broker knows is ever copied into a record, a
        // stderr line or an error text. Anything else is "?" plus a short sanitized prefix of what was sent.
        var op = "?";
        string? opHint = null;
        JsonObject? request = null;
        var rid = Guid.NewGuid().ToString("N")[..12];

        // True for what is written down about nothing a caller was granted: a line that does not parse, no op or an unknown op. It
        // is decided before any "started" record, so a suppressed record can never leave a "started" that looks like a crash.
        var bad = true;
        bool? quiet = null;
        var skipped = 0;
        string? approvalId = null;
        VmState? expected = null;
        try
        {
            var parsed = JsonNode.Parse(line) as JsonObject ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request is a JSON object.");
            try
            {
                // JsonNode reads lazily: a repeated member (at any depth) throws ArgumentException on the first access, which would otherwise
                // happen again while the reply and the audit record are built and leave the caller with no reply at all.
                RejectRepeatedMembers(parsed);
            }
            catch (ArgumentException)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "A request must not repeat a member.");
            }

            request = parsed;
            var rawOp = request["op"]?.GetValue<string>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"op\".");
            if (KnownOps.Contains(rawOp))
            {
                op = rawOp;
                bad = false;
            }
            else
            {
                opHint = Prefix(rawOp);
            }

            // The table is the list of what the broker answers: an operation missing from it is unknown, so it cannot be reached
            // without being listed (and so without a status, a tier and a documented place).
            if (OpCatalog.Find(op) is null)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Unknown op '{op}'.");
            }

            // expect_state is part of the request's shape: read strictly, here, so that a request that names it where it means nothing,
            // or names a state that is not one, is refused before anything is held, written down or run.
            expected = ParseExpectState(request, op);

            // Approval comes first, after the caller's own tier and VM scope (so a caller that may not do this learns nothing about
            // approval) and before anything is written as "started": a held request has not started.
            if (ApprovalOps.TryGet(op, out var approvalSpec) && _config.NeedsApproval(caller.Sids, op))
            {
                approvalId = RequireApproval(caller, op, request, approvalSpec);
            }

            // Evidence first: a destructive or provision operation is written down before it runs, so a crash in the middle
            // leaves a "started" record with no "outcome". If the record cannot be made durable the operation does not run.
            if (Gated.Contains(op))
            {
                if (_auditLog is not null && !_auditLog.IsHealthy(out var unhealthy, force: true))
                {
                    CloseGuestsAfterAuditFailure();
                    throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be used ({Clip(unhealthy, 200)}), so {op} is refused. Reads still work.");
                }

                if (!Write(NewRecord(caller, "started", op, rid, request, approvalId)))
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be written, so {op} is refused. Reads still work.");
                }
            }
            else if (op == "guest_write" && _auditLog is not null && !_auditLog.IsHealthy(out var writeUnhealthy))
            {
                // Keystroke-rate: the cached health flag, refreshed by every append and by a probe every few seconds, not an fsync each time.
                CloseGuestsAfterAuditFailure();
                throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be used ({Clip(writeUnhealthy, 200)}), so guest sessions are closed. Reads still work.");
            }

            JsonNode? result;

            // Everything that changes one VM runs one at a time per VM, so that an expect_state check and the change it guards cannot be
            // split by another caller's change to the same VM through this broker. (Hyper-V Manager and other tools are not held back.)
            // The tier on the VM is checked before the lock is taken: a caller that may not do this must neither wait behind another
            // caller's long operation (a blocked thread per request is a way to starve the broker) nor learn from the wait that one runs.
            VmLock? vmLock = null;
            if (OpCatalog.Find(op) is { ExpectState: true, Tier: { } lockTier } && request["vm"] is JsonValue vmText && vmText.TryGetValue<string>(out var lockText) && Guid.TryParse(lockText, out var lockId))
            {
                caller.Policy.Require(lockTier, lockId, LockLabel(op, request));
                vmLock = LockVm(lockId);
            }

            using var heldLock = vmLock;
            switch (op)
            {
                case "whoami":
                    // No tier: it only tells a caller its own policy, and a client that holds no read grant still needs it. Nothing
                    // about another caller or the config file (its path, its entries) is in it.
                    result = Whoami(caller);
                    break;
                case "capabilities":
                    // No tier: the table says what the broker offers, the same to every caller.
                    result = OpCatalog.ToReply();
                    break;
                case "audit_tail":
                    // A caller's own records only (docs/policy.md). Reading them is inventory, so the read tier, never limited by VM scope.
                    caller.Policy.Require(Tier.Read, null, op);
                    result = AuditTail(caller, request);
                    break;
                case "list_vms":
                    caller.Policy.Require(Tier.Read, null, op);
                    result = JsonSerializer.SerializeToNode(_backend.ListVms(), HyperWardJsonContext.Default.IReadOnlyListVmInfo);
                    break;
                case "subscribe":
                    // Read, never limited by a VM scope: the events and the snapshot are cut down to the scope instead.
                    caller.Policy.Require(Tier.Read, null, op);
                    result = Subscribe(caller, request, stream, rid);
                    break;
                case "vm_power":
                    var vm = ParseVm(request);
                    var actionText = request["action"]?.GetValue<string>();
                    if (!PowerActionNames.TryParse(actionText, out var action))
                    {
                        throw new HyperWardException(
                            ErrorCode.InvalidArgument, $"A request needs \"action\", one of: {PowerActionNames.Known}.");
                    }

                    // The same check as the in-process guard, before the backend, on the caller's own policy.
                    caller.Policy.Require(Tier.Operate, vm, PowerActionNames.ToName(action));
                    RequireState(caller, vm, expected);
                    _backend.SetPower(vm, action);
                    result = new JsonObject { ["vm"] = vm.ToString(), ["action"] = PowerActionNames.ToName(action) };
                    break;
                case "list_checkpoints":
                    var listVm = ParseVm(request);
                    caller.Policy.Require(Tier.Read, listVm, op);
                    result = JsonSerializer.SerializeToNode(_backend.ListCheckpoints(listVm), HyperWardJsonContext.Default.IReadOnlyListCheckpointInfo);
                    break;
                case "create_checkpoint":
                    var createVm = ParseVm(request);
                    var name = request["name"]?.GetValue<string>();
                    if (name is not null)
                    {
                        // The rule every other name here follows: no control or invisible formatting characters (bidi overrides make look-alike names).
                        ProvisionRules.ValidateName(name, "checkpoint");
                    }

                    caller.Policy.Require(Tier.Operate, createVm, op);
                    RequireState(caller, createVm, expected);
                    result = JsonSerializer.SerializeToNode(_backend.CreateCheckpoint(createVm, name), HyperWardJsonContext.Default.CheckpointInfo);
                    break;
                case "apply_checkpoint":
                    var applyVm = ParseVm(request);
                    var applyId = ParseCheckpoint(request);
                    caller.Policy.Require(Tier.Operate, applyVm, op);
                    RequireState(caller, applyVm, expected);
                    _backend.ApplyCheckpoint(applyVm, applyId);
                    result = new JsonObject { ["vm"] = applyVm.ToString(), ["checkpoint"] = applyId.ToString() };
                    break;
                case "delete_checkpoint":
                    var deleteVm = ParseVm(request);
                    var deleteId = ParseCheckpoint(request);
                    caller.Policy.Require(Tier.Destructive, deleteVm, op);
                    RequireState(caller, deleteVm, expected);
                    _backend.DeleteCheckpoint(deleteVm, deleteId);
                    result = new JsonObject { ["vm"] = deleteVm.ToString(), ["checkpoint"] = deleteId.ToString() };
                    break;
                case "get_vm_settings":
                    var settingsVm = ParseVm(request);
                    caller.Policy.Require(Tier.Read, settingsVm, op);
                    result = JsonSerializer.SerializeToNode(_backend.GetVmSettings(settingsVm), HyperWardJsonContext.Default.VmSettings);
                    break;
                case "get_thumbnail":
                    // Read on the VM first, so a refused caller learns nothing about the size fields; then the size limits, in
                    // ThumbnailOperations. The reply is a PNG, base64: pixels only.
                    var thumbVm = ParseVm(request);
                    caller.Policy.Require(Tier.Read, thumbVm, op);
                    result = JsonSerializer.SerializeToNode(
                        ThumbnailOperations.Get(caller.Policy, _backend, thumbVm, OptionalSize(request, "width"), OptionalSize(request, "height")),
                        HyperWardJsonContext.Default.ThumbnailInfo);
                    break;
                case "get_guest_info":
                    var infoVm = ParseVm(request);
                    result = JsonSerializer.SerializeToNode(
                        GuestServiceOperations.GetInfo(caller.Policy, _backend, infoVm), HyperWardJsonContext.Default.GuestInfo);
                    break;
                case "copy_file_to_guest":
                    // The tier on the VM before the request is read, so a refused caller learns nothing about its fields.
                    var copyVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, copyVm, op);
                    var copyRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.GuestCopyRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the copy).");
                    result = JsonSerializer.SerializeToNode(
                        GuestServiceOperations.CopyFile(caller.Policy, _backend, copyVm, copyRequest), HyperWardJsonContext.Default.GuestCopyInfo);
                    break;
                case "get_screen_size":
                    var screenVm = ParseVm(request);
                    result = JsonSerializer.SerializeToNode(
                        ConsoleOperations.GetScreenSize(caller.Policy, _backend, screenVm), HyperWardJsonContext.Default.ScreenSize);
                    break;
                // Console input. The tier on the VM comes first, then the fields, then ConsoleOperations' bounds. No reply, message or
                // record carries what was sent.
                case "type_text":
                    var textVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, textVm, op);
                    result = new JsonObject
                    {
                        ["vm"] = textVm.ToString(),
                        ["typed_chars"] = ConsoleOperations.TypeText(caller.Policy, _backend, textVm, request["text"]?.GetValue<string>()),
                    };
                    break;
                case "press_keys":
                    var keysVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, keysVm, op);
                    var keyNames = (request["keys"] as JsonArray)?.Select(k => k?.GetValue<string>()).ToList();
                    result = new JsonObject { ["vm"] = keysVm.ToString(), ["keys"] = ConsoleOperations.PressKeys(caller.Policy, _backend, keysVm, keyNames) };
                    break;
                case "press_ctrl_alt_del":
                    var cadVm = ParseVm(request);
                    ConsoleOperations.PressCtrlAltDel(caller.Policy, _backend, cadVm);
                    result = new JsonObject { ["vm"] = cadVm.ToString() };
                    break;
                case "type_scancodes":
                    var codesVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, codesVm, op);
                    var scancodes = (request["scancodes"] as JsonArray)?.Select(c => c?.GetValue<int>() ?? -1).ToList();
                    result = new JsonObject { ["vm"] = codesVm.ToString(), ["scancodes"] = ConsoleOperations.TypeScancodes(caller.Policy, _backend, codesVm, scancodes) };
                    break;
                case "move_mouse":
                    var moveVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, moveVm, op);
                    result = JsonSerializer.SerializeToNode(
                        ConsoleOperations.MoveMouse(caller.Policy, _backend, moveVm, RequiredNumber(request, "x"), RequiredNumber(request, "y")),
                        HyperWardJsonContext.Default.ScreenSize);
                    break;
                case "click_mouse":
                    var clickVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, clickVm, op);
                    var button = RequiredNumber(request, "button");
                    ConsoleOperations.ClickMouse(caller.Policy, _backend, clickVm, button);
                    result = new JsonObject { ["vm"] = clickVm.ToString(), ["button"] = button };
                    break;
                case "scroll_mouse":
                    var scrollVm = ParseVm(request);
                    caller.Policy.Require(Tier.GuestExec, scrollVm, op);
                    var delta = RequiredNumber(request, "delta");
                    ConsoleOperations.ScrollMouse(caller.Policy, _backend, scrollVm, delta);
                    result = new JsonObject { ["vm"] = scrollVm.ToString(), ["delta"] = delta };
                    break;
                case "create_vm":
                    // Provision on no VM: a caller with a VM scope is refused here, as in the in-process guard.
                    caller.Policy.Require(Tier.Provision, null, op);
                    var createRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.CreateVmRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the VM to create).");
                    result = JsonSerializer.SerializeToNode(
                        ConfigOperations.CreateVm(caller.Policy, _backend, createRequest), HyperWardJsonContext.Default.VmInfo);
                    break;
                case "create_vhd":
                    // The tier first, so a refused caller learns nothing about the request's shape.
                    caller.Policy.Require(Tier.Provision, null, op);
                    var vhdRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.CreateVhdRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the disk to create).");
                    result = JsonSerializer.SerializeToNode(DiskOperations.CreateVhd(caller.Policy, _backend, vhdRequest, _ownership, OwnerId(caller), _vhd), HyperWardJsonContext.Default.DiskInfo);
                    break;
                case "list_vm_disks":
                    result = JsonSerializer.SerializeToNode(
                        DiskOperations.List(caller.Policy, _backend, ParseVm(request)), HyperWardJsonContext.Default.IReadOnlyListDiskInfo);
                    break;
                case "attach_vm_disk":
                    var attachVm = ParseVm(request);
                    // The tier on the VM first, so a refused caller learns nothing about the request's shape.
                    caller.Policy.Require(Tier.Provision, attachVm, op);
                    RequireState(caller, attachVm, expected);
                    var attachRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.AttachDiskRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the disk to attach).");
                    result = JsonSerializer.SerializeToNode(DiskOperations.Attach(caller.Policy, _backend, attachVm, attachRequest, _vhd, _ownership, OwnerId(caller)), HyperWardJsonContext.Default.DiskInfo);
                    break;
                case "detach_vm_disk":
                    var detachVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, detachVm, op);
                    RequireState(caller, detachVm, expected);
                    var diskId = request["disk"]?.GetValue<string>();
                    DiskOperations.Detach(caller.Policy, _backend, detachVm, diskId, _ownership);
                    result = new JsonObject { ["vm"] = detachVm.ToString(), ["disk"] = diskId };
                    break;
                case "list_vm_dvd_drives":
                    result = JsonSerializer.SerializeToNode(
                        DvdOperations.List(caller.Policy, _backend, ParseVm(request)), HyperWardJsonContext.Default.IReadOnlyListDvdDriveInfo);
                    break;
                case "add_vm_dvd_drive":
                    var dvdAddVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, dvdAddVm, op);
                    RequireState(caller, dvdAddVm, expected);
                    var dvdAdd = request["request"]?.Deserialize(HyperWardJsonContext.Default.AddDvdDriveRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the DVD drive to add; {} takes the defaults).");
                    result = JsonSerializer.SerializeToNode(DvdOperations.Add(caller.Policy, _backend, dvdAddVm, dvdAdd), HyperWardJsonContext.Default.DvdDriveInfo);
                    break;
                case "insert_vm_dvd":
                    var insertVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, insertVm, op);
                    RequireState(caller, insertVm, expected);
                    var iso = request["request"]?.Deserialize(HyperWardJsonContext.Default.InsertIsoRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the ISO to insert).");
                    result = JsonSerializer.SerializeToNode(
                        DvdOperations.Insert(caller.Policy, _backend, insertVm, request["drive"]?.GetValue<string>(), iso, _iso), HyperWardJsonContext.Default.DvdDriveInfo);
                    break;
                case "eject_vm_dvd":
                    var ejectVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, ejectVm, op);
                    RequireState(caller, ejectVm, expected);
                    result = JsonSerializer.SerializeToNode(
                        DvdOperations.Eject(caller.Policy, _backend, ejectVm, request["drive"]?.GetValue<string>()), HyperWardJsonContext.Default.DvdDriveInfo);
                    break;
                case "remove_vm_dvd_drive":
                    var dvdRemoveVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, dvdRemoveVm, op);
                    RequireState(caller, dvdRemoveVm, expected);
                    var dvdRemoveId = request["drive"]?.GetValue<string>();
                    DvdOperations.Remove(caller.Policy, _backend, dvdRemoveVm, dvdRemoveId);
                    result = new JsonObject { ["vm"] = dvdRemoveVm.ToString(), ["drive"] = dvdRemoveId };
                    break;
                case "modify_vm":
                    var modifyVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, modifyVm, op);
                    RequireState(caller, modifyVm, expected);
                    var patch = request["request"]?.Deserialize(HyperWardJsonContext.Default.VmPatch)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the settings to change).");
                    result = JsonSerializer.SerializeToNode(
                        ConfigOperations.ModifyVm(caller.Policy, _backend, modifyVm, patch), HyperWardJsonContext.Default.VmSettings);
                    break;
                case "get_host_settings":
                    result = JsonSerializer.SerializeToNode(ConfigOperations.GetHost(caller.Policy, _backend), HyperWardJsonContext.Default.HostSettings);
                    break;
                case "set_host_settings":
                    caller.Policy.Require(Tier.Provision, null, op);
                    var hostPatch = request["request"]?.Deserialize(HyperWardJsonContext.Default.HostPatch)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the settings to change).");
                    result = JsonSerializer.SerializeToNode(
                        ConfigOperations.SetHost(caller.Policy, _backend, hostPatch), HyperWardJsonContext.Default.HostSettings);
                    break;
                case "delete_vm":
                    var doomedVm = ParseVm(request);
                    caller.Policy.Require(Tier.Destructive, doomedVm, op);
                    RequireState(caller, doomedVm, expected);
                    ConfigOperations.DeleteVm(caller.Policy, _backend, doomedVm, request["name"]?.GetValue<string>());
                    result = new JsonObject { ["vm"] = doomedVm.ToString() };
                    break;
                case "export_vm":
                    var exportVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, exportVm, op);
                    RequireState(caller, exportVm, expected);
                    var exportRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.ExportRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the export).");
                    result = JsonSerializer.SerializeToNode(
                        TransferOperations.Export(caller.Policy, _backend, exportVm, exportRequest), HyperWardJsonContext.Default.ExportInfo);
                    break;
                case "import_vm":
                    caller.Policy.Require(Tier.Provision, null, op);
                    var importRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.ImportRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the import).");
                    result = JsonSerializer.SerializeToNode(
                        TransferOperations.Import(caller.Policy, _backend, importRequest, _vhd, _ownership, OwnerId(caller)), HyperWardJsonContext.Default.VmInfo);
                    break;
                case "list_vswitches":
                    result = JsonSerializer.SerializeToNode(
                        NetworkOperations.ListSwitches(caller.Policy, _backend), HyperWardJsonContext.Default.IReadOnlyListSwitchInfo);
                    break;
                case "create_vswitch":
                    caller.Policy.Require(Tier.Provision, null, op);
                    var switchRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.CreateSwitchRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the switch to create).");
                    result = JsonSerializer.SerializeToNode(
                        NetworkOperations.CreateSwitch(caller.Policy, _backend, switchRequest), HyperWardJsonContext.Default.SwitchInfo);
                    break;
                case "delete_vswitch":
                    caller.Policy.Require(Tier.Destructive, null, op);
                    var doomed = ParseGuid(request, "switch");
                    NetworkOperations.DeleteSwitch(caller.Policy, _backend, doomed);
                    result = new JsonObject { ["switch"] = doomed.ToString() };
                    break;
                case "list_vm_nics":
                    result = JsonSerializer.SerializeToNode(
                        NetworkOperations.ListNics(caller.Policy, _backend, ParseVm(request)), HyperWardJsonContext.Default.IReadOnlyListNicInfo);
                    break;
                case "add_vm_nic":
                    var addVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, addVm, op);
                    RequireState(caller, addVm, expected);
                    var nicRequest = request["request"]?.Deserialize(HyperWardJsonContext.Default.AddNicRequest)
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the adapter to add).");
                    result = JsonSerializer.SerializeToNode(
                        NetworkOperations.AddNic(caller.Policy, _backend, addVm, nicRequest), HyperWardJsonContext.Default.NicInfo);
                    break;
                case "connect_vm_nic":
                    var connectVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, connectVm, op);
                    RequireState(caller, connectVm, expected);
                    var connectNic = request["nic"]?.GetValue<string>();

                    // "switch" must be present: an explicit null disconnects, and a missing or misspelled field is refused
                    // instead of silently disconnecting the adapter.
                    if (!request.ContainsKey("switch"))
                    {
                        throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"switch\" (a switch id, or null to disconnect).");
                    }

                    Guid? connectTo = request["switch"] is null ? null : ParseGuid(request, "switch");
                    NetworkOperations.ConnectNic(caller.Policy, _backend, connectVm, connectNic, connectTo);
                    result = new JsonObject { ["vm"] = connectVm.ToString(), ["nic"] = connectNic, ["switch"] = connectTo?.ToString() };
                    break;
                case "remove_vm_nic":
                    var removeVm = ParseVm(request);
                    caller.Policy.Require(Tier.Provision, removeVm, op);
                    RequireState(caller, removeVm, expected);
                    var removeNic = request["nic"]?.GetValue<string>();
                    NetworkOperations.RemoveNic(caller.Policy, _backend, removeVm, removeNic);
                    result = new JsonObject { ["vm"] = removeVm.ToString(), ["nic"] = removeNic };
                    break;
                case "guest_open":
                    var guestVm = ParseVm(request);
                    var openMs = request["timeout_ms"]?.GetValue<int>() ?? 10_000;
                    var opened = _guests.Open(caller.Owner, caller.Policy, guestVm, TimeSpan.FromMilliseconds(openMs > 0 ? openMs : 10_000));
                    result = new JsonObject { ["session"] = opened };
                    break;
                case "guest_hello":
                    var hello = _guests.Hello(caller.Owner, ParseSession(request));
                    result = new JsonObject { ["agent"] = hello.Agent, ["version"] = hello.Version, ["os"] = hello.Os };
                    break;
                case "guest_start":
                    var startSession = ParseSession(request);
                    var start = request["request"] as JsonObject
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"request\" (the process to start).");
                    var argv = start["argv"]?.AsArray().Select(a => a?.GetValue<string>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "argv holds strings only.")).ToList()
                        ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A start request needs \"argv\".");

                    // Shape errors are the caller's, so they are InvalidArgument here and not an ArgumentException from the guest client.
                    if (argv.Count == 0 || argv.Any(a => a.Contains(' ')))
                    {
                        throw new HyperWardException(ErrorCode.InvalidArgument, "argv names a program and no argument holds a NUL character.");
                    }

                    PtySize? pty = start["pty"] is JsonObject p ? new PtySize(
                        p["cols"]?.GetValue<short>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "pty needs cols and rows."),
                        p["rows"]?.GetValue<short>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "pty needs cols and rows.")) : null;
                    if (pty is { Cols: < 1 } or { Rows: < 1 })
                    {
                        throw new HyperWardException(ErrorCode.InvalidArgument, "Bad terminal size.");
                    }
                    var channel = _guests.Start(caller.Owner, caller.Policy, startSession, argv, start["cwd"]?.GetValue<string>(), pty);
                    result = new JsonObject { ["channel"] = channel };
                    break;
                case "guest_read":
                    var readMs = Math.Clamp(request["timeout_ms"]?.GetValue<int>() ?? 0, 0, MaxGuestReadMs);
                    var ev = _guests.Read(caller.Owner, ParseSession(request), ParseChannel(request), TimeSpan.FromMilliseconds(readMs));
                    result = ev.Kind switch
                    {
                        GuestEventKind.Stdout => new JsonObject { ["kind"] = "stdout", ["data"] = Convert.ToBase64String(ev.Data) },
                        GuestEventKind.Stderr => new JsonObject { ["kind"] = "stderr", ["data"] = Convert.ToBase64String(ev.Data) },
                        GuestEventKind.Exit => new JsonObject { ["kind"] = "exit", ["exit_code"] = ev.ExitCode },
                        _ => new JsonObject { ["kind"] = "error", ["message"] = ev.Message },
                    };
                    break;
                case "guest_write":
                    var writeData = request["data"] is null ? [] : Convert.FromBase64String(request["data"]!.GetValue<string>());
                    _guests.Write(caller.Owner, caller.Policy, ParseSession(request), ParseChannel(request), writeData);
                    result = new JsonObject { ["written"] = writeData.Length };
                    break;
                case "guest_resize":
                    var cols = request["cols"]?.GetValue<int>() ?? 0;
                    var rows = request["rows"]?.GetValue<int>() ?? 0;
                    if (cols is < 1 or > short.MaxValue || rows is < 1 or > short.MaxValue)
                    {
                        throw new HyperWardException(ErrorCode.InvalidArgument, "Bad terminal size.");
                    }

                    _guests.Resize(caller.Owner, ParseSession(request), ParseChannel(request), (short)cols, (short)rows);
                    result = new JsonObject();
                    break;
                case "guest_kill":
                    _guests.Kill(caller.Owner, ParseSession(request), ParseChannel(request));
                    result = new JsonObject();
                    break;
                case "guest_close":
                    _guests.Close(caller.Owner, ParseSession(request));
                    result = new JsonObject();
                    break;
                default:
                    throw new HyperWardException(ErrorCode.InvalidArgument, $"Unknown op '{opHint}'.");
            }

            // A guest read is polled about once a second, so only a failure other than "nothing yet" is worth a line.
            if (op != "guest_read")
            {
                _audit($"{caller.Name} {op}: allowed");
                if (!Write(Outcome(caller, op, rid, request, ErrorCode.Ok, result, approvalId)) && op == "guest_write")
                {
                    _audit($"{caller.Name} guest_write: outcome record NOT written; the audit file is unusable, so guest sessions were closed");
                }
            }

            return new JsonObject { ["ok"] = true, ["result"] = result }.ToJsonString();
        }
        catch (HyperWardException ex) when (op == "guest_read" && ex.Code == ErrorCode.Timeout)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (ApprovalPendingException ex)
        {
            _audit($"{caller.Name} {op}: approval {ex.Entry.Id} needed");
            Write(Outcome(caller, op, rid, request, ErrorCode.ApprovalRequired, null, ex.Entry.Id));
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = (int)ErrorCode.ApprovalRequired,
                ["error"] = $"This request needs an operator's approval and was not run. Approval id {ex.Entry.Id}: {ex.Entry.Summary}. An operator approves it with: hyperward-broker --approve {ex.Entry.Id}. Then repeat the identical request within {(int)(ex.Entry.ExpiresAt - ex.Entry.CreatedAt).TotalMinutes} minutes.",
                ["approval_id"] = ex.Entry.Id,
                ["summary"] = ex.Entry.Summary,
            }.ToJsonString();
        }
        catch (HyperWardException ex)
        {
            Log($"{op}: {ex.Code} {Clip(ex.Message)}");
            return Failed(ex.Code, ex.Message);
        }
        catch (TimeoutException ex)
        {
            Log($"{op}: {Clip(ex.Message)}");
            return Failed(ErrorCode.Timeout, ex.Message);
        }
        catch (GuestAgentException ex)
        {
            Log($"{op}: agent refused: {Clip(ex.Message)}");
            return Failed(ErrorCode.BackendFailure, ex.Message);
        }
        catch (GuestException ex)
        {
            Log($"{op}: {Clip(ex.Message)}");
            return Failed(ErrorCode.Disconnected, ex.Message);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            Log($"{op}: socket {ex.SocketErrorCode}");
            return Failed(ex.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut ? ErrorCode.Timeout : ErrorCode.BackendFailure, $"{ex.Message} ({ex.SocketErrorCode})");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            Log($"{op}: bad request {Clip(ex.Message)}");
            return Failed(ErrorCode.InvalidArgument, "Malformed request.");
        }
        catch (Exception ex)
        {
            // Anything else (a file system error, an overflow) still gets a reply and an audit line, never a dropped connection.
            Log($"{op}: internal error {ex.GetType().Name}: {Clip(ex.Message)}");
            return Failed(ErrorCode.Internal, $"The broker failed to complete {op}: {ex.GetType().Name}.");
        }

        // One decision per request: a bad request past the caller's allowance gets a reply and nothing else (no record, no stderr line).
        bool Quiet()
        {
            if (!bad)
            {
                return false;
            }

            if (quiet is null)
            {
                quiet = !_badRequests.TryTake(caller.Owner, out skipped);
                if (quiet.Value && skipped == 1)
                {
                    _audit($"WARNING {caller.Name} is sending unknown or malformed requests faster than {_config.BadRequestsPerMinute ?? BadRequestLimiter.DefaultPerMinute} a minute: their records are suppressed until it slows down");
                }
            }

            return quiet.Value;
        }

        void Log(string text)
        {
            if (!Quiet())
            {
                _audit($"{caller.Name} {text}");
            }
        }

        string Failed(ErrorCode code, string message)
        {
            if (!Quiet())
            {
                var record = Outcome(caller, op, rid, request, code, null, approvalId);
                if (opHint is not null)
                {
                    record["op_hint"] = opHint;
                }

                if (skipped > 0)
                {
                    record["suppressed"] = skipped;
                }

                Write(record);
            }

            return Fail(code, message);
        }
    }

    /// <summary>
    /// Holds a request that needs approval, or lets it through once an operator has approved this exact request for this caller.
    /// Throws <see cref="ApprovalPendingException"/> to hold it. Returns the id of the approval it used.
    /// </summary>
    private string RequireApproval(Caller caller, string op, JsonObject request, ApprovalOps.Spec spec)
    {
        var vm = spec.NamesVm ? ParseVm(request) : (Guid?)null;
        caller.Policy!.Require(spec.Tier, vm, op);
        if (_auditLog is not null && !_auditLog.IsHealthy(out var unhealthy, force: true))
        {
            // Approval is evidence first: an approval that cannot be written down is not asked for and not honoured.
            CloseGuestsAfterAuditFailure();
            throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be used ({Clip(unhealthy, 200)}), so {op} is refused while it needs approval. Reads still work.");
        }

        GateResult result;
        try
        {
            result = _approvals.Gate(caller.Owner, caller.Name, op, ApprovalStore.HashRequest(request), () => ApprovalSummary.Build(op, request, vm is { } id ? VmNameOrNull(id) : null), IdsOf(request));
        }
        catch (ApprovalJournalException)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be written, so {op} is refused while it needs approval. Reads still work.");
        }

        switch (result.Kind)
        {
            case GateKind.Proceed:
                return result.Entry!.Id;
            case GateKind.Pending:
                throw new ApprovalPendingException(result.Entry!);
            case GateKind.Denied:
                throw new HyperWardException(ErrorCode.PolicyDenied, $"An operator denied approval {result.Entry!.Id} for this request. It stays refused until that entry lapses.");
            default:
                throw new HyperWardException(ErrorCode.PolicyDenied, $"{op} needs approval and this account already has {_config.ApprovalMaxPending} approvals waiting. Wait for an operator or for them to lapse.");
        }
    }

    private string? VmNameOrNull(Guid id)
    {
        try
        {
            return _backend.ListVms().FirstOrDefault(v => v.Id == id)?.Name;
        }
        catch (HyperWardException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> IdsOf(JsonObject request)
    {
        var ids = new Dictionary<string, string>();
        foreach (var field in IdFields)
        {
            if (request[field] is JsonValue value && IdText(value) is { } text)
            {
                ids[field] = text;
            }
        }

        return ids;
    }

    /// <summary>The audit line for an approval event: who asked, what, and (for a decision or a use) who approved.</summary>
    private static JsonObject ApprovalRecord(ApprovalEvent e)
    {
        var entry = e.Entry;
        var record = new JsonObject
        {
            ["phase"] = "approval",
            ["event"] = e.Kind.ToString().ToLowerInvariant(),
            ["approval_id"] = entry.Id,
            ["caller"] = entry.CallerName,
            ["sid"] = entry.CallerSid,
            ["op"] = entry.Op,
            ["request_sha256"] = entry.RequestHash,
        };
        if (entry.Ids.Count > 0)
        {
            var ids = new JsonObject();
            foreach (var (key, value) in entry.Ids)
            {
                ids[key] = value;
            }

            record["ids"] = ids;
        }

        var approverName = e.ApproverName ?? (e.Kind == ApprovalEventKind.Consumed ? entry.DeciderName : null);
        var approverSid = e.ApproverSid ?? (e.Kind == ApprovalEventKind.Consumed ? entry.DeciderSid : null);
        if (approverName is not null)
        {
            record["approver"] = approverName;
            record["approver_sid"] = approverSid;
        }

        return record;
    }

    /// <summary>Thrown inside <see cref="Handle"/> to answer a held request with its approval id.</summary>
    private sealed class ApprovalPendingException(ApprovalEntry entry) : Exception
    {
        public ApprovalEntry Entry { get; } = entry;
    }

    private NamedPipeServerStream CreateAdminPipe(PipeSecurity security, bool first) =>
        NamedPipeServerStreamAcl.Create(
            _pipeName + AdminPipeSuffix, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, first ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance : PipeOptions.Asynchronous, 0, 0, security);

    private Task RunAdminAsync(NamedPipeServerStream pipe, PipeSecurity security, CancellationToken cancel) =>
        AcceptAsync(pipe, () => CreateAdminPipe(security, first: false), connected => ServeAdminAsync(connected, cancel), cancel);

    private async Task ServeAdminAsync(NamedPipeServerStream pipe, CancellationToken cancel)
    {
        await using (pipe)
        {
            try
            {
                Operator? who = null;
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                while (!cancel.IsCancellationRequested)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    var line = await ReadLineAsync(reader, timeout.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        return;
                    }

                    who ??= IdentifyOperator(pipe);
                    var reply = WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () => HandleAdmin(who, line));
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), cancel).ConfigureAwait(false);
                    await pipe.FlushAsync(cancel).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
            {
                _audit($"admin connection ended: {ex.GetType().Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                // Nothing may fail silently on the operator's pipe: an operator waiting for a reply needs to see why there is none in the log.
                _audit($"admin connection failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Reads who is on the operator's pipe from the connection. Groups lists the groups that are enabled in the token; a deny-only group (Administrators in a filtered token) is not among them.</summary>
    private static Operator IdentifyOperator(NamedPipeServerStream pipe)
    {
        Operator? found = null;
        pipe.RunAsClient(() =>
        {
            using var id = WindowsIdentity.GetCurrent();
            var sids = new List<string> { id.User!.Value };
            sids.AddRange(id.Groups!.Select(g => g.Value));
            found = new Operator(id.Name, id.User.Value, sids);
        });
        return found!;
    }

    /// <summary>Whether an operator may use the admin pipe: an enabled Administrators group in the token, or the service account itself.</summary>
    internal bool IsOperator(Operator who) =>
        string.Equals(who.Sid, _serviceSid, StringComparison.OrdinalIgnoreCase)
        || who.EnabledSids.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Handles one line on the operator's pipe: <c>{"op":"pending"}</c>, <c>{"op":"approve","id":"..."}</c> or <c>{"op":"deny","id":"..."}</c>.
    /// An approval or denial is written to the audit file first and does not happen if that write fails.
    /// </summary>
    internal string HandleAdmin(Operator who, string line)
    {
        if (!IsOperator(who))
        {
            _audit($"refused operator {who.Name}: not an administrator");
            return Fail(ErrorCode.PolicyDenied, "Only Administrators and the service account may approve.");
        }

        try
        {
            var request = JsonNode.Parse(line) as JsonObject ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request is a JSON object.");
            var op = request["op"]?.GetValue<string>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"op\".");
            if (op == "pending")
            {
                var list = new JsonArray(_approvals.Pending().Select(e => (JsonNode)new JsonObject
                {
                    ["id"] = e.Id,
                    ["caller"] = e.CallerName,
                    ["sid"] = e.CallerSid,
                    ["op"] = e.Op,
                    ["state"] = e.State.ToString().ToLowerInvariant(),
                    ["summary"] = e.Summary,
                    ["seconds_left"] = Math.Max(0, (int)(e.ExpiresAt - _approvals.Now).TotalSeconds),
                }).ToArray());
                return new JsonObject { ["ok"] = true, ["result"] = list }.ToJsonString();
            }

            if (op is not ("approve" or "deny"))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Unknown op '{Prefix(op)}'. Use pending, approve or deny.");
            }

            var id = request["id"]?.GetValue<string>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"id\".");
            if (_auditLog is not null && !_auditLog.IsHealthy(out var unhealthy, force: true))
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"The audit log cannot be used ({Clip(unhealthy, 200)}), so nothing was approved or denied.");
            }

            ApprovalEntry? entry;
            var kind = op == "approve" ? _approvals.Approve(id, who.Name, who.Sid, out entry) : _approvals.Deny(id, who.Name, who.Sid, out entry);
            switch (kind)
            {
                case DecisionKind.NotFound:
                    throw new HyperWardException(ErrorCode.NotFound, $"No pending approval '{ApprovalSummary.Clean(id, 40)}': it never existed, has lapsed or was used.");
                case DecisionKind.WrongState:
                    throw new HyperWardException(ErrorCode.InvalidState, $"Approval {entry!.Id} is already {entry.State.ToString().ToLowerInvariant()}.");
            }

            _audit($"operator {who.Name} {op} {entry!.Id} ({entry.CallerName} {entry.Op})");
            return new JsonObject
            {
                ["ok"] = true,
                ["result"] = new JsonObject { ["id"] = entry.Id, ["state"] = entry.State.ToString().ToLowerInvariant(), ["caller"] = entry.CallerName, ["summary"] = entry.Summary },
            }.ToJsonString();
        }
        catch (ApprovalJournalException)
        {
            return Fail(ErrorCode.BackendFailure, "The audit log cannot be written, so nothing was approved or denied.");
        }
        catch (HyperWardException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return Fail(ErrorCode.InvalidArgument, "Malformed request.");
        }
    }

    /// <summary>
    /// The operations that are written down before they run, and refused if that write fails: everything that changes a VM, the
    /// host, a disk, a switch or a checkpoint, and opening or starting something in a guest. <c>guest_write</c> gets an outcome
    /// record and a cheap gate instead (one fsync per keystroke batch is too many): it needs the audit log's cached health flag,
    /// and when the log stops being writable every guest session is closed, because a session opened earlier would otherwise keep
    /// sending commands to a shell whose <c>started</c> record is in a file that can no longer be written. <c>guest_kill</c> stays
    /// open: it only reduces what is running.
    /// </summary>
    private static readonly HashSet<string> Gated =
    [
        "vm_power", "create_checkpoint", "apply_checkpoint", "delete_checkpoint", "create_vm", "create_vhd", "attach_vm_disk",
        "detach_vm_disk", "modify_vm", "set_host_settings", "delete_vm", "export_vm", "import_vm", "create_vswitch", "delete_vswitch",
        "add_vm_nic", "connect_vm_nic", "remove_vm_nic", "guest_open", "guest_start", "copy_file_to_guest",
        "add_vm_dvd_drive", "insert_vm_dvd", "eject_vm_dvd", "remove_vm_dvd_drive",
        "type_text", "press_keys", "press_ctrl_alt_del", "type_scancodes", "move_mouse", "click_mouse", "scroll_mouse",
    ];

    /// <summary>Every op the broker serves, and the only strings a record, a stderr line or an error text may carry as an op.</summary>
    internal static readonly HashSet<string> KnownOps =
    [
        .. Gated,
        "whoami", "capabilities", "audit_tail", "subscribe", "list_vms", "list_checkpoints", "get_vm_settings", "get_thumbnail", "list_vm_disks", "get_host_settings", "list_vswitches",
        "list_vm_nics", "list_vm_dvd_drives", "get_screen_size", "get_guest_info", "guest_hello", "guest_read", "guest_write", "guest_resize", "guest_kill", "guest_close",
    ];

    /// <summary>The longest part of an unknown op that is shown.</summary>
    private const int OpHintChars = 32;

    /// <summary>A short, printable prefix of caller text: control and non-ASCII characters become '?', and a cut ends in "~".</summary>
    internal static string Prefix(string text)
    {
        var sb = new StringBuilder(OpHintChars + 1);
        foreach (var c in text.Take(OpHintChars))
        {
            sb.Append(c is >= ' ' and <= '~' ? c : '?');
        }

        if (text.Length > OpHintChars)
        {
            sb.Append('~');
        }

        return sb.ToString();
    }

    /// <summary>Caller-influenced text for a log line: control characters become spaces and it is cut at <paramref name="max"/>.</summary>
    internal static string Clip(string? text, int max = 300)
    {
        if (text is null)
        {
            return "";
        }

        var cut = text.Length > max ? text[..max] + "~" : text;
        return string.Create(cut.Length, cut, static (span, src) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = char.IsControl(src[i]) ? ' ' : src[i];
            }
        });
    }

    private void CloseGuestsAfterAuditFailure()
    {
        var closed = _guests.CloseAll();
        if (closed > 0)
        {
            _audit($"AUDIT FILE UNUSABLE: closed {closed} guest session(s); no guest session runs while the audit file cannot be written");
        }
    }

    /// <summary>The request fields that carry ids. Nothing else of a request goes in the audit file: no paths, names, argv, stdin or output.</summary>
    private static readonly string[] IdFields = ["vm", "checkpoint", "switch", "nic", "disk", "drive", "session", "channel"];

    private JsonObject Whoami(Caller caller)
    {
        var policy = caller.Policy!;
        var limits = policy.Limits;
        return new JsonObject
        {
            ["caller"] = caller.Name,
            ["server"] = _serviceName,
            ["tiers"] = new JsonArray(policy.Granted.Order().Select(t => (JsonNode)TierNames.ToName(t)).ToArray()),
            ["vms"] = policy.VmScope is { } scope ? new JsonArray(scope.Select(v => (JsonNode)v.ToString()).ToArray()) : null,
            ["matched"] = caller.Matched,
            ["limits"] = new JsonObject
            {
                ["memory_mb"] = limits.MemoryMb,
                ["processors"] = limits.Processors,
                ["vms"] = limits.Vms,
                ["disk_gb"] = limits.DiskGb,
                ["fixed_disks"] = limits.AllowFixedDisks,
            },
            ["paths"] = new JsonArray(policy.Paths.Roots.Select(r => (JsonNode)r).ToArray()),
            ["export_paths"] = new JsonArray(policy.ExportPaths.Roots.Select(r => (JsonNode)r).ToArray()),
            ["copy_paths"] = new JsonArray(policy.CopyPaths.Roots.Select(r => (JsonNode)r).ToArray()),
            // The operations this caller's requests would be held for an operator's approval; empty when none.
            ["approval_ops"] = new JsonArray(ApprovalOps.All.Where(op => _config.NeedsApproval(caller.Sids, op)).Select(op => (JsonNode)op).ToArray()),
            ["switches"] = new JsonObject
            {
                ["types"] = new JsonArray(policy.Switches.AllowedTypes.Order(StringComparer.Ordinal).Select(t => (JsonNode)t).ToArray()),
                ["ids"] = new JsonArray(policy.Switches.AllowedIds.Order().Select(i => (JsonNode)i.ToString()).ToArray()),
                ["adapters"] = new JsonArray(policy.Switches.AllowedAdapters.Order(StringComparer.OrdinalIgnoreCase).Select(a => (JsonNode)a).ToArray()),
            },
            ["trust_existing_disks"] = policy.TrustExistingDisks,
            // Whether a reader of existing disks' headers is set up; never where it is.
            ["vhd_inspector"] = _vhd is not NoVhdInspector,
            ["iso_inspector"] = _iso is not NoIsoInspector,
            ["broker_version"] = BrokerVersion,
            ["protocol_version"] = OpCatalog.ProtocolVersion,
        };
    }

    /// <summary>The broker's own version (its assembly version, three parts).</summary>
    public static string BrokerVersion { get; } = typeof(BrokerServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private JsonObject AuditTail(Caller caller, JsonObject request)
    {
        var limit = DefaultAuditTail;
        if (request["limit"] is { } limitNode)
        {
            limit = limitNode is JsonValue lv && lv.TryGetValue<int>(out var asked) && asked >= 1
                ? Math.Min(asked, MaxAuditTail)
                : throw new HyperWardException(ErrorCode.InvalidArgument, $"\"limit\" is a whole number from 1 to {MaxAuditTail}.");
        }

        long? before = null;
        if (request["before"] is { } beforeNode)
        {
            before = beforeNode is JsonValue bv && bv.TryGetValue<long>(out var cursor) && cursor >= 1
                ? cursor
                : throw new HyperWardException(ErrorCode.InvalidArgument, "\"before\" is a sequence number from an earlier audit_tail reply.");
        }

        if (_auditLog is null)
        {
            return new JsonObject { ["enabled"] = false, ["records"] = new JsonArray(), ["next_before"] = null, ["corrupt_lines"] = 0 };
        }

        AuditLog.Page page;
        try
        {
            page = _auditLog.ReadOwn(caller.Owner, limit, before);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "The audit log could not be read.");
        }

        return new JsonObject
        {
            ["enabled"] = true,
            ["records"] = new JsonArray(page.Records.Select(r => (JsonNode)r).ToArray()),
            ["next_before"] = page.NextBefore,
            ["corrupt_lines"] = page.CorruptLines,
        };
    }

    private bool Write(JsonObject record)
    {
        if (_auditLog is null)
        {
            return true;
        }

        if (_auditLog.TryAppend(record, out var error))
        {
            return true;
        }

        _audit($"AUDIT FILE WRITE FAILED ({_auditLog.Path}) for {record["op"]} {record["rid"]}: {Clip(error)}");
        CloseGuestsAfterAuditFailure();
        return false;
    }

    private static JsonObject NewRecord(Caller caller, string phase, string op, string rid, JsonObject? request, string? approvalId = null)
    {
        var record = new JsonObject { ["phase"] = phase, ["rid"] = rid, ["caller"] = caller.Name, ["sid"] = caller.Owner, ["op"] = op };
        if (approvalId is not null)
        {
            record["approval_id"] = approvalId;
        }

        var ids = new JsonObject();
        if (request is not null)
        {
            foreach (var field in IdFields)
            {
                if (request[field] is JsonValue value)
                {
                    // What does not look like an id is shown as "?": that something was sent matters, what it said does not.
                    ids[field] = IdText(value) ?? "?";
                }
            }
        }

        if (ids.Count > 0)
        {
            record["ids"] = ids;
        }

        // Console input can be a password, so a record says how much was sent and nothing of what.
        if (InputLength(op, request) is { } length)
        {
            record["length"] = length;
        }

        return record;
    }

    private static int? InputLength(string op, JsonObject? request)
    {
        try
        {
            return op switch
            {
                "type_text" => request?["text"] is JsonValue text && text.TryGetValue<string>(out var s) ? s.Length : null,
                "press_keys" => (request?["keys"] as JsonArray)?.Count,
                "type_scancodes" => (request?["scancodes"] as JsonArray)?.Count,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null; // An escaped lone surrogate cannot be read as a string; see IdText.
        }
    }

    private static string? IdText(JsonValue value)
    {
        try
        {
            if (value.TryGetValue<string>(out var s))
            {
                // A GUID, or a short ASCII token (adapter and disk ids from the backend); nothing else is an id.
                return Guid.TryParse(s, out var guid) ? guid.ToString() : s.Length is > 0 and <= MaxIdChars && s.All(IsTokenChar) ? s : null;
            }

            var number = value.ToJsonString();
            return number.Length is > 0 and <= 20 && number.All(c => c is >= '0' and <= '9' or '-') ? number : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // An escaped lone surrogate cannot be read as a string. This runs while the reply for that very request is
            // being built, so it must not throw: the field is simply left out of the audit record.
            return null;
        }
    }

    private const int MaxIdChars = 64;

    private static bool IsTokenChar(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or ':' or '{' or '}' or '\\' or '-';

    private static JsonObject Outcome(Caller caller, string op, string rid, JsonObject? request, ErrorCode code, JsonNode? result, string? approvalId = null)
    {
        var record = NewRecord(caller, "outcome", op, rid, request, approvalId);
        record["code"] = (int)code;
        record["outcome"] = code.ToString();

        // The id of what a create made. Only an id: the result's other fields are not copied.
        if (result is JsonObject o && o["id"] is JsonValue id && IdText(id) is { } created)
        {
            record["result_id"] = created;
        }

        return record;
    }

    /// <summary>Touches every object in the tree so a repeated member surfaces here as ArgumentException (the caller maps it), not later.</summary>
    private static void RejectRepeatedMembers(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var member in o)
                {
                    RejectRepeatedMembers(member.Value);
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    RejectRepeatedMembers(item);
                }

                break;
        }
    }

    /// <summary>The states <c>expect_state</c> may name: the ones <c>list_vms</c> reports, spelled the way it spells them. Not <c>Unknown</c>, which says nothing.</summary>
    private static readonly VmState[] ExpectableStates = [VmState.Running, VmState.Off, VmState.Saved, VmState.Paused, VmState.Transitioning];

    /// <summary>The text of the states <c>expect_state</c> accepts, for error messages.</summary>
    internal static string ExpectableStateNames { get; } = string.Join(", ", ExpectableStates.Select(s => s.ToString()));

    /// <summary>
    /// Reads <c>expect_state</c>: absent is null; present must be exactly one of <see cref="ExpectableStateNames"/> (a string, with the
    /// case <c>list_vms</c> uses), and only an operation the table marks <see cref="OpInfo.ExpectState"/> may carry it, because a
    /// precondition the broker ignored would be a guard the caller believed was there.
    /// </summary>
    private static VmState? ParseExpectState(JsonObject request, string op)
    {
        if (!request.ContainsKey("expect_state"))
        {
            return null;
        }

        if (OpCatalog.Find(op) is not { ExpectState: true })
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{op} does not take \"expect_state\". Check \"capabilities\" for the operations that do.");
        }

        if (request["expect_state"] is JsonValue v && v.TryGetValue<string>(out var text))
        {
            foreach (var state in ExpectableStates)
            {
                if (string.Equals(text, state.ToString(), StringComparison.Ordinal))
                {
                    return state;
                }
            }
        }

        throw new HyperWardException(ErrorCode.InvalidArgument, $"\"expect_state\" is one of: {ExpectableStateNames}.");
    }

    /// <summary>
    /// Refuses the request with <see cref="ErrorCode.InvalidState"/> unless the VM is in the state the request expects now. Called after
    /// the caller's tier is checked and under the VM's lock. A caller that holds no read grant is not told the actual state.
    /// </summary>
    private void RequireState(Caller caller, Guid vm, VmState? expected)
    {
        if (expected is not { } want)
        {
            return;
        }

        var info = _backend.ListVms().FirstOrDefault(v => v.Id == vm)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"No VM {vm}. list_vms shows the VMs that exist.");
        if (info.State != want)
        {
            var actual = caller.Policy!.Allows(Tier.Read, vm) ? $"is {info.State}" : "is not in that state";
            throw new HyperWardException(ErrorCode.InvalidState, $"expect_state was {want} and the VM {actual}, so nothing was changed.");
        }
    }

    private VmLock LockVm(Guid vm) => new(_vmLocks[(uint)vm.GetHashCode() % VmLockStripes]);

    private readonly struct VmLock : IDisposable
    {
        private readonly object _stripe;

        public VmLock(object stripe)
        {
            _stripe = stripe;
            Monitor.Enter(stripe);
        }

        public void Dispose() => Monitor.Exit(_stripe);
    }

    /// <summary>Where a connection's handler leaves the subscription a <c>subscribe</c> opened, so the connection loop can switch to pushing events.</summary>
    internal sealed class StreamSlot
    {
        /// <summary>The open subscription, or null.</summary>
        internal VmSubscription? Subscription { get; set; }

        /// <summary>The request id of the <c>subscribe</c> that opened it, for the record written when it ends.</summary>
        internal string? Rid { get; set; }
    }

    private JsonObject Subscribe(Caller caller, JsonObject request, StreamSlot? stream, string rid)
    {
        foreach (var (key, _) in request)
        {
            if (key is not "op")
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "subscribe takes no members besides \"op\".");
            }
        }

        if (stream is null)
        {
            throw new HyperWardException(ErrorCode.InvalidState, "subscribe needs a connection to push events on.");
        }

        var subscription = _events.Subscribe(caller.Owner, caller.Policy!);
        stream.Subscription = subscription;
        stream.Rid = rid;
        return new JsonObject
        {
            ["poll_ms"] = _config.EventPollInterval > TimeSpan.Zero ? (int)_config.EventPollInterval.TotalMilliseconds : 0,
            ["queue"] = _config.SubscriberQueueEvents,
            ["vms"] = JsonSerializer.SerializeToNode(subscription.Snapshot, HyperWardJsonContext.Default.IReadOnlyListVmInfo),
        };
    }

    /// <summary>
    /// Writes a subscription's events to its connection until it ends, then the closing line and an audit record. It ends when the
    /// queue was closed (the subscriber fell behind, or the broker is stopping), when a write stalls for
    /// <see cref="VmEventHub.WriteStallMs"/>, or when the client closes the connection or sends anything.
    /// </summary>
    private async Task PumpEventsAsync(Caller caller, StreamSlot stream, VmSubscription subscription, NamedPipeServerStream pipe, StreamReader reader, CancellationToken cancel)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        string? clientSaid = null;
        var watcher = Task.Run(async () =>
        {
            try
            {
                clientSaid = await ReadLineAsync(reader, done.Token).ConfigureAwait(false) is null ? "client" : "request";
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
            {
                clientSaid ??= done.IsCancellationRequested ? null : "client";
            }

            await done.CancelAsync().ConfigureAwait(false);
        }, CancellationToken.None);

        var reason = "client";
        try
        {
            await foreach (var ev in subscription.Events.ReadAllAsync(done.Token).ConfigureAwait(false))
            {
                await WriteLineAsync(pipe, ev.ToJsonString(), done.Token).ConfigureAwait(false);
                subscription.CountSent();
            }

            // The queue ended before the connection did: the broker closed it (overflow, shutdown).
            reason = subscription.Reason ?? "client";
            await TryWriteClosingAsync(pipe, new JsonObject { ["event"] = "closed", ["reason"] = reason }.ToJsonString()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            reason = cancel.IsCancellationRequested ? "shutdown" : clientSaid ?? "stalled";
            if (clientSaid == "request")
            {
                await TryWriteClosingAsync(pipe, Fail(ErrorCode.InvalidState, "This connection is a subscription and takes no requests. Close it to unsubscribe.")).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            reason = "client";
        }
        finally
        {
            subscription.Close(reason);
            subscription.Dispose();
            await done.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
        }

        _audit($"{caller.Name} subscribe: ended ({reason}, {subscription.Sent} event(s))");
        var record = NewRecord(caller, "ended", "subscribe", stream.Rid ?? "", null);
        record["reason"] = reason;
        record["events"] = subscription.Sent;
        Write(record);
    }

    private void EndOrphanedSubscription(Caller caller, StreamSlot stream, VmSubscription subscription)
    {
        subscription.Close("client");
        subscription.Dispose();
        _audit($"{caller.Name} subscribe: ended (client, reply not delivered)");
        var record = NewRecord(caller, "ended", "subscribe", stream.Rid ?? "", null);
        record["reason"] = "client";
        record["events"] = 0;
        Write(record);
    }

    private static async Task WriteLineAsync(Stream pipe, string line, CancellationToken cancel)
    {
        // A client that stops reading must not hold the connection (and its queue) for ever: a write that does not finish is a stall.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(VmEventHub.WriteStallMs);
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), limit.Token).ConfigureAwait(false);
            await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException("stalled");
        }
    }

    /// <summary>Best effort: the closing line is a courtesy to a client that is still there, and never holds the teardown for more than two seconds.</summary>
    private static async Task TryWriteClosingAsync(Stream pipe, string line)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), limit.Token).ConfigureAwait(false);
            await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    /// <summary>The name a refusal before the VM lock carries: the power action's own (as the policy has always named it) when it parses, else the op.</summary>
    private static string LockLabel(string op, JsonObject request) =>
        op == "vm_power" && request["action"] is JsonValue a && a.TryGetValue<string>(out var text) && PowerActionNames.TryParse(text, out var action)
            ? PowerActionNames.ToName(action)
            : op;

    private static Guid ParseVm(JsonObject request) =>
        Guid.TryParse(request["vm"]?.GetValue<string>(), out var id)
            ? id
            : throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"vm\" (a VM id).");

    /// <summary>An optional whole-number field: null when absent, and anything but a whole number is refused.</summary>
    private static int? OptionalSize(JsonObject request, string field) =>
        request[field] is null
            ? null
            : request[field] is JsonValue v && v.TryGetValue<int>(out var n)
                ? n
                : throw new HyperWardException(ErrorCode.InvalidArgument, $"\"{field}\" is a whole number of pixels.");

    private static int RequiredNumber(JsonObject request, string field) =>
        request[field] is JsonValue v && v.TryGetValue<int>(out var n)
            ? n
            : throw new HyperWardException(ErrorCode.InvalidArgument, $"A request needs \"{field}\", a whole number.");

    private static long ParseSession(JsonObject request) =>
        request["session"]?.GetValue<long>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"session\".");

    private static uint ParseChannel(JsonObject request) =>
        request["channel"]?.GetValue<uint>() ?? throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"channel\".");

    private static Guid ParseGuid(JsonObject request, string field) =>
        Guid.TryParse(request[field]?.GetValue<string>(), out var id)
            ? id
            : throw new HyperWardException(ErrorCode.InvalidArgument, $"A request needs \"{field}\" (an id).");

    private static Guid ParseCheckpoint(JsonObject request) =>
        Guid.TryParse(request["checkpoint"]?.GetValue<string>(), out var id)
            ? id
            : throw new HyperWardException(ErrorCode.InvalidArgument, "A request needs \"checkpoint\" (a checkpoint id).");

    private static string Fail(ErrorCode code, string message) =>
        new JsonObject { ["ok"] = false, ["code"] = (int)code, ["error"] = Clip(message, 600) }.ToJsonString();

    /// <summary>Who is on the operator's pipe: name, user SID and every SID the token carries enabled.</summary>
    internal sealed record Operator(string Name, string Sid, IReadOnlyCollection<string> EnabledSids);

    /// <summary>A connection's identity: the name and every SID its token carries, and its policy (null refuses).</summary>
    internal sealed record Caller(string Name, IReadOnlyCollection<string> Sids, Policy? Policy, int Matched = 1)
    {
        /// <summary>Who owns the guest sessions this caller opens: its user SID, the first one in its token.</summary>
        public string Owner => Sids.First();
    }
}
