using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wino.Core.Domain;
using Wino.Core.Domain.Interfaces;
using Wino.Mail.Rendering;
using Wino.Mail.ViewModels.Data;
using Wino.Mail.WinUI;
using Wino.Mail.WinUI.Views.Abstract;

namespace Wino.Mail.WinUI.Views.Settings;

public sealed partial class PrivacySecurityPage : PrivacySecurityPageAbstract
{
    public PrivacySecurityPage()
    {
        InitializeComponent();
    }

    public override void OnLanguageChanged()
    {
        base.OnLanguageChanged();

        Bindings.Update();
        UpdateImageProxyStatus();
    }

    private void ModePicker_Loaded(object sender, RoutedEventArgs e) => SyncModeSelection();

    private void ImageProxyExpander_Loaded(object sender, RoutedEventArgs e)
    {
        ResetImageProxyInputs();
        HideImageProxyFeedback();
        UpdateImageProxyStatus();
    }

    private void ImageProxySaveButton_Click(object sender, RoutedEventArgs e)
    {
        var protocols = new string[3];
        var entries = new string[3];
        var count = 0;

        foreach (var (protocolBox, entryBox) in new[]
        {
            (ImageProxyProtocol1, ImageProxyEntry1),
            (ImageProxyProtocol2, ImageProxyEntry2),
            (ImageProxyProtocol3, ImageProxyEntry3)
        })
        {
            var entry = entryBox.Password.Trim();

            if (entry.Length == 0)
                continue;

            protocols[count] = GetImageProxyProtocol(protocolBox);
            entries[count] = entry;
            count++;
        }

        if (count == 0)
        {
            ShowImageProxyFeedback(Translator.PrivateImageProxy_EmptyError);
            return;
        }

        var protector = WinoApplication.Current.Services.GetRequiredService<ISecretProtector>();

        if (!ImageProxySettings.TryEncode(protocols[..count], entries[..count], protector, out var encrypted))
        {
            ShowImageProxyFeedback(Translator.PrivateImageProxy_InvalidError);
            return;
        }

        ViewModel.PreferencesService.ImageProxyEndpoints = encrypted;
        ResetImageProxyInputs();
        HideImageProxyFeedback();
        UpdateImageProxyStatus();
    }

    private void ImageProxyClearButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.PreferencesService.ImageProxyEndpoints = string.Empty;
        ResetImageProxyInputs();
        HideImageProxyFeedback();
        UpdateImageProxyStatus();
    }

    private void ResetImageProxyInputs()
    {
        ImageProxyEntry1.Password = string.Empty;
        ImageProxyEntry2.Password = string.Empty;
        ImageProxyEntry3.Password = string.Empty;
        ImageProxyProtocol1.SelectedIndex = 0;
        ImageProxyProtocol2.SelectedIndex = 0;
        ImageProxyProtocol3.SelectedIndex = 0;
    }

    private void UpdateImageProxyStatus()
    {
        var isConfigured = !string.IsNullOrWhiteSpace(ViewModel.PreferencesService.ImageProxyEndpoints);

        ImageProxyStatusTextBlock.Text = isConfigured
            ? Translator.PrivateImageProxy_StatusConfigured
            : Translator.PrivateImageProxy_StatusEmpty;
    }

    private void ShowImageProxyFeedback(string message)
    {
        ImageProxyFeedbackTextBlock.Text = message;
        ImageProxyFeedbackTextBlock.Visibility = Visibility.Visible;
    }

    private void HideImageProxyFeedback()
    {
        ImageProxyFeedbackTextBlock.Text = string.Empty;
        ImageProxyFeedbackTextBlock.Visibility = Visibility.Collapsed;
    }

    private static string GetImageProxyProtocol(ComboBox protocolBox) => protocolBox.SelectedIndex switch
    {
        1 => "http",
        2 => "socks5",
        _ => "https"
    };

    private void ModePicker_SelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is RemoteContentModeOption option)
            option.IsSelected = true;
        else
            SyncModeSelection();
    }

    // A mode is always active, so Ctrl+click deselection snaps back to the saved mode.
    private void SyncModeSelection()
    {
        var index = Array.FindIndex(ViewModel.ModeOptions, option => option.Mode == ViewModel.SelectedMode);

        if (index >= 0 && !ReferenceEquals(ModePicker.SelectedItem, ViewModel.ModeOptions[index]))
            ModePicker.Select(index);
    }
}
