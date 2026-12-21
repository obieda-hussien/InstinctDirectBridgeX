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
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await _viewModel.RefreshAsync();

        Loaded += async (_, _) =>
        {
            await _viewModel.RefreshAsync();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _viewModel.Dispose();
        };
    }
}
