using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The WMI event source: the pure indication mapping, the lifecycle over a fake subscribe seam, and the opt-in switch. Nothing here touches Hyper-V.</summary>
public sealed class WmiVmEventSourceTests
{
    private static readonly Guid VmId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static CimInstance Props(string cls, params (string Key, object? Value)[] values) =>
        new(cls, values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase));

    private static CimInstance Vm(string? name = null, object? state = null, string caption = "Virtual Machine", string? elementName = "web") =>
        Props(
            "Msvm_ComputerSystem",
            ("Name", name ?? VmId.ToString()),
            ("ElementName", elementName),
            ("EnabledState", state ?? (ushort)2),
            ("Caption", caption));

    private static CimInstance Event(string cls, CimInstance? target) =>
        Props(cls, ("TargetInstance", target));

    [Fact]
    public void Modification_maps_to_the_vm_through_the_list_decode_path()
    {
        var change = VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Vm(state: (ushort)3)));
        Assert.NotNull(change);
        Assert.Equal(VmId, change.Value.Id);
        Assert.Equal(new VmInfo(VmId, "web", VmState.Off, 0, 0, 0), change.Value.Vm);
    }

    [Fact]
    public void Creation_maps_to_the_vm()
    {
        var change = VmIndicationMapper.Map(Event(VmIndicationMapper.Creation, Vm()));
        Assert.Equal(VmState.Running, change!.Value.Vm!.State);
    }

    [Fact]
    public void Deletion_maps_to_a_change_with_no_vm()
    {
        var change = VmIndicationMapper.Map(Event(VmIndicationMapper.Deletion, Vm()));
        Assert.Equal(new VmIndication(VmId, null), change);
    }

    [Fact]
    public void The_hosting_computer_system_row_is_ignored_in_every_event_kind()
    {
        foreach (var kind in new[] { VmIndicationMapper.Creation, VmIndicationMapper.Modification, VmIndicationMapper.Deletion })
        {
            Assert.Null(VmIndicationMapper.Map(Event(kind, Vm(caption: "Hosting Computer System"))));
        }
    }

    [Fact]
    public void A_name_that_is_not_a_guid_is_ignored()
    {
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Vm(name: "HOSTNAME"))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Deletion, Vm(name: "HOSTNAME"))));
    }

    [Fact]
    public void Missing_or_malformed_properties_are_ignored_not_guessed()
    {
        Assert.Null(VmIndicationMapper.Map(null));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, null)));
        Assert.Null(VmIndicationMapper.Map(Props(VmIndicationMapper.Modification)));
        Assert.Null(VmIndicationMapper.Map(Event("__ExtrinsicEvent", Vm())));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Props("Win32_Process", ("Name", VmId.ToString()), ("EnabledState", (ushort)2), ("ElementName", "x")))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Props("Msvm_ComputerSystem", ("Name", VmId.ToString()), ("ElementName", "web")))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Vm(elementName: null))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Vm(state: "not a number"))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Vm(state: -1))));
    }

    [Fact]
    public void The_queries_cover_all_three_kinds_with_a_small_within()
    {
        Assert.Equal(3, WmiVmEvents.Queries.Count);
        foreach (var kind in new[] { VmIndicationMapper.Creation, VmIndicationMapper.Modification, VmIndicationMapper.Deletion })
        {
            Assert.Contains(WmiVmEvents.Queries, q => q == $"SELECT * FROM {kind} WITHIN {WmiVmEvents.WithinSeconds} WHERE TargetInstance ISA 'Msvm_ComputerSystem'");
        }

        Assert.InRange(WmiVmEvents.WithinSeconds, 1, 2);
    }

    private sealed class FakeSubscribe
    {
        public int Opens { get; private set; }

        public int Disposes { get; private set; }

        public Action<CimInstance>? Indicate { get; private set; }

        public Action<Exception>? Error { get; private set; }

        public Exception? OpenFailure { get; set; }

        public IDisposable Open(Action<CimInstance> onIndication, Action<Exception> onError)
        {
            if (OpenFailure is not null)
            {
                throw OpenFailure;
            }

            Opens++;
            Indicate = onIndication;
            Error = onError;
            return new Handle(this);
        }

        private sealed class Handle(FakeSubscribe owner) : IDisposable
        {
            public void Dispose() => owner.Disposes++;
        }
    }

    private static bool WaitFor(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
        }

        return condition();
    }

    [Fact]
    public void Indications_reach_the_hub_callback_and_junk_does_not()
    {
        var fake = new FakeSubscribe();
        using var source = new WmiVmEventSource(fake.Open);
        var seen = new List<VmChange>();
        source.Start(seen.Add, _ => { });

        fake.Indicate!(Event(VmIndicationMapper.Modification, Vm(state: (ushort)3)));
        fake.Indicate!(Event(VmIndicationMapper.Modification, Vm(caption: "Hosting Computer System")));
        fake.Indicate!(Event(VmIndicationMapper.Deletion, Vm()));

        Assert.Equal(2, seen.Count);
        Assert.Equal(VmState.Off, seen[0].Vm!.State);
        Assert.Null(seen[1].Vm);
    }

    [Fact]
    public void A_subscription_error_goes_to_the_failure_callback()
    {
        var fake = new FakeSubscribe();
        using var source = new WmiVmEventSource(fake.Open);
        Exception? failure = null;
        source.Start(_ => { }, ex => failure = ex);
        var boom = new InvalidOperationException("provider ended");
        fake.Error!(boom);
        Assert.Same(boom, failure);
    }

    [Fact]
    public void Start_twice_is_refused_and_a_start_failure_propagates_for_the_hub_to_fall_back()
    {
        var fake = new FakeSubscribe();
        using var source = new WmiVmEventSource(fake.Open);
        source.Start(_ => { }, _ => { });
        Assert.Throws<InvalidOperationException>(() => source.Start(_ => { }, _ => { }));

        var failing = new FakeSubscribe { OpenFailure = new UnauthorizedAccessException("no rights") };
        using var other = new WmiVmEventSource(failing.Open);
        Assert.Throws<UnauthorizedAccessException>(() => other.Start(_ => { }, _ => { }));
    }

    [Fact]
    public void Stop_releases_the_subscription_late_callbacks_do_nothing_and_start_works_again()
    {
        var fake = new FakeSubscribe();
        using var source = new WmiVmEventSource(fake.Open);
        var seen = new List<VmChange>();
        var failures = 0;
        source.Start(seen.Add, _ => failures++);
        var staleIndicate = fake.Indicate!;
        var staleError = fake.Error!;

        source.Stop();
        Assert.True(WaitFor(() => fake.Disposes == 1));
        staleIndicate(Event(VmIndicationMapper.Modification, Vm()));
        staleError(new InvalidOperationException("late"));
        Assert.Empty(seen);
        Assert.Equal(0, failures);

        source.Start(seen.Add, _ => failures++);
        Assert.Equal(2, fake.Opens);
        fake.Indicate!(Event(VmIndicationMapper.Modification, Vm()));
        Assert.Single(seen);
    }

    [Fact]
    public void Dispose_stops_once_and_refuses_a_later_start()
    {
        var fake = new FakeSubscribe();
        var source = new WmiVmEventSource(fake.Open);
        source.Start(_ => { }, _ => { });
        source.Dispose();
        source.Dispose();
        Assert.True(WaitFor(() => fake.Disposes == 1));
        Assert.Throws<ObjectDisposedException>(() => source.Start(_ => { }, _ => { }));
    }

    [Fact]
    public void Stop_does_not_wait_for_the_handle_so_a_handler_blocked_on_the_hub_lock_cannot_deadlock_it()
    {
        var release = new ManualResetEventSlim();
        var source = new WmiVmEventSource((_, _) => new BlockingHandle(release));
        source.Start(_ => { }, _ => { });
        var stop = new Thread(source.Stop);
        stop.Start();
        Assert.True(stop.Join(2000));
        release.Set();
    }

    private sealed class BlockingHandle(ManualResetEventSlim release) : IDisposable
    {
        public void Dispose() => release.Wait(5000);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("poll")]
    [InlineData("1")]
    public void Without_the_wmi_switch_there_is_no_source(string? value)
    {
        Assert.Null(WmiVmEventSource.FromEnvironment(name => name == "HYPERWARD_VM_EVENTS" ? value : null));
    }

    [Theory]
    [InlineData("wmi")]
    [InlineData("WMI")]
    [InlineData(" Wmi ")]
    public void The_wmi_switch_selects_the_source(string value)
    {
        using var source = WmiVmEventSource.FromEnvironment(name => name == "HYPERWARD_VM_EVENTS" ? value : null);
        Assert.IsType<WmiVmEventSource>(source);
    }

    [Fact]
    public void An_unrecognised_value_warns_and_selects_nothing()
    {
        string? said = null;
        Assert.Null(WmiVmEventSource.FromEnvironment(_ => "etw", v => said = v));
        Assert.Equal("etw", said);
    }

    [Fact]
    public void The_hub_applies_a_wmi_event_and_falls_back_to_polling_when_the_subscription_ends()
    {
        var fake = new FakeSubscribe();
        var backend = new InMemoryBackend([new VmInfo(VmId, "web", VmState.Off, 2, 512, 0)]);
        var log = new List<string>();
        using var hub = new VmEventHub(backend, TimeSpan.Zero, 4, 16, log.Add, new WmiVmEventSource(fake.Open), TimeSpan.FromHours(1));
        using var sub = hub.Subscribe("S-1-5-21-1-2-3-1001", new Policy([Tier.Read]));
        Assert.Equal(1, fake.Opens);

        fake.Indicate!(Event(VmIndicationMapper.Modification, Vm(state: (ushort)2)));
        Assert.True(sub.Events.TryRead(out var ev));
        Assert.Equal("state", (string?)ev!["change"]);

        fake.Error!(new InvalidOperationException("gone"));
        Assert.Contains(log, l => l.StartsWith("event source failed", StringComparison.Ordinal));
    }
}
