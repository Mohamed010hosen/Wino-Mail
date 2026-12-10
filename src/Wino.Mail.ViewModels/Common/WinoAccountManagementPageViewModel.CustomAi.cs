#nullable enable
using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Wino.Core.Domain;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Messaging.UI;

namespace Wino.Mail.ViewModels.Common;

/// <summary>The user's own AI provider for translation and summaries.</summary>
public partial class WinoAccountManagementPageViewModel
{
    private const string GeminiApiKeyPageUrl = "https://aistudio.google.com/apikey";

    private ICustomAiService? _customAi;
    private bool _isCustomAiInitialized;

    /// <summary>In <see cref="AiProviderKind"/> order.</summary>
    public string[] AiProviderNames { get; } =
    [
        Translator.CustomAi_ProviderWino,
        Translator.CustomAi_ProviderGemini,
        Translator.CustomAi_ProviderOpenAICompatible,
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomAiProviderSelected))]
    [NotifyPropertyChangedFor(nameof(IsOpenAICompatibleSelected))]
    [NotifyPropertyChangedFor(nameof(IsGeminiSelected))]
    public partial int SelectedAiProviderIndex { get; set; }

    [ObservableProperty]
    public partial string CustomAiBaseUrlText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiModelText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiApiKeyText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiKeyPlaceholder { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiModelPlaceholder { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsCustomAiBusy { get; set; }

    public bool IsCustomAiProviderSelected => SelectedAiProviderIndex > 0;

    public bool IsGeminiSelected => SelectedAiProviderIndex == (int)AiProviderKind.Gemini;

    public bool IsOpenAICompatibleSelected => SelectedAiProviderIndex == (int)AiProviderKind.OpenAICompatible;

    private void InitializeCustomAi(ICustomAiService? customAi)
    {
        _customAi = customAi;
        SelectedAiProviderIndex = (int)_preferencesService.AiProvider;
        CustomAiBaseUrlText = _preferencesService.CustomAiBaseUrl;
        CustomAiModelText = _preferencesService.CustomAiModel;
        RefreshCustomAiPlaceholders();
        _isCustomAiInitialized = true;
    }

    partial void OnSelectedAiProviderIndexChanged(int value)
    {
        if (!_isCustomAiInitialized || value < 0)
            return;

        // The key is stored per provider, so the selection is saved before any key is read or written.
        _preferencesService.AiProvider = (AiProviderKind)value;
        CustomAiApiKeyText = string.Empty;
        CustomAiStatusText = string.Empty;
        RefreshCustomAiPlaceholders();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    private void RefreshCustomAiPlaceholders()
    {
        CustomAiKeyPlaceholder = _customAi?.HasApiKey == true
            ? Translator.CustomAi_KeySavedPlaceholder
            : Translator.CustomAi_KeyPlaceholder;
        CustomAiModelPlaceholder = SelectedAiProviderIndex == (int)AiProviderKind.Gemini
            ? Wino.Services.CustomAiService.GeminiDefaultModel
            : Wino.Services.CustomAiService.OpenAIDefaultModel;
    }

    private void SaveCustomAiSettings()
    {
        _preferencesService.CustomAiBaseUrl = CustomAiBaseUrlText;
        _preferencesService.CustomAiModel = CustomAiModelText;

        if (!string.IsNullOrWhiteSpace(CustomAiApiKeyText))
        {
            _customAi?.SetApiKey(CustomAiApiKeyText);
            CustomAiApiKeyText = string.Empty;
        }

        RefreshCustomAiPlaceholders();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    [RelayCommand]
    private void SaveCustomAi()
    {
        SaveCustomAiSettings();
        CustomAiStatusText = Translator.CustomAi_Saved;
    }

    [RelayCommand]
    private void RemoveCustomAiKey()
    {
        _customAi?.SetApiKey(null);
        CustomAiApiKeyText = string.Empty;
        CustomAiStatusText = string.Empty;
        RefreshCustomAiPlaceholders();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    [RelayCommand]
    private async Task TestCustomAiAsync()
    {
        if (_customAi is null)
            return;

        SaveCustomAiSettings();
        IsCustomAiBusy = true;
        CustomAiStatusText = Translator.CustomAi_Testing;
        try
        {
            var reply = await _customAi.TestAsync();
            CustomAiStatusText = string.Format(Translator.CustomAi_TestSucceeded, _customAi.GetEffectiveModel(), reply.Trim());
        }
        catch (Exception exception)
        {
            CustomAiStatusText = exception.Message;
        }
        finally
        {
            IsCustomAiBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenGeminiKeyPageAsync()
        => await _externalLauncher.LaunchUriAsync(new Uri(GeminiApiKeyPageUrl));
}
