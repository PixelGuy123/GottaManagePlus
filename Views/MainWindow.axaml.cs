using Avalonia.Controls;
using GottaManagePlus.ViewModels;
using Serilog;

namespace GottaManagePlus.Views;

public partial class MainWindow : Window
{
    private bool _canClose;
    
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.InitializeAsync();
    }

    // Main Window Close
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        try
        {
            if (_canClose)
            {
                base.OnClosing(e);
                return;
            }
            
            if (DataContext is not MainWindowViewModel viewModel) return;
        
            e.Cancel = true; // Cancels the closing event
            if (!await viewModel.HandleSettingsSave(!e.IsProgrammatic)) return;
        
            _canClose = true;
            Close(); // Manually close
        }
        catch (Exception ex)
        {
            Log.Logger.Error("{exception}", ex);
            _canClose = true;
            Close();
        }
    }
}