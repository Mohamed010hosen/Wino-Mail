using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Wino.Core.Domain.Misc;
using Wino.Mail.Controls.Core;
using Wino.Mail.ViewModels.Data;
using Wino.Mail.WinUI.Views.Mail;
using WinRT;

namespace Wino.Mail.WinUI.Styles.Mail;

/// <summary>
/// Mail row body templates shared by the mail list and the Settings message list preview.
/// Connects the subject expander to its containing mail row.
/// </summary>
public sealed partial class MailListItemTemplates
{
    public MailListItemTemplates()
    {
        InitializeComponent();
    }

    // Personal build: capture the message and code before an await can recycle the row.
    [DynamicWindowsRuntimeCast(typeof(Button))]
    private async void CopyVerificationCode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MailItemViewModel item } && !item.IsDraft &&
            VerificationCodeExtractor.FromHeader(item.Subject, item.MailCopy.PreviewText) is { } code &&
            WinoApplication.Current is App app)
            await app.CopyMailCodeAsync(item.UniqueId, code);
    }

    [DynamicWindowsRuntimeCast(typeof(DependencyObject))]
    private void ThreadSenderTextLoaded(object sender, RoutedEventArgs e)
    {
        Wino.Mail.WinUI.Helpers.MailRowSender.ApplyFrom((DependencyObject)sender);
        Wino.Mail.WinUI.Helpers.MailRowConversation.ApplyFrom((DependencyObject)sender);
    }

    [DynamicWindowsRuntimeCast(typeof(ContentPresenter))]
    private void ThreadChevronLoaded(object sender, RoutedEventArgs e)
    {
        var presenter = (ContentPresenter)sender;
        presenter.Content = null;
        presenter.Visibility = Visibility.Collapsed;

        // The shared body also appears in Settings, where there is no mail row.
        for (var parent = VisualTreeHelper.GetParent(presenter); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is FrameworkElement { DataContext: MailListRow row })
            {
                if (row.Kind == MailListRowKind.ThreadHead)
                {
                    presenter.Content = row;
                    presenter.Visibility = Visibility.Visible;
                }

                return;
            }
        }
    }

    [DynamicWindowsRuntimeCast(typeof(ContentPresenter))]
    private void ThreadChevronUnloaded(object sender, RoutedEventArgs e)
    {
        var presenter = (ContentPresenter)sender;
        presenter.Content = null;
        presenter.Visibility = Visibility.Collapsed;
    }

    [DynamicWindowsRuntimeCast(typeof(DependencyObject))]
    private void ThreadChevronPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var parent = VisualTreeHelper.GetParent((DependencyObject)sender); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is MailListPage page)
            {
                page.ThreadExpanderPointerPressed(sender, e);
                return;
            }
        }
    }
}
