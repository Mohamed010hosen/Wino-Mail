#nullable enable
using System;
using System.Threading;

namespace Wino.Core.Domain.Models.Platform;

// Personal build: a login launch starts without a window. Background workers never touch WinUI.
public sealed class MailWindowActivity
{
    private int _visible;

    public bool IsVisible => Volatile.Read(ref _visible) != 0;

    public event Action? Changed;

    public void SetVisible(bool visible)
    {
        var next = visible ? 1 : 0;
        if (Interlocked.Exchange(ref _visible, next) != next)
            Changed?.Invoke();
    }
}
