#nullable enable
using System;
using System.Threading;

namespace Wino.Core.Domain.Models.Platform;

// Personal build: a login launch starts without a window. Background workers never touch WinUI.
public sealed class MailWindowActivity
{
    private int _active;

    public bool IsActive => Volatile.Read(ref _active) != 0;

    public event Action? Changed;

    public void SetActive(bool active)
    {
        var next = active ? 1 : 0;
        if (Interlocked.Exchange(ref _active, next) != next)
            Changed?.Invoke();
    }
}
