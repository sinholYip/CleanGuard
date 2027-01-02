using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using CleanGuard.Core;
using CleanGuard.Modules.AppUninstaller;

namespace CleanGuard.Views
{
    public partial class LeftoverCleanupDialog : Window
    {
        private readonly LeftoverScanResult _scanResult;

        public List<LeftoverEntry> SelectedEntries
        {
            get
            {
                return _scanResult != null && _scanResult.Items != null
                    ? _scanResult.Items.Where(x => x.IsChecked).ToList()
                    : new List<LeftoverEntry>();
            }
        }

        public LeftoverCleanupDialog(LeftoverScanResult scanResult, bool isForceRemoval)
        {
            InitializeComponent();
            Icon = IconHelper.GetBrandImageSource();
            SourceInitialized += delegate
            {
                ThemeManager.ApplyToWindow(this);
                Rect wa = NativeMethods.GetMonitorWorkingAreaDip(this);
                if (wa.Width >= 320 && wa.Height >= 240)
                {
                    double maxW = Math.Max(520, wa.Width - 24);
                    double maxH = Math.Max(380, wa.Height - 24);
                    MinWidth = Math.Min(600, maxW);
                    MinHeight = Math.Min(440, maxH);
                    MaxWidth = maxW;
                    MaxHeight = maxH;
                    if (Width > maxW) Width = maxW;
                    if (Height > maxH) Height = maxH;
                }
            };

            _scanResult = scanResult ?? new LeftoverScanResult();
            TxtTitle.Text = isForceRemoval
                ? string.Format("强力卸载深度清理 — {0}", _scanResult.AppName)
                : string.Format("卸载残留深度扫描 — {0}", _scanResult.AppName);
            TxtSummary.Text = _scanResult.Summary ?? "";

            LbLeftovers.ItemsSource = _scanResult.Items;
            EmptyHint.Visibility = _scanResult.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateSelectionStatus();
        }

        private void UpdateSelectionStatus()
        {
            int count = 0;
            long bytes = 0;
            foreach (LeftoverEntry item in _scanResult.Items)
            {
                if (item.IsChecked)
                {
                    count++;
                    bytes += item.SizeBytes;
                }
            }
            TxtSelectedInfo.Text = string.Format("已勾选 {0} / {1} 项残留（预计释放 {2}）",
                count, _scanResult.Items.Count, AppConfig.FormatSize(bytes));
            BtnCleanNow.IsEnabled = count > 0;
        }

        private void ChkItem_Click(object sender, RoutedEventArgs e)
        {
            UpdateSelectionStatus();
        }

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (LeftoverEntry item in _scanResult.Items) item.IsChecked = true;
            UpdateSelectionStatus();
        }

        private void BtnSelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (LeftoverEntry item in _scanResult.Items) item.IsChecked = false;
            UpdateSelectionStatus();
        }

        private void BtnCleanNow_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedEntries.Count == 0) return;
            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        }
    }
}
