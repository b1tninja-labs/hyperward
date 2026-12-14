using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>
/// A client for the broker's separate <b>admin pipe</b> (<c>&lt;pipe&gt;-admin</c>): list the requests held for an operator's approval,
/// approve one, or deny one. Only an elevated administrator and the broker's service account can open that pipe, and the broker checks
/// the same again on every line, so a management GUI running as an ordinary caller gets <see cref="ErrorCode.AccessDenied"/> from
/// <see cref="ConnectAsync"/>. This is for an operator's tool; no caller screen should offer it
/// (<c>docs/gui-design.md</c>, <c>docs/policy.md</c> "Operator approval").
/// </summary>
public sealed class BrokerAdminClient : IDisposable, IAsyncDisposable
{
    /// <summary>What the broker adds to the caller pipe's name to name the admin pipe.</summary>
    public const string PipeSuffix = "-admin";

    private readonly BrokerTransport _transport;

    /// <summary>Creates a client for the admin pipe that goes with a broker's caller pipe name.</summary>
    public BrokerAdminClient(BrokerClientOptions? options = null)
    {
        options ??= new BrokerClientOptions();
        _transport = new BrokerTransport(options.PipeName + PipeSuffix, options.Timeout);
    }

    /// <summary>Creates a client and connects, so a missing admin pipe (no approval is configured) or a refused account fails here.</summary>
    public static async Task<BrokerAdminClient> ConnectAsync(BrokerClientOptions? options = null, CancellationToken cancel = default)
    {
        var client = new BrokerAdminClient(options);
        try
        {
            await client._transport.WarmUpAsync(cancel).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return client;
    }

    /// <summary>The requests held for approval, with the seconds each has left.</summary>
    public async Task<IReadOnlyList<PendingApproval>> PendingAsync(CancellationToken cancel = default)
    {
        var result = await _transport.SendAsync(new JsonObject { ["op"] = "pending" }, cancel).ConfigureAwait(false);
        return [.. Wire.Array(result, "pending").Select(PendingApproval.Parse)];
    }

    /// <summary>Approves a held request. The caller then repeats the identical request once and it runs.</summary>
    /// <exception cref="BrokerException"><see cref="ErrorCode.NotFound"/> if the id never existed, lapsed or was used; <see cref="ErrorCode.InvalidState"/> if it was already decided.</exception>
    public Task<ApprovalDecision> ApproveAsync(string id, CancellationToken cancel = default) => Decide("approve", id, cancel);

    /// <summary>Denies a held request.</summary>
    public Task<ApprovalDecision> DenyAsync(string id, CancellationToken cancel = default) => Decide("deny", id, cancel);

    private async Task<ApprovalDecision> Decide(string op, string id, CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var result = await _transport.SendAsync(new JsonObject { ["op"] = op, ["id"] = id }, cancel).ConfigureAwait(false);
        return ApprovalDecision.Parse(result);
    }

    /// <inheritdoc />
    public void Dispose() => _transport.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
