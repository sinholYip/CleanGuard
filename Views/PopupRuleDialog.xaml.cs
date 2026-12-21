using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CleanGuard.Core;
using CleanGuard.Modules.PopupBlocker;

namespace CleanGuard.Views
{
    public partial class PopupRuleDialog : Window
    {
        public PopupRule ResultRule { get; private set; }

        public PopupRuleDialog(InspectedWindowInfo picked, PopupRule existingRule)
        {
            InitializeComponent();
            Icon = IconHelper.GetBrandImageSource();
            SourceInitialized += delegate
            {
                NativeMethods.ApplyRoundedBorderlessFrame(new WindowInteropHelper(this).Handle);
            };

            if (existingRule != null)
            {
                TxtDialogHeader.Text = "编辑弹窗拦截规则";
                ResultRule = existingRule;
                TbRuleName.Text = existingRule.Name;
                TbProcessName.Text = existingRule.ProcessName;
                TbPathKeyword.Text = existingRule.PathKeyword ?? "";
                TbClassName.Text = existingRule.ClassName;
                TbTitleKeyword.Text = existingRule.TitleKeyword;
                TbExcludeTitle.Text = existingRule.ExcludeTitleKeyword ?? "";
                ChkRequirePopupStyle.IsChecked = existingRule.RequirePopupStyle;
                SelectComboByTag(CbRegion, ((int)existingRule.Region).ToString());
                SelectComboByTag(CbAction, ((int)existingRule.Action).ToString());

                TxtSnapMetaProc.Text = string.IsNullOrEmpty(existingRule.ProcessName) ? "自定义特征规则" : existingRule.ProcessName;
                TxtSnapMetaSize.Text = string.Format("累计已拦截：{0} 次", existingRule.BlockCount);
                TxtSnapMetaPath.Text = existingRule.ExecutablePath ?? "";
                if (!string.IsNullOrEmpty(existingRule.SnapshotPath) && File.Exists(existingRule.SnapshotPath))
                {
                    ImgSnapshot.Source = PopupWindowRecord.LoadUnlockedBitmap(existingRule.SnapshotPath);
                }
            }
            else if (picked != null)
            {
                ResultRule = new PopupRule();
                string appBase = !string.IsNullOrEmpty(picked.ProcessName)
                    ? Path.GetFileNameWithoutExtension(picked.ProcessName)
                    : "未知程序";

                ResultRule.ExecutablePath = picked.ExecutablePath;
                ResultRule.SnapshotPath = picked.SnapshotPath;
                // 限定尺寸上限（目标弹窗尺寸 + 容差），避免误伤同进程的同类名全屏主窗口
                ResultRule.MaxWidth = Math.Max(picked.Width + 120, 680);
                ResultRule.MaxHeight = Math.Max(picked.Height + 120, 560);

                TbRuleName.Text = string.Format("{0} 弹窗 ({1})", appBase, picked.RegionText);
                TbProcessName.Text = picked.ProcessName;
                TbPathKeyword.Text = "";
                TbClassName.Text = picked.ClassName;
                TbTitleKeyword.Text = (!string.IsNullOrWhiteSpace(picked.Title) && picked.Title.Length <= 18) ? picked.Title : "";
                TbExcludeTitle.Text = "设置|登录|保存|退出|确认";
                ChkRequirePopupStyle.IsChecked = true;

                PopupScreenRegion defaultReg = (picked.Region == PopupScreenRegion.RightBottom || picked.Region == PopupScreenRegion.RightTop)
                    ? picked.Region
                    : PopupScreenRegion.Any;
                SelectComboByTag(CbRegion, ((int)defaultReg).ToString());
                SelectComboByTag(CbAction, "0");

                TxtSnapMetaProc.Text = picked.ProcessName;
                TxtSnapMetaSize.Text = string.Format("位置：{0} · 尺寸：{1} x {2}", picked.RegionText, picked.Width, picked.Height);
                TxtSnapMetaPath.Text = picked.ExecutablePath;
                if (!string.IsNullOrEmpty(picked.SnapshotPath) && File.Exists(picked.SnapshotPath))
                {
                    ImgSnapshot.Source = PopupWindowRecord.LoadUnlockedBitmap(picked.SnapshotPath);
                }
            }
            else
            {
                TxtDialogHeader.Text = "手动新建弹窗拦截规则";
                ResultRule = new PopupRule();
                PreviewContainer.Visibility = Visibility.Collapsed;
                Height = 528;
                ChkRequirePopupStyle.IsChecked = true;
                SelectComboByTag(CbRegion, "0");
                SelectComboByTag(CbAction, "0");
            }
        }

        private static void SelectComboByTag(ComboBox cb, string tagValue)
        {
            foreach (object item in cb.Items)
            {
                ComboBoxItem cbi = item as ComboBoxItem;
                if (cbi != null && Convert.ToString(cbi.Tag) == tagValue)
                {
                    cb.SelectedItem = cbi;
                    return;
                }
            }
            if (cb.Items.Count > 0) cb.SelectedIndex = 0;
        }

        private PopupRule BuildDraftRuleFromInputs()
        {
            ComboBoxItem regItem = CbRegion.SelectedItem as ComboBoxItem;
            int regVal = regItem != null ? Convert.ToInt32(regItem.Tag) : 0;
            ComboBoxItem actItem = CbAction.SelectedItem as ComboBoxItem;
            int actVal = actItem != null ? Convert.ToInt32(actItem.Tag) : 0;

            return new PopupRule
            {
                Name = (TbRuleName.Text ?? "").Trim(),
                GroupName = ResultRule != null ? ResultRule.GroupName : "自定义规则",
                ProcessName = (TbProcessName.Text ?? "").Trim(),
                PathKeyword = (TbPathKeyword.Text ?? "").Trim(),
                ClassName = (TbClassName.Text ?? "").Trim(),
                TitleKeyword = (TbTitleKeyword.Text ?? "").Trim(),
                ExcludeTitleKeyword = (TbExcludeTitle.Text ?? "").Trim(),
                Region = (PopupScreenRegion)regVal,
                MaxWidth = ResultRule != null && ResultRule.MaxWidth > 0 ? ResultRule.MaxWidth : 780,
                MaxHeight = ResultRule != null && ResultRule.MaxHeight > 0 ? ResultRule.MaxHeight : 600,
                RequirePopupStyle = ChkRequirePopupStyle.IsChecked == true,
                Action = (PopupBlockAction)actVal
            };
        }

        private void BtnCopyRuleJson_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                PopupRule draft = BuildDraftRuleFromInputs();
                string json = PopupBlockerEngine.SerializeSingleRuleJson(draft);
                Clipboard.SetText(json);
                MessageBox.Show("已将脱敏后的规则 JSON 复制到剪贴板，可直接分享或合并到 community_rules.json！",
                    "复制成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("复制失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            string ruleName = (TbRuleName.Text ?? "").Trim();
            string proc = (TbProcessName.Text ?? "").Trim();
            string pathKw = (TbPathKeyword.Text ?? "").Trim();
            string cls = (TbClassName.Text ?? "").Trim();
            string titleKw = (TbTitleKeyword.Text ?? "").Trim();
            string excludeKw = (TbExcludeTitle.Text ?? "").Trim();

            if (string.IsNullOrEmpty(ruleName))
            {
                MessageBox.Show("规则名称不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if ((string.IsNullOrEmpty(proc) || proc == "*") &&
                string.IsNullOrEmpty(pathKw) &&
                string.IsNullOrEmpty(cls) &&
                string.IsNullOrEmpty(titleKw))
            {
                MessageBox.Show("请至少填写「目标进程」、「路径包含」、「窗口类名」或「标题包含」中的一项，防止误拦截正常窗口。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ResultRule.Name = ruleName;
            ResultRule.ProcessName = proc;
            ResultRule.PathKeyword = pathKw;
            ResultRule.ClassName = cls;
            ResultRule.TitleKeyword = titleKw;
            ResultRule.ExcludeTitleKeyword = excludeKw;
            ResultRule.RequirePopupStyle = ChkRequirePopupStyle.IsChecked == true;

            ComboBoxItem regItem = CbRegion.SelectedItem as ComboBoxItem;
            int regVal = regItem != null ? Convert.ToInt32(regItem.Tag) : 0;
            ResultRule.Region = (PopupScreenRegion)regVal;

            ComboBoxItem actItem = CbAction.SelectedItem as ComboBoxItem;
            int actVal = actItem != null ? Convert.ToInt32(actItem.Tag) : 0;
            PopupBlockAction chosenAction = (PopupBlockAction)actVal;

            if (chosenAction == PopupBlockAction.TerminateProcess || chosenAction == PopupBlockAction.IfeoBlock)
            {
                if (PopupBlockerEngine.IsKillOrIfeoForbidden(proc))
                {
                    MessageBox.Show(
                        string.Format("安全保护：禁止对系统核心或常用主程序 [{0}] 使用「强杀进程 / 源头禁启」模式。\n建议改用「关闭窗口」或「仅隐藏」模式，防止误杀正常软件。", proc),
                        "安全拦截提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (chosenAction == PopupBlockAction.IfeoBlock && !PrivilegeHelper.IsAdministrator())
                {
                    MessageBox.Show("配置「源头禁启 (IFEO)」需要管理员权限，请先点击主窗口右上角「提权模式」后再启用。",
                        "需要管理员权限", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            ResultRule.Action = chosenAction;
            ResultRule.IsEnabled = true;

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
            else if (e.Key == Key.Enter)
            {
                BtnOk_Click(sender, null);
            }
        }
    }
}
