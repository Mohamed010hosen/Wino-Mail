using System.ComponentModel;
using System.Numerics;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.MailItem;
using Wino.Mail.ViewModels.Data;
using Wino.Mail.WinUI;
using Wino.Mail.WinUI.Extensions;

namespace Wino.Mail.WinUI.Controls;

public sealed partial class MailItemDisplayInformationControl : UserControl
{
    private SpriteVisual? _leftBackgroundVisual;
    private INotifyPropertyChanged? _actionItemPropertySource;

    [GeneratedDependencyProperty(DefaultValue = MailListDisplayMode.Spacious)]
    public partial MailListDisplayMode DisplayMode { get; set; }

    [GeneratedDependencyProperty(DefaultValue = true)]
    public partial bool ShowPreviewText { get; set; }

    [GeneratedDependencyProperty(DefaultValue = true)]
    public partial bool IsAvatarVisible { get; set; }

    [GeneratedDependencyProperty(DefaultValue = true)]
    public partial bool IsSubjectVisible { get; set; }

    [GeneratedDependencyProperty(DefaultValue = Wino.Core.Domain.Enums.TimeFormatPreference.UseLanguageCulture)]
    public partial TimeFormatPreference TimeFormatPreference { get; set; }

    [GeneratedDependencyProperty]
    public partial IMailListItem? ActionItem { get; set; }

    [GeneratedDependencyProperty]
    public partial IMailItemDisplayInformation? MailItemInformation { get; set; }

    [GeneratedDependencyProperty(DefaultValue = false)]
    public partial bool IsThreadExpanderVisible { get; set; }

    public MailItemDisplayInformationControl()
    {
        InitializeComponent();

        // Initialize properties from IPreferencesService for AOT compatibility
        var preferencesService = App.Current.Services.GetRequiredService<IPreferencesService>();

        DisplayMode = preferencesService.MailItemDisplayMode;
        ShowPreviewText = preferencesService.IsShowPreviewEnabled;
        IsAvatarVisible = preferencesService.IsShowSenderPicturesEnabled;
        TimeFormatPreference = preferencesService.MailTimeFormatPreference;

        var compositor = this.Visual().Compositor;

        _leftBackgroundVisual = compositor.CreateSpriteVisual();
        RootContainerVisualWrapper.SetChildVisual(_leftBackgroundVisual);
        MainContentContainer.EnableImplicitAnimation(VisualPropertyType.Offset, 400);

        RootContainer.EnableImplicitAnimation(VisualPropertyType.Offset, 400);
        ContentGrid.EnableImplicitAnimation(VisualPropertyType.Offset, 400);
        ContentStackpanel.EnableImplicitAnimation(VisualPropertyType.Offset, 400);
        IconsContainer.EnableImplicitAnimation(VisualPropertyType.Offset, 400);

        Loaded += (_, _) => TrackActionItem();
    }

    partial void OnMailItemInformationPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        if (ActionItem == null && MailItemInformation is IMailListItem mailListItem)
        {
            ActionItem = mailListItem;
        }

        UpdateBusyState();
    }

    partial void OnActionItemPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        TrackActionItem();
    }

    private void TrackActionItem()
    {
        if (_actionItemPropertySource != null)
            _actionItemPropertySource.PropertyChanged -= ActionItemPropertyChanged;

        _actionItemPropertySource = IsLoaded ? ActionItem as INotifyPropertyChanged : null;
        if (_actionItemPropertySource != null)
            _actionItemPropertySource.PropertyChanged += ActionItemPropertyChanged;

        UpdateBusyState();
    }

    // A static busy cue avoids a perpetual compositor pulse on recycled or hidden rows.
    private void UpdateBusyState()
    {
        if (IsLoaded)
            MainContentContainer.Opacity = ActionItem?.IsBusy == true ? 0.6 : 1;
    }

    private void ActionItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(IMailListItem.IsBusy))
        {
            UpdateBusyState();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_actionItemPropertySource != null)
        {
            _actionItemPropertySource.PropertyChanged -= ActionItemPropertyChanged;
            _actionItemPropertySource = null;
        }

        MainContentContainer.Opacity = 1;
    }

    private void RootContainerVisualWrapperSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_leftBackgroundVisual != null)
        {
            _leftBackgroundVisual.Size = e.NewSize.ToVector2();
        }
    }

}
