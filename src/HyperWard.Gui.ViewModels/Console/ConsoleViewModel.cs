namespace HyperWard.Gui.ViewModels;

public enum ConsoleState
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting,

    /// <summary>The last connection failed or broke; <see cref="ConsoleViewModel.Status"/> says why.</summary>
    Failed,
}

/// <summary>What the shell needs to offer a console: why it cannot, and how to open one.</summary>
/// <param name="Unavailable">Null when a console can be opened, else the reason the button is disabled.</param>
/// <param name="Open">Opens the window for a VM (id and name).</param>
public sealed record ConsoleFeature(string? Unavailable, Action<Guid, string> Open);

/// <summary>
/// One console window: one VM's screen, keyboard and mouse, straight to this computer's Hyper-V service with the signed-in user's own
/// rights. The broker, its policy and its audit have no part in it. Used from one thread (the UI's), where its properties change;
/// only <see cref="FrameReady"/> is raised on the session's thread.
/// </summary>
public sealed class ConsoleViewModel : ObservableObject
{
    /// <summary>The longest clipboard text that is typed; more is refused whole.</summary>
    public const int MaxTyped = 4096;

    private readonly IRdpvmApi _api;
    private readonly IConsolePins _pins;
    private readonly Guid _vmId;
    private readonly SynchronizationContext _ui;
    private readonly HashSet<(byte Scancode, uint Flags)> _keys = [];
    private readonly HashSet<uint> _buttons = [];
    private ConsoleSession? _session;
    private (ushort X, ushort Y) _pointer;
    private ConsoleState _state = ConsoleState.Disconnected;
    private string _status = "Not connected.";
    private bool _enhanced;
    private bool _playSound = true;
    private readonly Func<IAudioOutput> _audio;

    public ConsoleViewModel(IRdpvmApi api, IConsolePins pins, Guid vmId, string vmName, Func<IAudioOutput>? audio = null)
    {
        _audio = audio ?? (static () => new WaveOutAudio());
        _api = api;
        _pins = pins;
        _vmId = vmId;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        Title = $"Console: {DisplayText.Clean(vmName)}";
        Connect = new UiAction("ConsoleConnect", "Connect", () => _session is null ? null : "Already connected or connecting.", () => Now(Open));
        Disconnect = new UiAction("ConsoleDisconnect", "Disconnect", () => State == ConsoleState.Connected ? null : "Not connected.", () => Now(Stop));
        Cancel = new UiAction("ConsoleCancel", "Cancel", () => State == ConsoleState.Connecting ? null : "No connection is being made.", () => Now(Stop));
        TypeClipboard = new UiAction("ConsoleTypeClipboard", "Type clipboard", () => State == ConsoleState.Connected ? null : "Not connected.", () => Now(() => TypeText(Clipboard())));
        CtrlAltDel = new UiAction("CtrlAltDel", "Ctrl+Alt+Del", () => State == ConsoleState.Connected ? null : "Not connected.", () => Now(SendCtrlAltDel));
    }

    /// <summary>A new picture is waiting in <see cref="Frame"/>. Raised on the session's thread.</summary>
    public event EventHandler? FrameReady;

    public string Title { get; }

    public UiAction Connect { get; }

    public UiAction Disconnect { get; }

    public UiAction Cancel { get; }

    public UiAction CtrlAltDel { get; }

    /// <summary>Types the clipboard's text into the guest, for passwords and commands that cannot be pasted there.</summary>
    public UiAction TypeClipboard { get; }

    /// <summary>Reads this computer's clipboard; set by the window. Null or empty when it holds no text.</summary>
    public Func<string?> Clipboard { get; set; } = static () => null;

    /// <summary>The picture of the current or last connection, or null before the first.</summary>
    public FrameBuffer? Frame { get; private set; }

    /// <summary>The enhanced session instead of the basic console; chosen while not connected.</summary>
    public bool Enhanced
    {
        get => _enhanced;
        set
        {
            if (CanChooseMode)
            {
                Set(ref _enhanced, value);
                Raise(nameof(HasSound));
            }
        }
    }

    public bool CanChooseMode => _session is null;

    /// <summary>Whether this window can play sound at all: the mode is enhanced and the library carries audio.</summary>
    public bool HasSound => Enhanced && _api.SupportsAudio;

    /// <summary>Play the guest's sound on this computer. Can be changed while connected.</summary>
    public bool PlaySound
    {
        get => _playSound;
        set
        {
            if (Set(ref _playSound, value) && _session is not null)
            {
                _session.Muted = !value;
            }
        }
    }

    public ConsoleState State
    {
        get => _state;
        private set
        {
            if (Set(ref _state, value))
            {
                Raise(nameof(HasNoScreen));
                Refresh();
            }
        }
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    /// <summary>True when the last picture must not be shown as if it were the screen now.</summary>
    public bool HasNoScreen => State != ConsoleState.Connected;

    /// <summary>Completes when the current connection's thread has ended; completed when there is none.</summary>
    public Task Completion => _session?.Completion ?? Task.CompletedTask;

    /// <summary>A key message's strokes. True when they were the release chord, Ctrl+Alt+Left: give the keyboard back.</summary>
    public bool Key(IReadOnlyList<KeyStroke> strokes)
    {
        if (State != ConsoleState.Connected)
        {
            return false;
        }

        foreach (var stroke in strokes)
        {
            if (stroke is { Scancode: KeyStroke.LeftArrow, IsRelease: false } && Held(KeyStroke.Control) && Held(KeyStroke.Alt))
            {
                ReleaseAll();
                return true;
            }

            var key = (stroke.Scancode, stroke.Flags & ~KeyStroke.Release);
            if (stroke.IsRelease)
            {
                _keys.Remove(key);
            }
            else
            {
                _keys.Add(key);
            }

            Post(new ConsoleInput(ConsoleInputKind.Key, stroke));
        }

        return false;
    }

    /// <summary>
    /// Types text as characters, so the guest's keyboard layout does not change it. Line breaks inside it are Enter and tabs are
    /// Tab; line breaks at its end are left off, so that copying a line never submits it. The text is not kept or shown.
    /// </summary>
    public void TypeText(string? text)
    {
        if (State != ConsoleState.Connected)
        {
            return;
        }

        var typed = text?.ReplaceLineEndings("\n").TrimEnd('\n') ?? "";
        if (typed.Length == 0)
        {
            Status = "The clipboard holds no text.";
            return;
        }

        if (typed.Length > MaxTyped)
        {
            Status = $"The clipboard's text is longer than {MaxTyped} characters; nothing was typed.";
            return;
        }

        // A held Ctrl or Alt would turn the characters into chords.
        ReleaseAll();
        foreach (var character in typed)
        {
            if (character is '\n' or '\t')
            {
                var code = character == '\n' ? KeyStroke.Enter : KeyStroke.Tab;
                Post(new ConsoleInput(ConsoleInputKind.Key, new KeyStroke(code)));
                Post(new ConsoleInput(ConsoleInputKind.Key, new KeyStroke(code, KeyStroke.Release)));
            }
            else if (!char.IsControl(character))
            {
                Post(new ConsoleInput(ConsoleInputKind.Unicode, Character: character));
            }
        }

        Status = "Typed the clipboard's text.";
    }

    public void MouseMove(ushort x, ushort y)
    {
        _pointer = (x, y);
        Post(new ConsoleInput(ConsoleInputKind.Move, X: x, Y: y));
    }

    /// <summary>A press or release of an <c>RDPVM_BUTTON_*</c> button.</summary>
    public void MouseButton(uint button, bool down, ushort x, ushort y)
    {
        // A release is sent only for a press that was: a click that began outside the picture presses nothing.
        if (State != ConsoleState.Connected || (!down && !_buttons.Contains(button)))
        {
            return;
        }

        _ = down ? _buttons.Add(button) : _buttons.Remove(button);
        _pointer = (x, y);
        Post(new ConsoleInput(ConsoleInputKind.Button, Button: button, Down: down, X: x, Y: y));
    }

    public void Wheel(int delta, ushort x, ushort y) => Post(new ConsoleInput(ConsoleInputKind.Wheel, Delta: Math.Clamp(delta, -32767, 32767), X: x, Y: y));

    /// <summary>Releases the mouse buttons held, when the view loses the mouse.</summary>
    public void ReleaseButtons()
    {
        foreach (var button in _buttons.ToArray())
        {
            MouseButton(button, down: false, _pointer.X, _pointer.Y);
        }
    }

    /// <summary>Releases every key and button held, when the view loses focus, so that none stays down in the guest.</summary>
    public void ReleaseAll()
    {
        ReleaseButtons();
        foreach (var (scancode, flags) in _keys)
        {
            Post(new ConsoleInput(ConsoleInputKind.Key, new KeyStroke(scancode, flags | KeyStroke.Release)));
        }

        _keys.Clear();
    }

    /// <summary>Ends the connection, if any, and completes when its thread has.</summary>
    public Task CloseAsync()
    {
        Stop();
        return Completion;
    }

    private static Task Now(Action act)
    {
        act();
        return Task.CompletedTask;
    }

    private bool Held(byte scancode) => _keys.Any(k => k.Scancode == scancode && (k.Flags & KeyStroke.Extended1) == 0);

    private void Post(ConsoleInput input)
    {
        if (State == ConsoleState.Connected)
        {
            _session?.Post(input);
        }
    }

    private void Refresh()
    {
        Raise(nameof(CanChooseMode));
        Connect.Refresh();
        Disconnect.Refresh();
        Cancel.Refresh();
        CtrlAltDel.Refresh();
        TypeClipboard.Refresh();
    }

    private void SendCtrlAltDel()
    {
        // In an enhanced session the guest's Remote Desktop takes Ctrl+Alt+End for its security screen.
        var last = Enhanced ? KeyStroke.End : KeyStroke.Delete;
        KeyStroke[] down = [new(KeyStroke.Control), new(KeyStroke.Alt), new(last, KeyStroke.Extended)];
        Key(down);
        Key([.. down.Reverse().Select(k => k with { Flags = k.Flags | KeyStroke.Release })]);
    }

    private void Open()
    {
        if (_session is not null)
        {
            return;
        }

        ConsoleSession? session = null;
        session = new ConsoleSession(_api, _pins, _vmId, Enhanced)
        {
            Audio = _audio,
            Muted = !PlaySound,
            Stage = text => OnUi(session, () =>
            {
                if (State == ConsoleState.Connecting)
                {
                    Status = $"Connecting: {DisplayText.Clean(text)}";
                }
            }),
            Connected = () => OnUi(session, () =>
            {
                if (State == ConsoleState.Connecting)
                {
                    State = ConsoleState.Connected;
                    Status = $"Connected ({(Enhanced ? "enhanced session" : "basic console")}). Ctrl+Alt+Left releases the keyboard.";
                }
            }),
            FrameReady = () => FrameReady?.Invoke(this, EventArgs.Empty),
            Ended = end => OnUi(session, () => OnEnded(end)),
        };
        _session = session;
        Frame = session.Frame;
        Status = "Connecting...";
        State = ConsoleState.Connecting;
        Refresh();
        session.Start();
    }

    private void Stop()
    {
        if (_session is null || State == ConsoleState.Disconnecting)
        {
            return;
        }

        ReleaseAll();
        Status = State == ConsoleState.Connecting ? "Cancelling..." : "Disconnecting...";
        State = ConsoleState.Disconnecting;
        _session.Stop();
    }

    private void OnEnded(ConsoleEnd end)
    {
        _session = null;
        _keys.Clear();
        _buttons.Clear();
        Status = end.Error ?? (end.ByServer ? "The server ended the connection." : "Disconnected.");
        State = end.Error is null ? ConsoleState.Disconnected : ConsoleState.Failed;
        // The state may be the one it already had, and the session is gone either way.
        Refresh();
    }

    // Callbacks of a session that has been replaced are dropped.
    private void OnUi(ConsoleSession? session, Action act) => _ui.Post(
        _ =>
        {
            if (session is not null && ReferenceEquals(session, _session))
            {
                act();
            }
        },
        null);
}
