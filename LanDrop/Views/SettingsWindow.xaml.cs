using System;
using System.IO;
using System.Windows;
using LanDrop.Helpers;
using LanDrop.Models;
using LanDrop.Networking;

namespace LanDrop.Views
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings;

        public SettingsWindow(AppSettings settings)
        {
            _settings = settings;
            InitializeComponent();

            TransferPortBox.Text  = _settings.TransferPort.ToString();
            DiscoveryPortBox.Text = _settings.DiscoveryPort.ToString();
            SavePathBox.Text      = _settings.ReceiveSavePath;
            PinBox.Text           = _settings.PinCode ?? string.Empty;
            AutoAcceptBox.IsChecked = _settings.AutoAccept;

            Loaded += (_, _) =>
            {
                WindowHelper.ApplyTitleBarColor(this, App.Settings?.DarkMode ?? false);
            };
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                InitialDirectory = SavePathBox.Text.Trim(),
                Title = "Select Default Save Folder"
            };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                SavePathBox.Text = dlg.FolderName;
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            // Check everything first, so an invalid field changes nothing
            if (!int.TryParse(TransferPortBox.Text.Trim(), out int tp) || tp is < 1024 or > 65535)
            {
                MessageBox.Show("Transfer Port must be a valid port number between 1024 and 65535.", "Invalid Port", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(DiscoveryPortBox.Text.Trim(), out int dp) || dp is < 1024 or > 65535)
            {
                MessageBox.Show("Discovery Port must be a valid port number between 1024 and 65535.", "Invalid Port", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string pin = PinBox.Text.Trim();
            if (pin.Length is > 0 and < 4)
            {
                MessageBox.Show("Use a PIN of at least 4 characters, or leave it empty for no PIN.", "Invalid PIN", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string savePath = SavePathBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                try
                {
                    Directory.CreateDirectory(savePath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not use save folder: {ex.Message}", "Invalid Path", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            try
            {
                PortSettings.Apply(_settings, tp, dp, App.Receiver, App.Discovery);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open the new port, so the old ports are still in use: {ex.Message}", "Port Unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!string.IsNullOrWhiteSpace(savePath))
                _settings.ReceiveSavePath = savePath;
            _settings.PinCode    = pin.Length > 0 ? pin : null;
            _settings.AutoAccept = AutoAcceptBox.IsChecked == true;
            App.SettingsSvc.Save(_settings);
            DialogResult = true;
            Close();
        }
    }
}
