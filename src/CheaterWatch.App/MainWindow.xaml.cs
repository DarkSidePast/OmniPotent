using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using CheaterWatch.App.ViewModels;

namespace CheaterWatch.App;

public partial class MainWindow : Window
{
    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        var iconResource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/OmniPotent.ico", UriKind.Absolute))
            ?? throw new FileNotFoundException("The application icon resource could not be loaded.");
        using var iconStream = iconResource.Stream;
        using var applicationIcon = new System.Drawing.Icon(iconStream);
        Icon = Imaging.CreateBitmapSourceFromHIcon(
            applicationIcon.Handle,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
        DataContext = viewModel;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            await viewModel.InitializeAsync();
        }
    }
}