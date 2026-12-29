using System.Windows;
using WebDeployManager.Desktop.ViewModels;

namespace WebDeployManager.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
    }
}
