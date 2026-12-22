using System.Runtime.InteropServices;

namespace HandyPlaylistPlayer.Media.Mpv;

/// <summary>
/// An mpv instance that is destroyed only when no call uses it any more: closing the app can overtake a call, or the
/// event loop, on another thread. A call that comes after that does nothing.
/// </summary>
internal sealed class MpvHandle : SafeHandle
{
    private readonly Action<IntPtr> _destroy;

    public MpvHandle(IntPtr mpv, Action<IntPtr> destroy) : base(IntPtr.Zero, ownsHandle: true)
    {
        _destroy = destroy;
        SetHandle(mpv);
    }

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        _destroy(handle);
        return true;
    }

    /// <summary>Returns <paramref name="closed"/> without calling when mpv is gone.</summary>
    public T Use<T>(Func<IntPtr, T> call, T closed)
    {
        var entered = false;
        try
        {
            try { DangerousAddRef(ref entered); }
            catch (ObjectDisposedException) { return closed; }
            return call(handle);
        }
        finally
        {
            if (entered) DangerousRelease();
        }
    }

    public void Use(Action<IntPtr> call) => Use(mpv => { call(mpv); return true; }, false);
}
