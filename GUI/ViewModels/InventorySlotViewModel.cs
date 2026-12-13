using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MuOnlineConsole.GUI.ViewModels
{
    /// <summary>
    /// Represents a single cell of the inventory grid.
    /// </summary>
    public partial class InventorySlotViewModel : ObservableObject
    {
        public int Slot { get; init; }

        [ObservableProperty] private string _name = string.Empty;
        [ObservableProperty] private string _slotLabel = string.Empty;
        [ObservableProperty] private string _levelText = string.Empty;
        [ObservableProperty] private string _toolTip = string.Empty;
        [ObservableProperty] private IBrush _background = Brushes.Transparent;
        [ObservableProperty] private IBrush _foreground = Brushes.Gainsboro;
        [ObservableProperty] private bool _hasItem;

        // Position/size in the canvas-based inventory grid (in pixels).
        [ObservableProperty] private double _x;
        [ObservableProperty] private double _y;
        [ObservableProperty] private double _width = 62;
        [ObservableProperty] private double _height = 62;
    }
}
