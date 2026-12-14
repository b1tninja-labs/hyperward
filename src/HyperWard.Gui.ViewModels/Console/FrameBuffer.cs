namespace HyperWard.Gui.ViewModels;

/// <summary>
/// The last picture of the guest's screen, BGRA, top row first. The session thread writes it and the view reads it, each under the
/// same lock. It holds screen contents: nothing may log or save it.
/// </summary>
public sealed class FrameBuffer
{
    /// <summary>No console is wider or higher than this; a server that says so is not believed.</summary>
    public const int MaxSide = 8192;

    private readonly object _gate = new();
    private byte[] _pixels = [];
    private RdpvmRect _dirty;
    private bool _pending;
    private int _width;
    private int _height;

    public int Width
    {
        get
        {
            lock (_gate)
            {
                return _width;
            }
        }
    }

    public int Height
    {
        get
        {
            lock (_gate)
            {
                return _height;
            }
        }
    }

    /// <summary>Hands the picture and what changed since the last take to <paramref name="draw"/>. False when nothing changed.</summary>
    public bool Take(Action<byte[], int, int, RdpvmRect> draw)
    {
        lock (_gate)
        {
            _pending = false;
            if (_dirty.Width == 0)
            {
                return false;
            }

            draw(_pixels, _width, _height, _dirty);
            _dirty = default;
            return true;
        }
    }

    /// <summary>
    /// Copies what an update changed. True when the view should be told: there is something new and it has not already been told of
    /// something it has not yet taken.
    /// </summary>
    internal bool Apply(IRdpvmApi api, RdpvmHandle handle, in RdpvmUpdate update, out int status)
    {
        status = RdpvmStatus.Ok;
        if (update.Width == 0 || update.Height == 0)
        {
            return false;
        }

        if (update.Width > MaxSide || update.Height > MaxSide)
        {
            status = RdpvmStatus.Size;
            return false;
        }

        var (width, height) = ((int)update.Width, (int)update.Height);
        lock (_gate)
        {
            var rect = update.Dirty;
            if (width != _width || height != _height)
            {
                (_width, _height) = (width, height);
                _pixels = new byte[width * height * 4];
                _dirty = default;
                rect = new RdpvmRect(0, 0, update.Width, update.Height);
            }

            if (rect.Width == 0 || rect.Height == 0)
            {
                return false;
            }

            status = api.CopyFrame(handle, update.Width, update.Height, rect, _pixels, (uint)(width * 4));
            if (status != RdpvmStatus.Ok)
            {
                return false;
            }

            _dirty = Union(_dirty, rect);
            var tell = !_pending;
            _pending = true;
            return tell;
        }
    }

    private static RdpvmRect Union(RdpvmRect a, RdpvmRect b)
    {
        if (a.Width == 0)
        {
            return b;
        }

        var (left, top) = (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y));
        return new RdpvmRect(left, top, Math.Max(a.X + a.Width, b.X + b.Width) - left, Math.Max(a.Y + a.Height, b.Y + b.Height) - top);
    }
}
