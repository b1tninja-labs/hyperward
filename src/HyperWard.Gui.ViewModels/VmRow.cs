using System.Globalization;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One VM in the list. Updated in place, so selection and focus stay put across refreshes.</summary>
public sealed class VmRow : ObservableObject
{
    private VmInfo _info;
    private bool _isBusy;

    public VmRow(VmInfo info) => _info = info;

    public Guid Id => _info.Id;

    /// <summary>The name as the host has it. Never bind to this; bind to <see cref="Name"/>.</summary>
    public string RawName => _info.Name;

    public string Name => DisplayText.Clean(_info.Name);

    public string ShortId => _info.Id.ToString("N")[..8];

    public VmState State => _info.State;

    public int Generation => _info.Generation;

    public long MemoryMb => _info.MemoryAssignedMb;

    public string Uptime => _info.UptimeSeconds <= 0 ? "" : TimeSpan.FromSeconds(Math.Min(_info.UptimeSeconds, 3_000_000_000)).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>What UI Automation reads for the row.</summary>
    public string AccessibleName => $"{Name}, {State}";

    /// <summary>An operation on this VM is under way; only this VM's controls wait for it.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set => Set(ref _isBusy, value);
    }

    /// <summary>What UI Automation reads for a combo box item, which would otherwise be this type's name.</summary>
    public override string ToString() => AccessibleName;

    public void Update(VmInfo info)
    {
        if (_info != info)
        {
            _info = info;
            Raise(string.Empty);
        }
    }
}
