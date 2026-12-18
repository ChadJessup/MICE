using MICE.WPF.ViewModels;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;

namespace MICE.WPF
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            this.InitializeComponent();

            this.DataContext = new MainWindowViewModel(this.viewport.NESVM);

            // Controller 1 comes from the keyboard. Mapped keys are handled here so they don't move focus or open menus.
            this.PreviewKeyDown += (sender, e) => e.Handled = this.viewport.NESVM.SetKey(e.Key, isPressed: true);
            this.PreviewKeyUp += (sender, e) => e.Handled = this.viewport.NESVM.SetKey(e.Key, isPressed: false);

            // Stop the emulation thread before the window goes away.
            this.Closing += (sender, e) =>
            {
                this.titleTimer.Stop();
                this.viewport.NESVM.PowerOff();
            };

            // Show the cartridge and the emulated frame rate in the title, once a second.
            this.titleTimer.Interval = TimeSpan.FromSeconds(1);
            this.titleTimer.Tick += (sender, e) => this.UpdateTitle();
            this.titleTimer.Start();

            // A ROM path on the command line is loaded straight away.
            this.Loaded += (sender, e) =>
            {
                var args = Environment.GetCommandLineArgs();
                if (args.Length > 1 && File.Exists(args[1]))
                {
                    this.viewport.NESVM.LoadCartridge(args[1]);
                }
            };
        }

        private readonly DispatcherTimer titleTimer = new DispatcherTimer();
        private readonly Stopwatch titleClock = Stopwatch.StartNew();
        private long lastTitleFrame;

        private void UpdateTitle()
        {
            var nesVM = this.viewport.NESVM;
            var frame = nesVM.NES.CurrentFrame;
            var fps = (frame - this.lastTitleFrame) / this.titleClock.Elapsed.TotalSeconds;

            this.lastTitleFrame = frame;
            this.titleClock.Restart();

            this.Title = nesVM.IsPoweredOn
                ? $"MICE - {nesVM.CartridgeName} - {fps:F1} fps"
                : "MICE";
        }

        private void ExitCommandExecuted(object sender, ExecutedRoutedEventArgs e) => Application.Current.Shutdown();

        private void OpenCommandExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            // if (string.IsNullOrWhiteSpace(Properties.Settings.Default.LastDirectory))
            // {
            //     Properties.Settings.Default.LastDirectory = Environment.CurrentDirectory;
            // }

            var initialDirectory = Directory.GetCurrentDirectory();// Properties.Settings.Default.LastDirectory;

            OpenFileDialog openFileDialog = new OpenFileDialog
            {
                Filter = "iNES files (*.nes)|*.nes|All files (*.*)|*.*",
                RestoreDirectory = true,
                InitialDirectory = initialDirectory,
            };

            if (openFileDialog.ShowDialog() == true)
            {
                // Properties.Settings.Default.LastDirectory = System.IO.Path.GetDirectoryName(openFileDialog.FileName);
                // Properties.Settings.Default.Save();

                (this.viewport.DataContext as NESViewModel).LoadCartridge(openFileDialog.FileName);
            }
        }

        private void HardResetCommandExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            this.viewport.NESVM.PowerOff();
            this.viewport.NESVM.PowerOn();
        }

        private void PauseCommandExecuted(object sender, ExecutedRoutedEventArgs e) => this.viewport.NESVM.Pause(!this.viewport.NESVM.IsPaused);
        private void SoftResetCommandExecuted(object sender, ExecutedRoutedEventArgs e) => this.viewport.NESVM.Reset();
        private void PowerOffCommandExecuted(object sender, ExecutedRoutedEventArgs e) => this.viewport.NESVM.PowerOff();

        private void ShowMemoryViewerCommandExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            var memoryWindow = new MemoryViewerWindow(this.viewport.NESVM);

            memoryWindow.Owner = this;
            memoryWindow.Show();
        }

        private void IsSystemRunning(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = (this.viewport.DataContext as NESViewModel).IsPoweredOn;
        private void AlwaysTrue(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = true;

        private void IsMemoryViewerOpen(object sender, CanExecuteRoutedEventArgs e)
        {

        }
    }
}
