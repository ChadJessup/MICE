using MICE.WPF.ViewModels;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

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
            this.PreviewKeyDown += (sender, e) => e.Handled = this.HandleShortcut(e) || this.viewport.NESVM.SetKey(e.Key, isPressed: true);
            this.PreviewKeyUp += (sender, e) => e.Handled = this.viewport.NESVM.SetKey(e.Key, isPressed: false);

            // Stop the emulation thread before the window goes away.
            this.Closing += (sender, e) =>
            {
                this.titleTimer.Stop();

                // Powers off (saving battery RAM) and closes the audio device.
                this.viewport.NESVM.Shutdown();
            };

            // Show the cartridge and the emulated frame rate in the title, once a second.
            this.titleTimer.Interval = TimeSpan.FromSeconds(1);
            this.titleTimer.Tick += (sender, e) => this.UpdateTitle();
            this.titleTimer.Start();

            // A ROM path on the command line is loaded straight away.
            this.Loaded += (sender, e) =>
            {
                this.SetScale(3);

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

            this.Title = !nesVM.IsPoweredOn ? "MICE"
                : nesVM.IsPaused ? $"MICE - {nesVM.CartridgeName} - Paused"
                : $"MICE - {nesVM.CartridgeName} - {fps:F1} fps";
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

        private void HardResetCommandExecuted(object sender, ExecutedRoutedEventArgs e) => this.viewport.NESVM.HardReset();

        // F11, Ctrl+1..4, Ctrl+I and Ctrl+M (the menus show them; WPF menus don't bind InputGestureText by themselves).
        private bool HandleShortcut(KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            switch (key)
            {
                case Key.F11: this.SetFullscreen(!this.isFullscreen); return true;
                case Key.D1 when ctrl: this.SetScale(1); return true;
                case Key.D2 when ctrl: this.SetScale(2); return true;
                case Key.D3 when ctrl: this.SetScale(3); return true;
                case Key.D4 when ctrl: this.SetScale(4); return true;
                case Key.I when ctrl: this.SetIntegerScaling(!this.viewport.IsIntegerScaling); return true;
                case Key.M when ctrl: this.SetMuted(!this.viewport.NESVM.IsMuted); return true;
                default: return false;
            }
        }

        private void Scale1Click(object sender, RoutedEventArgs e) => this.SetScale(1);
        private void Scale2Click(object sender, RoutedEventArgs e) => this.SetScale(2);
        private void Scale3Click(object sender, RoutedEventArgs e) => this.SetScale(3);
        private void Scale4Click(object sender, RoutedEventArgs e) => this.SetScale(4);
        private void IntegerScalingClick(object sender, RoutedEventArgs e) => this.SetIntegerScaling(this.integerScalingItem.IsChecked);
        private void FullscreenClick(object sender, RoutedEventArgs e) => this.SetFullscreen(this.fullscreenItem.IsChecked);
        private void MuteClick(object sender, RoutedEventArgs e) => this.SetMuted(this.muteItem.IsChecked);

        private void SetIntegerScaling(bool isIntegerScaling)
        {
            this.viewport.IsIntegerScaling = isIntegerScaling;
            this.integerScalingItem.IsChecked = isIntegerScaling;
        }

        private void SetMuted(bool isMuted)
        {
            this.viewport.NESVM.IsMuted = isMuted;
            this.muteItem.IsChecked = isMuted;
        }

        /// <summary>
        /// Sizes the window so the picture is shown at <paramref name="multiple"/> times 256x240 physical pixels.
        /// </summary>
        private void SetScale(int multiple)
        {
            this.SetFullscreen(false);
            this.WindowState = WindowState.Normal;
            this.UpdateLayout();

            var dpi = VisualTreeHelper.GetDpi(this);
            var chromeWidth = this.ActualWidth - this.viewport.ActualWidth;
            var chromeHeight = this.ActualHeight - this.viewport.ActualHeight;

            this.Width = chromeWidth + (256 * multiple / dpi.DpiScaleX);
            this.Height = chromeHeight + (240 * multiple / dpi.DpiScaleY);
        }

        private bool isFullscreen;
        private WindowState stateBeforeFullscreen;

        /// <summary>
        /// Borderless fullscreen on whichever monitor the window is on: no border, menu or status bar, maximized over the
        /// taskbar. Turning it off restores the window as it was.
        /// </summary>
        private void SetFullscreen(bool isFullscreen)
        {
            this.fullscreenItem.IsChecked = isFullscreen;
            if (isFullscreen == this.isFullscreen)
            {
                return;
            }

            this.isFullscreen = isFullscreen;
            if (isFullscreen)
            {
                this.stateBeforeFullscreen = this.WindowState;
                this.menu.Visibility = Visibility.Collapsed;
                this.statusBar.Visibility = Visibility.Collapsed;

                // A window only covers the taskbar if it's maximized after losing its border.
                this.WindowState = WindowState.Normal;
                this.WindowStyle = WindowStyle.None;
                this.ResizeMode = ResizeMode.NoResize;
                this.WindowState = WindowState.Maximized;
            }
            else
            {
                this.WindowStyle = WindowStyle.SingleBorderWindow;
                this.ResizeMode = ResizeMode.CanResize;
                this.WindowState = this.stateBeforeFullscreen;
                this.menu.Visibility = Visibility.Visible;
                this.statusBar.Visibility = Visibility.Visible;
            }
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
