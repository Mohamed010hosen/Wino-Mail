using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Wino.Core.Domain;
using Wino.Core.Domain.Entities.Mail;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Extensions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Folders;
using Wino.Core.Domain.Models.MailItem;
using Wino.Mail.ViewModels.Requests;
using Wino.Mail.WinUI.Activation;
using Wino.Services.Interfaces;

namespace Wino.Mail.WinUI;

public partial class App
{
    // Personal build: copy immediately. A failed copy must leave the message unread.
    internal async Task CopyMailCodeAsync(Guid mailId, string code)
    {
        if (string.IsNullOrWhiteSpace(code) || IsShellWindowLocked())
            return;

        var dialogs = Services.GetRequiredService<IMailDialogService>();
        var copied = false;
        try
        {
            var result = await Services.GetRequiredService<IClipboardService>().CopyTextAsync(code);
            if (!result.IsSuccess)
            {
                dialogs.InfoBarMessage(Translator.Intelligence_ActionCopyCode,
                    string.Format(Translator.ClipboardTextCopyFailed_Message, Translator.Intelligence_ActionCopyCode),
                    InfoBarMessageType.Error);
                return;
            }

            copied = true;
            await HandleNotificationResponseAsync(AppNotificationHandler.MarkReadResponse(mailId));
            dialogs.InfoBarMessage(Translator.Intelligence_ActionCopyCode_Copied, string.Empty, InfoBarMessageType.Success);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Mail code action failed for {MailId}. Copied: {Copied}", mailId, copied);
            dialogs.InfoBarMessage(copied ? Translator.MailOperation_MarkAsRead : Translator.Intelligence_ActionCopyCode,
                Translator.Info_ReviewUnknownErrorTitle, InfoBarMessageType.Error);
        }
    }

    private bool _confirmingMarkAllRead;

    // Personal build: confirm an exact snapshot. Messages arriving during the prompt stay unread.
    private async Task ConfirmMarkAllReadAsync()
    {
        if (_confirmingMarkAllRead || !_hasConfiguredAccounts)
            return;

        _confirmingMarkAllRead = true;
        try
        {
            await ActivatePreferredWindowAsync();
            await WaitForShellModeNavigationAsync();
            if (!HasShellWindow() || IsShellWindowLocked())
                return;

            var unread = await LoadUnreadSnapshotAsync();
            if (!HasShellWindow() || IsShellWindowLocked())
                return;

            var dialogs = Services.GetRequiredService<IMailDialogService>();
            var title = Translator.FolderOperation_MarkAllAsRead;
            if (unread.Count == 0)
            {
                dialogs.InfoBarMessage(title, Translator.Widgets_NoUnreadMail, InfoBarMessageType.Information);
                return;
            }

            if (!await dialogs.ShowConfirmationDialogAsync(string.Format(Translator.Tray_MarkAllReadQuestion, unread.Count), title, title)
                || !HasShellWindow() || IsShellWindowLocked())
                return;

            var coordinator = Services.GetRequiredService<WinoRequestCoordinator>();
            foreach (var group in unread.GroupBy(MailConversationIdentity.AccountId))
                await coordinator.ExecuteMailOperationAsync(new MailOperationPreperationRequest(MailOperation.MarkAsRead, group.ToList()));
        }
        finally
        {
            _confirmingMarkAllRead = false;
        }
    }

    private async Task<List<MailCopy>> LoadUnreadSnapshotAsync()
    {
        var accounts = await Services.GetRequiredService<IAccountService>().GetAccountsAsync();
        var folders = Services.GetRequiredService<IFolderService>();
        var mail = Services.GetRequiredService<IMailService>();
        var unread = new List<MailCopy>();
        foreach (var account in accounts.Where(account => account.IsMailAccessGranted))
        {
            var selectable = (await folders.GetFoldersAsync(account.Id)).Where(folder => folder.IsSelectable).ToList();
            if (selectable.Count == 0)
                continue;

            var options = new MailListInitializationOptions(selectable, FilterOptionType.Unread, SortingOptionType.ReceiveDate,
                CreateThreads: false, IsFocusedOnly: null, SearchQuery: string.Empty, Take: 100)
            {
                ExcludeDrafts = true,
                VirtualFolder = new VirtualFolderQuery(MailFilterMatchMode.All, Array.Empty<VirtualFolderCondition>(),
                    new[] { account.Id }, IncludeJunkDeletedDrafts: true)
            };

            MailFetchCursor? cursor = null;
            do
            {
                var page = await mail.FetchMailPageAsync(options, cursor);
                unread.AddRange(page.Items.Where(item => !item.IsRead && !item.IsDraft));
                cursor = page.HasMore ? page.NextCursor : null;
            } while (cursor != null);
        }

        return unread.DistinctBy(MailConversationIdentity.MessageKey).ToList();
    }
}
