using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CleanGuard.Core;

namespace CleanGuard.Views
{
    public enum FluentDialogSeverity
    {
        Informational = 0,
        Success = 1,
        Warning = 2,
        Error = 3
    }

    public enum FluentDialogResult
    {
        Cancel = 0,
        Primary = 1,
        Secondary = 2
    }

    public partial class FluentDialog : Window
    {
        public static bool SuppressDialogsForQa { get; set; }
        public FluentDialogResult Outcome { get; private set; }
        private readonly bool _isDanger;

        public FluentDialog(
            string title,
            string message,
            FluentDialogSeverity severity,
            string primaryText,
            string secondaryText,
            string tertiaryText,
            bool isDanger)
        {
            InitializeComponent();
            _isDanger = isDanger;
            Outcome = FluentDialogResult.Cancel;
            Icon = IconHelper.GetBrandImageSource();

            SourceInitialized += delegate
            {
                ThemeManager.ApplyToWindow(this);
                Rect wa = NativeMethods.GetMonitorWorkingAreaDip(this);
                MaxHeight = Math.Max(260, wa.Height - 24);
                MaxWidth = Math.Min(480, Math.Max(360, wa.Width - 24));
            };

            Loaded += delegate
            {
                if (_isDanger && BtnSecondary.Visibility == Visibility.Visible)
                    BtnSecondary.Focus();
                else if (BtnTertiary.Visibility == Visibility.Visible)
                    BtnTertiary.Focus();
                else if (BtnPrimary.Visibility == Visibility.Visible)
                    BtnPrimary.Focus();
            };

            Title = title ?? "DAFT CLEAN";
            TxtTitle.Text = title ?? "提示";
            TxtMessage.Text = message ?? "";
            ApplySeverityVisual(severity);

            if (isDanger)
                BtnPrimary.Style = (Style)FindResource("SoftDangerButton");

            bool hasSecondary = !string.IsNullOrEmpty(secondaryText);
            bool hasTertiary = !string.IsNullOrEmpty(tertiaryText);

            BtnPrimary.Content = string.IsNullOrEmpty(primaryText) ? "确定" : primaryText;

            if (!hasSecondary && !hasTertiary)
            {
                // 单按钮居中右对齐（占半宽）
                ColBtn1.Width = new GridLength(1, GridUnitType.Star);
                ColGap1.Width = new GridLength(8);
                ColBtn2.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(BtnPrimary, 2);
                BtnSecondary.Visibility = Visibility.Collapsed;
            }
            else if (hasSecondary && !hasTertiary)
            {
                BtnSecondary.Content = secondaryText;
                BtnSecondary.Visibility = Visibility.Visible;
            }
            else
            {
                ColGap2.Width = new GridLength(8);
                ColBtn3.Width = new GridLength(1, GridUnitType.Star);
                BtnSecondary.Content = secondaryText;
                BtnSecondary.Visibility = Visibility.Visible;
                BtnTertiary.Content = tertiaryText;
                BtnTertiary.Visibility = Visibility.Visible;
            }
        }

        private void ApplySeverityVisual(FluentDialogSeverity severity)
        {
            if (severity == FluentDialogSeverity.Success)
            {
                IconCircle.SetResourceReference(Border.BackgroundProperty, "SuccessBrush");
                TxtSeverityGlyph.Text = "\uE73E";
            }
            else if (severity == FluentDialogSeverity.Warning)
            {
                IconCircle.SetResourceReference(Border.BackgroundProperty, "WarningBrush");
                TxtSeverityGlyph.Text = "\uE814";
            }
            else if (severity == FluentDialogSeverity.Error)
            {
                IconCircle.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
                TxtSeverityGlyph.Text = "\uE711";
            }
            else
            {
                IconCircle.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                TxtSeverityGlyph.Text = "\uE946";
            }

            if (ThemeManager.IsHighContrastActive)
            {
                TxtSeverityGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "InverseFocusStrokeBrush");
            }
            else if (severity == FluentDialogSeverity.Informational)
            {
                TxtSeverityGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextOnAccentBrush");
            }
            else if (ThemeManager.IsEffectiveDark)
            {
                TxtSeverityGlyph.Foreground = new SolidColorBrush(Color.FromRgb(20, 20, 20));
            }
            else
            {
                TxtSeverityGlyph.Foreground = Brushes.White;
            }
        }

        private void BtnPrimary_Click(object sender, RoutedEventArgs e)
        {
            Outcome = FluentDialogResult.Primary;
            DialogResult = true;
            Close();
        }

        private void BtnSecondary_Click(object sender, RoutedEventArgs e)
        {
            Outcome = BtnTertiary.Visibility == Visibility.Visible ? FluentDialogResult.Secondary : FluentDialogResult.Cancel;
            DialogResult = (BtnTertiary.Visibility == Visibility.Visible);
            Close();
        }

        private void BtnTertiary_Click(object sender, RoutedEventArgs e)
        {
            Outcome = FluentDialogResult.Cancel;
            DialogResult = false;
            Close();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Outcome = FluentDialogResult.Cancel;
                DialogResult = false;
                Close();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && !_isDanger)
            {
                if (!BtnSecondary.IsKeyboardFocused && !BtnTertiary.IsKeyboardFocused)
                {
                    BtnPrimary_Click(sender, null);
                    e.Handled = true;
                }
            }
        }

        private static Window ResolveSafeOwner(Window owner)
        {
            if (owner != null && owner.IsVisible && owner.Left > -2400)
                return owner;
            return null;
        }

        public static void ShowInfo(Window owner, string title, string message)
        {
            if (SuppressDialogsForQa) return;
            FluentDialog dlg = new FluentDialog(title, message, FluentDialogSeverity.Informational, "确定", null, null, false);
            Window safeOwner = ResolveSafeOwner(owner);
            if (safeOwner != null) dlg.Owner = safeOwner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
        }

        public static void ShowSuccess(Window owner, string title, string message)
        {
            if (SuppressDialogsForQa) return;
            FluentDialog dlg = new FluentDialog(title, message, FluentDialogSeverity.Success, "确定", null, null, false);
            Window safeOwner = ResolveSafeOwner(owner);
            if (safeOwner != null) dlg.Owner = safeOwner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
        }

        public static void ShowWarning(Window owner, string title, string message)
        {
            if (SuppressDialogsForQa) return;
            FluentDialog dlg = new FluentDialog(title, message, FluentDialogSeverity.Warning, "知道了", null, null, false);
            Window safeOwner = ResolveSafeOwner(owner);
            if (safeOwner != null) dlg.Owner = safeOwner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
        }

        public static bool Confirm(Window owner, string title, string message, string primaryText, string cancelText, bool isDanger)
        {
            if (SuppressDialogsForQa) return false;
            FluentDialogSeverity sev = isDanger ? FluentDialogSeverity.Warning : FluentDialogSeverity.Informational;
            FluentDialog dlg = new FluentDialog(title, message, sev, primaryText ?? "确定", cancelText ?? "取消", null, isDanger);
            Window safeOwner = ResolveSafeOwner(owner);
            if (safeOwner != null) dlg.Owner = safeOwner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
            return dlg.Outcome == FluentDialogResult.Primary;
        }

        public static FluentDialogResult ConfirmThreeWay(Window owner, string title, string message, string primaryText, string secondaryText, string cancelText)
        {
            if (SuppressDialogsForQa) return FluentDialogResult.Cancel;
            FluentDialog dlg = new FluentDialog(title, message, FluentDialogSeverity.Warning, primaryText, secondaryText, cancelText, false);
            Window safeOwner = ResolveSafeOwner(owner);
            if (safeOwner != null) dlg.Owner = safeOwner;
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowDialog();
            return dlg.Outcome;
        }
    }
}
