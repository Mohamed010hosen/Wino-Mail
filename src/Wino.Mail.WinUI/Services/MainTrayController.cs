using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Wino.Core.Domain;

namespace Wino.Mail.WinUI.Services;

// Personal build: a native icon opens mail directly. No companion window, voice host or content queries.
internal sealed partial class MainTrayController : IDisposable
{
    private readonly NativeTrayIcon _icon;

    public MainTrayController(DispatcherQueue dispatcher, Func<Task> openMail, Func<Task> markAllRead, Func<Task> exit)
    {
        IReadOnlyList<NativeTrayIcon.NativeTrayMenuItem> menu = new NativeTrayIcon.NativeTrayMenuItem[]
        {
            new(Translator.SystemTrayMenu_ShowWino, openMail, IsDefault: true),
            new(Translator.FolderOperation_MarkAllAsRead + "…", markAllRead),
            NativeTrayIcon.NativeTrayMenuItem.Separator(),
            new(Translator.SystemTrayMenu_ExitWino, exit)
        };

        _icon = new NativeTrayIcon(
            dispatcher,
            Path.Combine(AppContext.BaseDirectory, "Assets", "Wino_Icon.ico"),
            "Wino Mail",
            () => menu,
            openMail,
            openMail,
            unreadIconPath: Path.Combine(AppContext.BaseDirectory, "Assets", "Wino_Icon_Unread.ico"));
        _icon.Show();
    }

    public void SetUnreadIndicator(bool isVisible) => _icon.SetUnreadIndicator(isVisible);

    public void Dispose() => _icon.Dispose();
}
