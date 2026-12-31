using System;
using System.Windows;

namespace MoaZip;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.ContentRendered += Start;
            window.Show();
            async void Start(object? sender, EventArgs args)
            {
                window.ContentRendered -= Start;
                await window.AcceptArgs(e.Args);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.GetBaseException().Message, "모아집을 시작할 수 없습니다", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
