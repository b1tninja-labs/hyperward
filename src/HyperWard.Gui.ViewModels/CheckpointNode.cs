using System.Collections.ObjectModel;
using System.Globalization;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One checkpoint in the tree of screen 3.3. Addressed by <see cref="Id"/>, never by name.</summary>
public sealed class CheckpointNode(CheckpointInfo info) : ObservableObject
{
    // The last second DateTimeOffset can hold; a stray value from a host must not throw.
    private const long LastSecond = 253_402_300_799;

    private bool _isSelected;

    public Guid Id => info.Id;

    /// <summary>The name as the host has it. Never bind to this; bind to <see cref="Name"/>.</summary>
    public string RawName => info.Name;

    public string Name => DisplayText.Clean(info.Name);

    public string ShortId => info.Id.ToString("N")[..8];

    public string Created => DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(info.CreatedUnix, 0, LastSecond)).UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>What UI Automation reads for the item. Names need not be unique, so the short id is part of it.</summary>
    public string AccessibleName => $"{Name}, created {Created}, id {ShortId}";

    public ObservableCollection<CheckpointNode> Children { get; } = [];

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>
    /// The tree by <see cref="CheckpointInfo.ParentId"/>, oldest first. A checkpoint whose parent is not listed is a root, and so is one
    /// where a loop of parents is cut, so every checkpoint appears exactly once whatever the host reports.
    /// </summary>
    internal static IReadOnlyList<CheckpointNode> Tree(IReadOnlyList<CheckpointInfo> checkpoints)
    {
        var ordered = checkpoints.DistinctBy(c => c.Id).OrderBy(c => c.CreatedUnix).ToList();
        var nodes = ordered.ToDictionary(c => c.Id, c => new CheckpointNode(c));
        var parents = new Dictionary<Guid, Guid>();
        var roots = new List<CheckpointNode>();
        foreach (var checkpoint in ordered)
        {
            if (checkpoint.ParentId is { } parent && nodes.TryGetValue(parent, out var above) && !Reaches(parent, checkpoint.Id))
            {
                parents[checkpoint.Id] = parent;
                above.Children.Add(nodes[checkpoint.Id]);
            }
            else
            {
                roots.Add(nodes[checkpoint.Id]);
            }
        }

        return roots;

        // True when following the links made so far from one checkpoint arrives at the other.
        bool Reaches(Guid from, Guid target)
        {
            while (from != target)
            {
                if (!parents.TryGetValue(from, out from))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
