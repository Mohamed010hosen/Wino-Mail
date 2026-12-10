#nullable enable
using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Wino.Core.Domain;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Messaging.UI;
using Wino.Services;

namespace Wino.Mail.ViewModels.Common;

/// <summary>The user's own AI provider for translation and summaries.</summary>
public partial class WinoAccountManagementPageViewModel
{
    private ICustomAiService? _customAi;
    private bool _isCustomAiInitialized;

    /// <summary>In <see cref="AiProviderKind"/> order.</summary>
    public string[] AiProviderNames { get; } =
    [
        Translator.CustomAi_ProviderWino,
        Translator.CustomAi_ProviderChatGpt,
        Translator.CustomAi_ProviderOpenAICompatible,
    ];

    /// <summary>Models the selected provider offers, after <see cref="LoadAiModelsCommand"/>.</summary>
    public ObservableCollection<string> AvailableAiModels { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomAiProviderSelected))]
    [NotifyPropertyChangedFor(nameof(IsOpenAICompatibleSelected))]
    [NotifyPropertyChangedFor(nameof(IsChatGptSelected))]
    public partial int SelectedAiProviderIndex { get; set; }

    [ObservableProperty]
    public partial string CustomAiBaseUrlText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiModelText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedAiModel { get; set; }

    [ObservableProperty]
    public partial string CustomAiApiKeyText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiKeyPlaceholder { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiModelPlaceholder { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CustomAiStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ChatGptAccountText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatGptSignedOut))]
    public partial bool IsChatGptSignedIn { get; set; }

    [ObservableProperty]
    public partial bool IsCustomAiBusy { get; set; }

    public bool IsChatGptSignedOut => !IsChatGptSignedIn;

    public bool IsCustomAiProviderSelected => SelectedAiProviderIndex > 0;

    public bool IsChatGptSelected => SelectedAiProviderIndex == (int)AiProviderKind.ChatGpt;

    public bool IsOpenAICompatibleSelected => SelectedAiProviderIndex == (int)AiProviderKind.OpenAICompatible;

    private bool IsChatGptProvider => _preferencesService.AiProvider == AiProviderKind.ChatGpt;

    private void InitializeCustomAi(ICustomAiService? customAi)
    {
        _customAi = customAi;
        SelectedAiProviderIndex = (int)_preferencesService.AiProvider;
        CustomAiBaseUrlText = _preferencesService.CustomAiBaseUrl;
        LoadProviderFields();
        _isCustomAiInitialized = true;
    }

    partial void OnSelectedAiProviderIndexChanged(int value)
    {
        if (!_isCustomAiInitialized || value < 0)
            return;

        // Keys, sessions and models are stored per provider, so the selection is saved first.
        _preferencesService.AiProvider = (AiProviderKind)value;
        CustomAiApiKeyText = string.Empty;
        CustomAiStatusText = string.Empty;
        AvailableAiModels.Clear();
        LoadProviderFields();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    partial void OnSelectedAiModelChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            CustomAiModelText = value;
    }

    private void LoadProviderFields()
    {
        CustomAiModelText = IsChatGptProvider ? _preferencesService.ChatGptModel : _preferencesService.CustomAiModel;
        RefreshCustomAiState();
    }

    private void RefreshCustomAiState()
    {
        CustomAiKeyPlaceholder = _customAi?.HasApiKey == true
            ? Translator.CustomAi_KeySavedPlaceholder
            : Translator.CustomAi_KeyPlaceholder;
        CustomAiModelPlaceholder = IsChatGptProvider ? CustomAiService.ChatGptDefaultModel : CustomAiService.OpenAIDefaultModel;
        IsChatGptSignedIn = _customAi?.IsChatGptSignedIn == true;
        ChatGptAccountText = IsChatGptSignedIn
            ? string.Format(Translator.CustomAi_ChatGptSignedInAs, _customAi?.ChatGptAccountName ?? "ChatGPT")
            : Translator.CustomAi_ChatGptSignedOut;
    }

    private void SaveCustomAiSettings()
    {
        if (IsChatGptProvider)
        {
            _preferencesService.ChatGptModel = CustomAiModelText;
        }
        else
        {
            _preferencesService.CustomAiBaseUrl = CustomAiBaseUrlText;
            _preferencesService.CustomAiModel = CustomAiModelText;

            if (!string.IsNullOrWhiteSpace(CustomAiApiKeyText))
            {
                _customAi?.SetApiKey(CustomAiApiKeyText);
                CustomAiApiKeyText = string.Empty;
            }
        }

        RefreshCustomAiState();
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
        AvailableAiModels.Clear();
        RefreshCustomAiState();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    [RelayCommand]
    private async Task TestCustomAiAsync()
    {
        if (_customAi is null)
            return;

        SaveCustomAiSettings();
        await RunCustomAiOperationAsync(Translator.CustomAi_Testing, async () =>
        {
            var reply = await _customAi.TestAsync();
            CustomAiStatusText = string.Format(Translator.CustomAi_TestSucceeded, _customAi.GetEffectiveModel(), reply.Trim());
        });
    }

    [RelayCommand]
    private async Task LoadAiModelsAsync()
    {
        if (_customAi is null)
            return;

        SaveCustomAiSettings();
        await RunCustomAiOperationAsync(Translator.CustomAi_LoadingModels, async () =>
        {
            var models = await _customAi.GetModelsAsync();
            AvailableAiModels.Clear();
            foreach (var model in models)
                AvailableAiModels.Add(model);

            SelectedAiModel = AvailableAiModels.Contains(CustomAiModelText) ? CustomAiModelText : null;
            CustomAiStatusText = string.Format(Translator.CustomAi_ModelsLoaded, models.Count);
        });
    }

    [RelayCommand]
    private async Task SignInWithChatGptAsync()
    {
        if (_customAi is null)
            return;

        await RunCustomAiOperationAsync(Translator.CustomAi_ChatGptSigningIn, async () =>
        {
            await _customAi.SignInWithChatGptAsync();
            RefreshCustomAiState();
            Messenger.Send(new WinoIntelligenceAccessChanged());
            CustomAiStatusText = ChatGptAccountText;
        });

        if (IsChatGptSignedIn)
            await LoadAiModelsAsync();
    }

    [RelayCommand]
    private void SignOutChatGpt()
    {
        _customAi?.SignOutChatGpt();
        AvailableAiModels.Clear();
        CustomAiStatusText = string.Empty;
        RefreshCustomAiState();
        Messenger.Send(new WinoIntelligenceAccessChanged());
    }

    private async Task RunCustomAiOperationAsync(string busyText, Func<Task> operation)
    {
        IsCustomAiBusy = true;
        CustomAiStatusText = busyText;
        try
        {
            await operation();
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
}
