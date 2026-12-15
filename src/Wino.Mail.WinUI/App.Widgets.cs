using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Wino.Core.Domain.Enums;

namespace Wino.Mail.WinUI;

public partial class App
{
    // Personal build: an activation from an old pinned widget can only open mail.
    private Task HandleWidgetActionAsync(string action, string? value)
        => ExecuteOnActivationUiThreadAsync(ActivatePreferredWindowAsync);

    private async Task OpenSettingsPageAsync(WinoPage page)
    {
        // Building a new shell straight into Settings crashes Native AOT builds, so a
        // closed app first comes up in Mail and lets that shell load.
        if (!HasShellWindow())
        {
            await EnsureShellWindowAsync(WinoApplicationMode.Mail, activateWindow: true);

            var dispatcherQueue = GetActivationDispatcherQueue();
            var shellLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () => shellLoaded.SetResult()) == true)
                await shellLoaded.Task;
        }

        await EnsureShellWindowAsync(
            WinoApplicationMode.Settings,
            activateWindow: true,
            activationParameter: page);
    }
}
