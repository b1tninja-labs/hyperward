using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>
/// An error reply from the broker, or a connection that failed. It is a <see cref="HyperWardException"/> with the broker's code,
/// so code written against the in-process library catches it unchanged. A broker that stops mid-call is
/// <see cref="ErrorCode.Disconnected"/>, and the call is not repeated: it may have taken effect.
/// </summary>
public sealed class BrokerException : HyperWardException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">The broker's code.</param>
    /// <param name="message">The broker's message, verbatim.</param>
    /// <param name="approvalId">The id an operator approves with, for <see cref="ErrorCode.ApprovalRequired"/>.</param>
    /// <param name="approvalSummary">The broker's one-line description of the held request.</param>
    /// <param name="cause">The failure underneath, for a connection error.</param>
    public BrokerException(ErrorCode code, string message, string? approvalId = null, string? approvalSummary = null, Exception? cause = null)
        : base(code, message)
    {
        ApprovalId = approvalId;
        ApprovalSummary = approvalSummary;
        Cause = cause;
    }

    /// <summary>The id the operator approves with (<c>hyperward-broker --approve &lt;id&gt;</c>), set only for <see cref="ErrorCode.ApprovalRequired"/>.</summary>
    public string? ApprovalId { get; }

    /// <summary>The broker's description of the held request, set only for <see cref="ErrorCode.ApprovalRequired"/>.</summary>
    public string? ApprovalSummary { get; }

    /// <summary>The failure underneath a connection error, or null.</summary>
    public Exception? Cause { get; }

    /// <summary>True when the broker holds the request for an operator's approval and ran nothing.</summary>
    public bool IsApprovalRequired => Code == ErrorCode.ApprovalRequired;
}
