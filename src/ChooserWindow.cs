using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PrinterChooser.Platform;

namespace PrinterChooser;

internal sealed class ChooserWindow : Window
{
    private readonly PrintJob _job;
    private readonly ListBox _printers = new() { Height = 200 };
    private readonly NumericUpDown _copies = new() { Minimum = 1, Maximum = 999, Increment = 1, FormatString = "0" };
    private readonly ComboBox _duplex = new()
    {
        ItemsSource = new[] { "Printer default", "Off", "Flip on long edge", "Flip on short edge" }, // order of Duplex
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly ComboBox _color = new()
    {
        ItemsSource = new[] { "Printer default", "Color", "Grayscale" }, // order of ColorMode
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _print = new() { Content = "Print", IsDefault = true, IsEnabled = false, Classes = { "accent" } };
    private readonly Button _refresh = new() { Content = "Refresh" };
    private readonly Button _cancel = new() { Content = "Cancel", IsCancel = true };
    private bool _printing;

    /// <summary>False if the dialog only closed because the app or the session is ending.</summary>
    public bool IsDecided { get; private set; }

    public ChooserWindow(PrintJob job)
    {
        _job = job;
        Title = "Choose a printer";
        Icon = App.LoadIcon();
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true; // the request comes from another application's window
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _copies.Value = job.Copies;
        _duplex.SelectedIndex = (int)job.Duplex;
        _color.SelectedIndex = (int)job.Color;

        var options = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            ColumnSpacing = 16,
            RowSpacing = 8,
        };
        AddRow(options, 0, "Copies", _copies);
        AddRow(options, 1, "Two-sided", _duplex);
        AddRow(options, 2, "Color", _color);

        var buttons = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(_refresh, Dock.Left);
        DockPanel.SetDock(_print, Dock.Right);
        DockPanel.SetDock(_cancel, Dock.Right);
        _cancel.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.AddRange([_refresh, _print, _cancel]);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = job.Title, FontSize = 16, FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                _printers, options, _message, buttons,
            },
        };

        _printers.SelectionChanged += (_, _) => UpdatePrintButton();
        _printers.DoubleTapped += (_, e) =>
        {
            // Ignore double clicks on the scroll bar or on empty space.
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null) Print();
        };
        // A focused row would otherwise swallow Enter instead of letting it reach the Print button.
        _printers.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Print();
        }, RoutingStrategies.Tunnel);
        _print.Click += (_, _) => Print();
        _cancel.Click += (_, _) => Close();
        _refresh.Click += (_, _) => LoadPrinters();
        Closing += (_, e) =>
        {
            e.Cancel = _printing; // the file is still in use
            IsDecided = e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        LoadPrinters();
    }

    private static void AddRow(Grid grid, int row, string label, Control control)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(text, row);
        Grid.SetRow(control, row);
        Grid.SetColumn(control, 1);
        grid.Children.AddRange([text, control]);
    }

    private async void LoadPrinters()
    {
        _refresh.IsEnabled = false;
        try
        {
            var selected = _printers.SelectedItem as string ?? LastPrinter.Load();
            var printers = await Task.Run(PrintSystem.Current.GetPrinters);
            _printers.ItemsSource = printers;
            _printers.SelectedItem = printers.Contains(selected) ? selected : printers.FirstOrDefault();
            ShowMessage(printers.Count == 0 ? "No printers found. Add or connect one, then press Refresh." : null);
            // Focus the row itself so that the arrow keys work right away.
            if (_printers.SelectedIndex >= 0)
            {
                _printers.UpdateLayout();
                _printers.ContainerFromIndex(_printers.SelectedIndex)?.Focus(NavigationMethod.Directional);
            }
        }
        catch (Exception e)
        {
            ShowMessage($"Could not list the printers: {e.Message}");
        }
        _refresh.IsEnabled = true;
        UpdatePrintButton();
    }

    private async void Print()
    {
        if (_printing || _printers.SelectedItem is not string printer) return;
        var choice = new PrintChoice(printer, (int)(_copies.Value ?? 1), (Duplex)_duplex.SelectedIndex, (ColorMode)_color.SelectedIndex);
        SetPrinting(true);
        try
        {
            await Task.Run(() => PrintSystem.Current.Print(_job, choice));
            LastPrinter.Save(printer);
            SetPrinting(false);
            Close();
        }
        catch (Exception e)
        {
            // Keep the dialog open so that the job is not lost.
            SetPrinting(false);
            ShowMessage($"Printing failed: {e.Message}");
        }
    }

    private void SetPrinting(bool printing)
    {
        _printing = printing;
        _cancel.IsEnabled = _printers.IsEnabled = !printing;
        UpdatePrintButton();
    }

    private void UpdatePrintButton() => _print.IsEnabled = !_printing && _printers.SelectedItem is not null;

    private void ShowMessage(string? text)
    {
        _message.Text = text;
        _message.IsVisible = text is not null;
    }
}

/// <summary>Remembers the last used printer to preselect it next time.</summary>
internal static class LastPrinter
{
    private static readonly string FilePath = Path.Combine(Program.ConfigDirectory, "printer-chooser", "last-printer");

    public static string? Load()
    {
        try { return File.ReadAllText(FilePath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(string printer)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, printer);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only a convenience
    }
}
