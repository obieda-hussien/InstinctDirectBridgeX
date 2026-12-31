using System.Windows;
using System.Windows.Threading;
using Bridge.Dashboard.ViewModels;

namespace Bridge.Dashboard;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _timer;

    public MainWindow()
    {
        InitializeComponent();
        // The name lives in one place so a rename is one edit; the window is where people read it first.
        Title = Bridge.Core.Runtime.BridgeIdentity.DisplayName;
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await _viewModel.RefreshAsync();

        Loaded += async (_, _) =>
        {
            // The host goes first. This waits for it, starts it if it is not running, and if it never
            // comes up the window says why instead of showing an empty dashboard.
            var readiness = new Bridge.Dashboard.Services.HostReadiness(_viewModel.RootUrl);
            try
            {
                var problem = await readiness.WaitUntilReadyAsync(
                    TimeSpan.FromSeconds(45),
                    text => _viewModel.ReportStartupProgress(text));
                if (problem is not null)
                {
                    _viewModel.ReportStartupFailure(problem);
                    return;
                }
            }
            finally { readiness.Dispose(); }

            await _viewModel.RefreshAsync();
            _timer.Start();
        };
        // The PasswordBox is not bindable by design, so the typed value is handed to the view model here
        // and nowhere else. It never leaves this process except as the POST body to the local bridge.
        Closed += (_, _) =>
        {
            _timer.Stop();
            _viewModel.Dispose();
        };
    }

    private void TunnelTokenBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.PasswordBox box) _viewModel.TunnelTokenInput = box.Password;
    }
}
