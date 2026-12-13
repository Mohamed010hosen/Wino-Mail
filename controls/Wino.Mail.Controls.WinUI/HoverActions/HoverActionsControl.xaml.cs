using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Wino.Mail.Controls.Core;
using Wino.Mail.Controls.Core.HoverActions;
using Wino.Mail.Controls.AccountIcon;

namespace Wino.Mail.Controls.HoverActions;

public sealed partial class HoverActionsControl : UserControl
{
    public HoverActionsControl()
    {
        InitializeComponent();
        ApplyPosition();
        UpdateActionItems();
    }

    [GeneratedDependencyProperty(DefaultValue = HoverActionPosition.RightCenter)]
    public partial HoverActionPosition Position { get; set; }

    [GeneratedDependencyProperty(DefaultValue = HoverActionKind.None)]
    public partial HoverActionKind LeftAction { get; set; }

    [GeneratedDependencyProperty(DefaultValue = HoverActionKind.None)]
    public partial HoverActionKind CenterAction { get; set; }

    [GeneratedDependencyProperty(DefaultValue = HoverActionKind.None)]
    public partial HoverActionKind RightAction { get; set; }

    [GeneratedDependencyProperty]
    public partial MailListRow? MailRow { get; set; }

    [GeneratedDependencyProperty]
    public partial object? Labels { get; set; }

    [GeneratedDependencyProperty]
    public partial ICommand? ActionCommand { get; set; }

    [GeneratedDependencyProperty(DefaultValue = HoverActionButtonSize.Small)]
    public partial HoverActionButtonSize ButtonSize { get; set; }

    public ObservableCollection<HoverActionButtonItem> ActionItems { get; } = [];

    partial void OnLeftActionPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnCenterActionPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnRightActionPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnMailRowPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnLabelsPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnActionCommandPropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnButtonSizePropertyChanged(DependencyPropertyChangedEventArgs e) => UpdateActionItems();

    partial void OnPositionPropertyChanged(DependencyPropertyChangedEventArgs e) => ApplyPosition();

    private void ApplyPosition()
    {
        HorizontalAlignment = Position switch
        {
            HoverActionPosition.TopCenter or HoverActionPosition.BottomCenter => HorizontalAlignment.Center,
            _ => HorizontalAlignment.Right,
        };

        VerticalAlignment = Position switch
        {
            HoverActionPosition.RightTop or HoverActionPosition.TopCenter => VerticalAlignment.Top,
            HoverActionPosition.RightBottom or HoverActionPosition.BottomCenter => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };
    }

    // Personal build: mirror an optional inline action in the strip while it covers the row.
    private sealed record InlineAction(Button Button, HoverActionKind Kind, ICommand Command);
    private InlineAction? _inlineAction;
    private bool _stripVisible;

    public void RegisterInlineAction(Button button, HoverActionKind action, ICommand command)
    {
        SetInlineVisible(true);
        _inlineAction = new InlineAction(button, action, command);
        UpdateActionItems();
    }

    public void UnregisterInlineAction(Button button)
    {
        if (!ReferenceEquals(_inlineAction?.Button, button)) return;
        SetInlineVisible(true);
        _inlineAction = null;
        UpdateActionItems();
    }

    internal void SetStripVisible(bool visible)
    {
        _stripVisible = visible;
        SetInlineVisible(!visible || Visibility == Visibility.Collapsed);
    }

    private void SetInlineVisible(bool visible)
    {
        if (_inlineAction?.Button is not { } button) return;
        // Reserve its space so the sender and other indicators don't shift on hover.
        button.Opacity = visible ? 1 : 0;
        button.IsHitTestVisible = visible;
        button.IsTabStop = visible;
    }

    private void UpdateActionItems()
    {
        if (ActionItems is null)
        {
            return;
        }

        ActionItems.Clear();

        if (MailRow is null || MailRow.LeafItems.All(static item => item.TakesNoActions))
        {
            SetInlineVisible(true);
            Visibility = Visibility.Collapsed;
            IsHitTestVisible = false;
            return;
        }

        var labels = Labels as HoverActionLabels ?? HoverActionLabels.Default;
        foreach (var action in HoverActionConfiguration.GetVisibleActions(
                     LeftAction,
                     CenterAction,
                     RightAction))
        {
            ActionItems.Add(new HoverActionButtonItem(
                action,
                labels.GetLabel(action),
                GetGlyph(action),
                ButtonSize,
                ActionCommand,
                new HoverActionCommandRequest(action, MailRow)));
        }

        if (_inlineAction is { } inline && ActionItems.Count > 0)
        {
            ActionItems.Add(new HoverActionButtonItem(
                inline.Kind,
                AutomationProperties.GetName(inline.Button),
                GetGlyph(inline.Kind),
                ButtonSize,
                inline.Command,
                new HoverActionCommandRequest(inline.Kind, MailRow)));
        }

        var hasActions = ActionItems.Count > 0;
        SetInlineVisible(!_stripVisible || !hasActions);
        Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = hasActions;
    }

    private static string GetGlyph(HoverActionKind action) => action switch
    {
        HoverActionKind.Archive => WinoIconCodes.Archive,
        HoverActionKind.Delete => WinoIconCodes.Delete,
        HoverActionKind.ToggleFlag => WinoIconCodes.Flag,
        HoverActionKind.ToggleRead => WinoIconCodes.MarkRead,
        HoverActionKind.MoveToJunk => WinoIconCodes.Blocked,
        HoverActionKind.CopyCode => WinoIconCodes.Copy,
        _ => string.Empty,
    };
}
