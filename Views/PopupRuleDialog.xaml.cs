using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CleanGuard.Modules.PopupBlocker;

namespace CleanGuard.Views
{
    public partial class PopupRuleDialog : Window
    {
        public PopupRule ResultRule { get; private set; }

        public PopupRuleDialog(InspectedWindowInfo picked, PopupRule existingRule)
        {
            InitializeComponent();

            if (existingRule != null)
            {
                TxtDialogHeader.Text = "编辑弹窗拦截规则";
                ResultRule = existingRule;
                TbRuleName.Text = existingRule.Name;
                TbProcessName.Text = existingRule.ProcessName;
                TbClassName.Text = existingRule.ClassName;
                TbTitleKeyword.Text = existingRule.TitleKeyword;
                SelectComboByTag(CbRegion, ((int)existingRule.Region).ToString());
                SelectComboByTag(CbAction, ((int)existingRule.Action).ToString());

                TxtSnapMetaProc.Text = string.IsNullOrEmpty(existingRule.ProcessName) ? "自定义进程规则" : existingRule.ProcessName;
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
                TbClassName.Text = picked.ClassName;
                TbTitleKeyword.Text = (!string.IsNullOrWhiteSpace(picked.Title) && picked.Title.Length <= 18) ? picked.Title : "";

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
                Height = 400;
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

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            string ruleName = (TbRuleName.Text ?? "").Trim();
            string proc = (TbProcessName.Text ?? "").Trim();
            string cls = (TbClassName.Text ?? "").Trim();
            string titleKw = (TbTitleKeyword.Text ?? "").Trim();

            if (string.IsNullOrEmpty(ruleName))
            {
                MessageBox.Show("规则名称不能为空。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrEmpty(proc) && string.IsNullOrEmpty(cls) && string.IsNullOrEmpty(titleKw))
            {
                MessageBox.Show("请至少填写「目标进程名」、「窗口类名」或「标题包含词」中的一项，防止误拦截正常窗口。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ResultRule.Name = ruleName;
            ResultRule.ProcessName = proc;
            ResultRule.ClassName = cls;
            ResultRule.TitleKeyword = titleKw;

            ComboBoxItem regItem = CbRegion.SelectedItem as ComboBoxItem;
            int regVal = regItem != null ? Convert.ToInt32(regItem.Tag) : 0;
            ResultRule.Region = (PopupScreenRegion)regVal;

            ComboBoxItem actItem = CbAction.SelectedItem as ComboBoxItem;
            int actVal = actItem != null ? Convert.ToInt32(actItem.Tag) : 0;
            ResultRule.Action = (PopupBlockAction)actVal;
            ResultRule.IsEnabled = true;

            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
