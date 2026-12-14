using System.Collections.ObjectModel;
using System.Text;
using HyperWard.Broker.Client;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>How a broker code reads on screen (docs/gui-design.md section 6): words, the code name and the broker's own message.</summary>
public static class ErrorText
{
    /// <summary>The broker's spelling of a code, such as <c>POLICY_DENIED</c>.</summary>
    public static string CodeName(ErrorCode code)
    {
        var name = new StringBuilder();
        foreach (var c in code.ToString())
        {
            if (char.IsUpper(c) && name.Length > 0)
            {
                name.Append('_');
            }

            name.Append(char.ToUpperInvariant(c));
        }

        return name.ToString();
    }

    public static string Words(ErrorCode code) => code switch
    {
        ErrorCode.Ok => "Done",
        ErrorCode.PolicyDenied => "Denied: not allowed",
        ErrorCode.ApprovalRequired => "Waiting for an operator",
        ErrorCode.InvalidArgument or ErrorCode.AlreadyExists => "Rejected",
        ErrorCode.InvalidState => "Wrong state",
        ErrorCode.NotImplemented => "Not available on this host",
        ErrorCode.Disconnected => "Connection lost: the request may have taken effect",
        _ => "Error",
    };

    public static string Describe(HyperWardException error)
    {
        var message = DisplayText.Clean(error.Message, 600);
        if (error is BrokerException { IsApprovalRequired: true } held)
        {
            message += $" (approval id {DisplayText.Clean(held.ApprovalId)}: {DisplayText.Clean(held.ApprovalSummary, 600)})";
        }

        return message;
    }
}

/// <summary>One row of the activity pane.</summary>
public sealed class ActivityEntry(string operation, string target) : ObservableObject
{
    private string _result = "Running";
    private string _message = "";

    public DateTimeOffset Time { get; } = DateTimeOffset.Now;

    public string Operation { get; } = operation;

    public string Target { get; } = DisplayText.Clean(target);

    /// <summary>What UI Automation reads for the row.</summary>
    public string AccessibleName => $"{Operation} {Target}: {Result}. {Message}".TrimEnd();

    /// <summary>Words and, for an error, the code name. Never only a color.</summary>
    public string Result
    {
        get => _result;
        private set
        {
            if (Set(ref _result, value))
            {
                Raise(nameof(AccessibleName));
            }
        }
    }

    public string Message
    {
        get => _message;
        private set
        {
            if (Set(ref _message, value))
            {
                Raise(nameof(AccessibleName));
            }
        }
    }

    public ErrorCode? Code { get; private set; }

    public void Succeed()
    {
        Code = ErrorCode.Ok;
        Result = ErrorText.Words(ErrorCode.Ok);
    }

    public void Fail(HyperWardException error)
    {
        Code = error.Code;
        Message = ErrorText.Describe(error);
        Result = $"{ErrorText.Words(error.Code)} ({ErrorText.CodeName(error.Code)})";
    }

    /// <summary>The GUI itself did not send the request.</summary>
    public void Stop(string why)
    {
        Result = "Not sent";
        Message = DisplayText.Clean(why, 600);
    }
}

/// <summary>What was asked and what came back, newest first.</summary>
public sealed class ActivityLog
{
    private const int Most = 500;

    public ObservableCollection<ActivityEntry> Entries { get; } = [];

    public ActivityEntry Add(string operation, string target)
    {
        var entry = new ActivityEntry(operation, target);
        Entries.Insert(0, entry);
        if (Entries.Count > Most)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }

        return entry;
    }
}
