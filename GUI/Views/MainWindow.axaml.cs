using Avalonia; // Needed for Size, AvaloniaPropertyChangedEventArgs, BindingPriority
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MuOnlineConsole.GUI.ViewModels;
using Microsoft.Extensions.Logging; // Needed for ILogger

namespace MuOnlineConsole.GUI.Views
{
    /// <summary>
    /// The main application window.
    /// </summary>
    public partial class MainWindow : Window
    {
        // Flag to track if the user is actively scrolling the log
        private bool _isUserScrolling = false;
        // Reference to the log ScrollViewer for programmatic scrolling
        private ScrollViewer? _logScrollViewer;
        // Optional logger instance
        private ILogger? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="MainWindow"/> class.
        /// </summary>
        public MainWindow()
        {
            InitializeComponent();

            // Hook DataContext changed event to manage ViewModel event subscriptions
            this.DataContextChanged += MainWindow_DataContextChanged;

            // Hook PropertyChanged event to handle window size changes
            this.PropertyChanged += (sender, e) =>
            {
                // Trigger map scale recalculation when ClientSize or DataContext changes
                // DataContext change is needed to ensure the ViewModel is available
                if ((e.Property.Name == nameof(ClientSize) || e.Property.Name == nameof(DataContext))
                    && DataContext is MainWindowViewModel vm) // Ensure ViewModel is set
                {
                    // Find the container holding the map Canvas
                    var mapContainer = this.FindControl<DockPanel>("MapDockPanel");

                    if (mapContainer == null)
                    {
                        // The control might not be available immediately when DataContext changes
                        _logger?.LogTrace("MapDockPanel not found yet during PropertyChanged for {Property}", e.Property.Name);
                        return;
                    }

                    // Use the actual bounds of the map container to calculate scale
                    var containerBounds = mapContainer.Bounds;
                    _logger?.LogDebug("Calculating MapScale based on MapDockPanel Bounds: {BoundsW}x{BoundsH}", containerBounds.Width, containerBounds.Height);

                    const double mapSizeInTiles = 255.0; // The map size in game tiles (e.g., 256x256, but coordinates are 0-255)

                    // Avoid division by zero or negative sizes
                    if (containerBounds.Width <= 1 || containerBounds.Height <= 1 || mapSizeInTiles <= 0)
                    {
                        _logger?.LogWarning("Invalid container bounds or mapSizeInTiles for scale calculation. Bounds: {W}x{H}", containerBounds.Width, containerBounds.Height);
                        vm.MapScale = 2.1; // Set a default minimum scale
                        return;
                    }

                    double scaleX = containerBounds.Width / mapSizeInTiles;
                    double scaleY = containerBounds.Height / mapSizeInTiles;

                    // Choose the minimum scale to fit the entire map, ensuring it's not too small
                    double bestFitScale = Math.Max(0.1, Math.Min(scaleX, scaleY));

                    _logger?.LogInformation("Recalculating MapScale: Container={W}x{H}, scaleX={sX:F2}, scaleY={sY:F2}, bestFitScale={bScale:F2}",
                        containerBounds.Width, containerBounds.Height, scaleX, scaleY, bestFitScale);

                    // Update the ViewModel's MapScale only if the change is significant
                    if (Math.Abs(vm.MapScale - bestFitScale) > 0.01)
                    {
                        vm.MapScale = bestFitScale; // This update triggers the VM's OnMapScaleChanged logic
                    }
                    else
                    {
                        _logger?.LogTrace("Skipping MapScale update, change too small ({Old:F2} -> {New:F2})", vm.MapScale, bestFitScale);
                    }
                }
            };

            // Ctrl +/- zoom
            this.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
            // Drag & drop from inventory/equipment
            this.AddHandler(PointerMovedEvent, OnWindowPointerMoved, RoutingStrategies.Tunnel);

            // Hook Loaded event to find controls and perform post-load setup
            this.Loaded += (s, e) =>
            {
                var mapRoot = this.FindControl<Control>("MapRootGrid");
                if (mapRoot != null)
                {
                    mapRoot.PointerWheelChanged += OnMapPointerWheel;
                    mapRoot.PointerReleased += (_, _) => _lastPinchScale = 1.0;
                    try
                    {
                        mapRoot.AddHandler(Gestures.PinchEvent, OnMapPinch, RoutingStrategies.Bubble, handledEventsToo: true);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(ex, "Pinch gestures not available on this platform.");
                    }
                }

                _logScrollViewer = this.FindControl<ScrollViewer>("LogScrollViewer");
                if (_logScrollViewer != null)
                {
                    // Hook PropertyChanged on the ScrollViewer to detect manual scrolling
                    _logScrollViewer.PropertyChanged += LogScrollViewer_PropertyChanged;
                }

                var titleBar = this.FindControl<Border>("TitleBar");
                if (titleBar != null)
                {
                    titleBar.PointerPressed += TitleBar_PointerPressed;
                }

                // Trigger initial scale calculation after the window is loaded
                // This ensures the container bounds are available
                if (this.DataContext is MainWindowViewModel vm)
                {
                    // Use InvokeAsync to wait for layout pass before calculating scale
                    Dispatcher.UIThread.InvokeAsync(SimulateClientSizeChanged, DispatcherPriority.Background);
                }
            };
        }

        private double _lastPinchScale = 1.0;

        private InventorySlotViewModel? _dragItem;
        private bool _dragFromEquipped;
        private Point _dragStart;

        private void OnInventoryItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not InventorySlotViewModel slot || !slot.HasItem) return;

            var point = e.GetCurrentPoint(control);
            if (point.Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                ShowInventoryMenu(vm, control, slot, isEquipped: false);
                return;
            }

            _dragItem = slot;
            _dragFromEquipped = false;
            _dragStart = e.GetPosition(this);
            e.Pointer.Capture(control);
            _logger?.LogDebug("DnD: press candidate slot {Slot} (equipped=false)", slot.Slot);
        }

        private void OnEquippedItemPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control control || control.DataContext is not InventorySlotViewModel slot || !slot.HasItem) return;

            var point = e.GetCurrentPoint(control);
            if (point.Properties.IsRightButtonPressed)
            {
                e.Handled = true;
                ShowInventoryMenu(vm, control, slot, isEquipped: true);
                return;
            }

            _dragItem = slot;
            _dragFromEquipped = true;
            _dragStart = e.GetPosition(this);
            e.Pointer.Capture(control);
            _logger?.LogDebug("DnD: press candidate slot {Slot} (equipped=true)", slot.Slot);
        }

        private void OnItemPointerMoved(object? sender, PointerEventArgs e)
        {
            OnWindowPointerMoved(sender, e);
        }

        private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (_dragItem != null)
            {
                _logger?.LogDebug("DnD: released without drag (slot {Slot})", _dragItem.Slot);
            }
            _dragItem = null;
            e.Pointer.Capture(null);
        }

        private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
        {
            if (_dragItem == null) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragItem = null;
                return;
            }

            var position = e.GetPosition(this);
            if (Math.Abs(position.X - _dragStart.X) < 6 && Math.Abs(position.Y - _dragStart.Y) < 6) return;

            var source = _dragItem;
            if (DataContext is MainWindowViewModel vmm) vmm.AddLogMessage($"DnD: drag slot {source.Slot} (equipped={_dragFromEquipped})");
            Console.WriteLine($"[DND] start slot={source.Slot} equipped={_dragFromEquipped}");
            var data = new DataObject();
            data.Set("mucc/item", new ItemDragData((byte)source.Slot, _dragFromEquipped));
            _dragItem = null;
            source.ItemOpacity = 0.35;
            _ = RunDragAsync(e, data, source);
        }

        private async Task RunDragAsync(PointerEventArgs e, IDataObject data, InventorySlotViewModel source)
        {
            try
            {
                var result = await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
                if (DataContext is MainWindowViewModel vmm2) vmm2.AddLogMessage($"DnD: finished ({result})");
                Console.WriteLine($"[DND] finished result={result}");
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Drag operation failed.");
            }
            finally
            {
                source.ItemOpacity = 1.0;
            }
        }

        private static readonly IBrush DefaultSlotBorder = new SolidColorBrush(Color.Parse("#22FFFFFF"));
        private static readonly IBrush HighlightSlotBorder = new SolidColorBrush(Color.Parse("#FFD24A"));

        private void OnSlotDragOver(object? sender, DragEventArgs e)
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            if (sender is Control control && control.DataContext is InventorySlotViewModel slot)
            {
                slot.BorderBrush = HighlightSlotBorder;
            }
        }

        private void OnSlotDragLeave(object? sender, DragEventArgs e)
        {
            if (sender is Control control && control.DataContext is InventorySlotViewModel slot)
            {
                slot.BorderBrush = DefaultSlotBorder;
            }
        }

        private async void OnEquipSlotDrop(object? sender, DragEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.Data.Get("mucc/item") is not ItemDragData drag) return;
            if (sender is not Control control || control.DataContext is not InventorySlotViewModel target) return;

            e.Handled = true;
            vm.AddLogMessage($"DnD: drop on equip slot {target.Slot} from slot {drag.Slot}");
            Console.WriteLine($"[DND] drop equip target={target.Slot} source={drag.Slot}");
            if (drag.FromEquipped) return;
            await vm.SendCommandAsync($"equip {drag.Slot} {target.Slot}");
        }

        private async void OnInventoryCanvasDrop(object? sender, DragEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.Data.Get("mucc/item") is not ItemDragData drag) return;
            if (sender is not Control control) return;

            var position = e.GetPosition(control);
            int column = (int)(position.X / MainWindowViewModel.InventoryCellSize);
            int row = (int)(position.Y / MainWindowViewModel.InventoryCellSize);
            if (column < 0 || column > 7 || row < 0) return;

            int slot = 12 + (row * 8) + column;

            e.Handled = true;
            vm.AddLogMessage($"DnD: drop on inventory slot {slot} from slot {drag.Slot}");
            Console.WriteLine($"[DND] drop inventory target={slot} source={drag.Slot}");
            if (drag.FromEquipped) await vm.SendCommandAsync($"unequip {drag.Slot} {slot}");
            else await vm.SendCommandAsync($"moveitem {drag.Slot} {slot}");
        }

        private void OnMapItemDrop(object? sender, DragEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.Data.Get("mucc/item") is not ItemDragData drag) return;
            if (drag.FromEquipped) return;
            if (sender is not Control control) return;

            var position = e.GetPosition(control);
            var margin = vm.CanvasMargin;
            vm.AddLogMessage($"DnD: drop on map from slot {drag.Slot}");
            Console.WriteLine($"[DND] drop map source={drag.Slot}");
            vm.DropItemOnMap(drag.Slot, position.X - margin.Left, position.Y - margin.Top);
            e.Handled = true;
        }

        private void ShowInventoryMenu(MainWindowViewModel vm, Control anchor, InventorySlotViewModel slot, bool isEquipped)
        {
            var flyout = new MenuFlyout();

            if (isEquipped)
            {
                var unequip = new MenuItem { Header = "Unequip" };
                unequip.Click += (_, _) => _ = vm.SendCommandAsync($"unequip {slot.Slot}");
                flyout.Items.Add(unequip);
            }
            else
            {
                var equip = new MenuItem { Header = "Equip" };
                equip.Click += (_, _) => _ = vm.SendCommandAsync($"equip {slot.Slot}");
                flyout.Items.Add(equip);

                var use = new MenuItem { Header = "Use" };
                use.Click += (_, _) => _ = vm.SendCommandAsync($"use {slot.Slot}");
                flyout.Items.Add(use);

                var drop = new MenuItem { Header = "Drop" };
                drop.Click += (_, _) => _ = vm.SendCommandAsync($"drop {slot.Slot}");
                flyout.Items.Add(drop);
            }

            flyout.ShowAt(anchor);
        }

        private sealed class ItemDragData
        {
            public ItemDragData(byte slot, bool fromEquipped)
            {
                Slot = slot;
                FromEquipped = fromEquipped;
            }

            public byte Slot { get; }
            public bool FromEquipped { get; }
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

            if (e.Key is Key.OemPlus or Key.Add)
            {
                vm.ZoomInMapCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key is Key.OemMinus or Key.Subtract)
            {
                vm.ZoomOutMapCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void OnMapPointerWheel(object? sender, PointerWheelEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

            e.Handled = true;
            if (e.Delta.Y > 0) vm.ZoomInMapCommand.Execute(null);
            else if (e.Delta.Y < 0) vm.ZoomOutMapCommand.Execute(null);
        }

        private void OnMapPinch(object? sender, PinchEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (e.Scale <= 0) return;

            e.Handled = true;
            double ratio = e.Scale / _lastPinchScale;
            _lastPinchScale = e.Scale;
            vm.MapScale = Math.Clamp(vm.MapScale * ratio, 0.5, 30.0);
        }

        /// <summary>
        /// Handles a click on the map: converts it to a tile and asks the ViewModel to walk/attack there.
        /// </summary>
        private void OnMapPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Control mapRoot) return;

            var point = e.GetPosition(mapRoot);
            var margin = vm.CanvasMargin;
            double mapX = point.X - margin.Left;
            double mapY = point.Y - margin.Top;

            _logger?.LogDebug("Map click at ({X:F1},{Y:F1}) -> map image ({MX:F1},{MY:F1})", point.X, point.Y, mapX, mapY);
            vm.HandleMapClick(mapX, mapY);
        }

        /// <summary>
        /// Handles PropertyChanged events for the log ScrollViewer, primarily to detect manual scrolling.
        /// </summary>
        private void LogScrollViewer_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            // Check if the changed property is the scroll Offset
            if (e.Property == ScrollViewer.OffsetProperty && sender is ScrollViewer scrollViewer)
            {
                var extent = scrollViewer.Extent; // Total scrollable content size
                var offset = scrollViewer.Offset; // Current scroll position
                var viewport = scrollViewer.Viewport; // Visible area size

                // Determine if the ScrollViewer is scrollable
                bool canScroll = extent.Height > viewport.Height;

                if (canScroll)
                {
                    // Check if the user has scrolled away from the bottom (more than a small margin)
                    if (offset.Y < extent.Height - viewport.Height - 5) // Use a small margin for floating point comparisons
                    {
                        if (!_isUserScrolling)
                        {
                            _isUserScrolling = true;
                            // If auto-scroll was enabled, disable it
                            if (DataContext is MainWindowViewModel vm && vm.IsAutoScrollEnabled)
                            {
                                vm.IsAutoScrollEnabled = false;
                                _logger?.LogTrace("AutoScroll disabled due to manual scroll up.");
                            }
                        }
                    }
                    // Check if the user has scrolled back to or near the bottom
                    else if (offset.Y >= extent.Height - viewport.Height - 5)
                    {
                        if (_isUserScrolling)
                        {
                            _logger?.LogTrace("User scrolled to bottom, auto-scroll can be re-enabled.");
                            _isUserScrolling = false; // Reset flag
                        }
                        // If auto-scroll is enabled and we are at the bottom, ensure the flag is false
                        if (DataContext is MainWindowViewModel vm && vm.IsAutoScrollEnabled)
                        {
                            _isUserScrolling = false;
                        }
                    }
                }
                else // Not scrollable, reset flag
                {
                    _isUserScrolling = false;
                }
            }
        }

        private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                this.BeginMoveDrag(e);
                _logger?.LogTrace("Window move drag started.");
            }
        }

        /// <summary>
        /// Manually triggers the ClientSize PropertyChanged logic to recalculate map scale.
        /// Useful for initial setup after layout is complete.
        /// </summary>
        private void SimulateClientSizeChanged()
        {
            // Trigger the PropertyChanged handler specifically for ClientSize
            this.OnPropertyChanged(new AvaloniaPropertyChangedEventArgs<Size>(this, ClientSizeProperty, default, this.ClientSize, Avalonia.Data.BindingPriority.Style));
        }

        /// <summary>
        /// Handles changes in the DataContext, primarily to subscribe/unsubscribe from ViewModel events.
        /// </summary>
        private void MainWindow_DataContextChanged(object? sender, EventArgs e)
        {
            // Unsubscribe from the event of the old ViewModel
            if (this.DataContext is MainWindowViewModel oldVm)
            {
                oldVm.ScrollToLogEndRequested -= ViewModel_ScrollToLogEndRequested;
            }

            // Subscribe to the event of the new ViewModel
            if (this.DataContext is MainWindowViewModel newVm)
            {
                newVm.ScrollToLogEndRequested += ViewModel_ScrollToLogEndRequested;

                // Trigger a scale calculation when the DataContext changes
                Dispatcher.UIThread.InvokeAsync(SimulateClientSizeChanged, DispatcherPriority.Background);
            }
        }

        /// <summary>
        /// Handles the ScrollToLogEndRequested event from the ViewModel to scroll the log to the end.
        /// Only scrolls if auto-scroll is enabled and the user hasn't manually scrolled up.
        /// </summary>
        private void ViewModel_ScrollToLogEndRequested(object? sender, EventArgs e)
        {
            // Ensure scrolling happens on the UI thread
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Scroll only if the ScrollViewer exists, auto-scroll is enabled in the VM, and the user is not manually scrolling
                if (_logScrollViewer != null && (sender as MainWindowViewModel)?.IsAutoScrollEnabled == true && !_isUserScrolling)
                {
                    _logScrollViewer.ScrollToEnd();
                    // The _isUserScrolling flag is managed by the ScrollViewer_PropertyChanged handler
                }
                else
                {
                    _logger?.LogTrace("AutoScroll requested but suppressed (ScrollViewer null, AutoScroll off, or user scrolling).");
                }
            });
        }

        /// <summary>
        /// Sets the logger instance for this window.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public void SetLogger(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Handles the KeyDown event for the input TextBox to send the command on Enter key press.
        /// </summary>
        private void InputTextBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                // Check if DataContext is the ViewModel and the SendInputCommand can be executed
                if (DataContext is MainWindowViewModel viewModel && viewModel.SendInputCommand.CanExecute(viewModel.InputText))
                {
                    // Execute the command with the current text in the TextBox
                    viewModel.SendInputCommand.Execute(viewModel.InputText);
                    // The ViewModel is responsible for clearing InputText if needed
                }
                e.Handled = true; // Mark the event as handled to prevent other controls from processing it
            }
        }

        private void ChatTextBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (DataContext is MainWindowViewModel viewModel)
                {
                    viewModel.SendChatCommand.Execute(null);
                }

                e.Handled = true;
            }
        }
    }
}