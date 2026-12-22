using System.Windows;

namespace WpfRewriteApp;

public partial class MainWindow : Window
{
    public int ClickCount { get; private set; }

    public MainWindow()
    {
        var vm = new MainViewModel();
        InitializeComponent();
        DataContext = vm;
    }

    private void OnIncrementClick(object sender, RoutedEventArgs e)
    {
        ClickCount++;
    }
}
