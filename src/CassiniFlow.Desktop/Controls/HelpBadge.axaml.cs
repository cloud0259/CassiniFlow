using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace CassiniFlow.Desktop.Controls;

public partial class HelpBadge : UserControl
{
    public static readonly StyledProperty<string?> HelpTextProperty =
        AvaloniaProperty.Register<HelpBadge, string?>(nameof(HelpText));

    public static readonly StyledProperty<PlacementMode> TipPlacementProperty =
        AvaloniaProperty.Register<HelpBadge, PlacementMode>(nameof(TipPlacement), PlacementMode.Left);

    public string? HelpText
    {
        get => GetValue(HelpTextProperty);
        set => SetValue(HelpTextProperty, value);
    }

    public PlacementMode TipPlacement
    {
        get => GetValue(TipPlacementProperty);
        set => SetValue(TipPlacementProperty, value);
    }

    public HelpBadge()
    {
        InitializeComponent();

        BadgeRoot.PointerEntered += OnBadgePointerEntered;
        BadgeRoot.PointerExited += OnBadgePointerExited;
        BadgeRoot.PointerPressed += OnBadgePointerPressed;
        DetachedFromVisualTree += (_, _) => HelpPopup.IsOpen = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == HelpTextProperty)
        {
            HelpTextBlock.Text = change.GetNewValue<string?>() ?? string.Empty;
        }
        else if (change.Property == TipPlacementProperty)
        {
            PlacementMode placement = change.GetNewValue<PlacementMode>();
            HelpPopup.Placement = placement;
            HelpPopup.HorizontalOffset = placement switch
            {
                PlacementMode.Left => -10,
                PlacementMode.Right => 10,
                _ => 0
            };
        }
    }

    private void OnBadgePointerEntered(object? sender, PointerEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(HelpText))
        {
            HelpPopup.IsOpen = true;
        }
    }

    private void OnBadgePointerExited(object? sender, PointerEventArgs e)
    {
        HelpPopup.IsOpen = false;
    }

    private void OnBadgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Prevent clicking '?' from collapsing/expanding the parent Expander.
        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(HelpText))
        {
            HelpPopup.IsOpen = !HelpPopup.IsOpen;
        }
    }
}
