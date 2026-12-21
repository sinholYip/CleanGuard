using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Web.Script.Serialization;

namespace CleanGuard.Modules.PopupBlocker
{
    public enum PopupBlockAction
    {
        CloseWindow = 0,
        HideWindow = 1,
        TerminateProcess = 2,
        IfeoBlock = 3
    }

    public enum PopupScreenRegion
    {
        Any = 0,
        RightBottom = 1,
        RightTop = 2,
        LeftBottom = 3,
        LeftTop = 4,
        Center = 5,
        FullScreen = 6
    }

    public static class PopupRegionHelper
    {
        public static string GetDisplayName(PopupScreenRegion region)
        {
            switch (region)
            {
                case PopupScreenRegion.RightBottom: return "右下窗口";
                case PopupScreenRegion.RightTop: return "右上窗口";
                case PopupScreenRegion.LeftBottom: return "左下窗口";
                case PopupScreenRegion.LeftTop: return "左上窗口";
                case PopupScreenRegion.Center: return "中间窗口";
                case PopupScreenRegion.FullScreen: return "全屏窗口";
                default: return "任意位置";
            }
        }
    }

    public class PopupRule : INotifyPropertyChanged
    {
        private bool _isEnabled;
        private int _blockCount;
        private string _lastTriggerText;

        public string Id { get; set; }
        public string Name { get; set; }
        public string GroupName { get; set; } // 分类标签："办公文档" / "自定义规则" / "社区规则" 等
        public string ProcessName { get; set; } // 支持精确名、| 多进程、* 通配符、regex: 正则
        public string ExecutablePath { get; set; }
        public string PathKeyword { get; set; } // 可执行文件路径特征（支持 | 多词、* 通配符、regex:）
        public string ClassName { get; set; } // 窗口类名特征（支持 | 多词、* 通配符、regex:）
        public string TitleKeyword { get; set; } // 标题特征（支持 | 多词、* 通配符、regex:、[EMPTY]）
        public string ExcludeTitleKeyword { get; set; } // 防误杀标题排除词（命中则放行，支持 | / * / regex:）
        public PopupScreenRegion Region { get; set; }
        public int MinWidth { get; set; }
        public int MinHeight { get; set; }
        public int MaxWidth { get; set; }
        public int MaxHeight { get; set; }
        public bool RequirePopupStyle { get; set; } // 仅匹配具备弹窗样式/非最大化主窗特征的窗口
        public PopupBlockAction Action { get; set; }
        public bool IsBuiltIn { get; set; }
        public string SnapshotPath { get; set; }

        public bool IsEnabled
        {
            get { return _isEnabled; }
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    OnPropertyChanged("IsEnabled");
                    OnPropertyChanged("StatusLabel");
                }
            }
        }

        public int BlockCount
        {
            get { return _blockCount; }
            set
            {
                if (_blockCount != value)
                {
                    _blockCount = value;
                    OnPropertyChanged("BlockCount");
                    OnPropertyChanged("BlockCountText");
                }
            }
        }

        public string LastTriggerText
        {
            get { return _lastTriggerText; }
            set
            {
                if (_lastTriggerText != value)
                {
                    _lastTriggerText = value;
                    OnPropertyChanged("LastTriggerText");
                }
            }
        }

        [ScriptIgnore]
        public string RegionText
        {
            get { return PopupRegionHelper.GetDisplayName(Region); }
        }

        [ScriptIgnore]
        public string ActionText
        {
            get
            {
                switch (Action)
                {
                    case PopupBlockAction.HideWindow: return "仅隐藏";
                    case PopupBlockAction.TerminateProcess: return "强杀进程";
                    case PopupBlockAction.IfeoBlock: return "源头禁启";
                    default: return "关闭窗口";
                }
            }
        }

        [ScriptIgnore]
        public string BlockCountText
        {
            get { return string.Format("{0} 次", BlockCount); }
        }

        [ScriptIgnore]
        public string StatusLabel
        {
            get { return IsEnabled ? "拦截中" : "已停用"; }
        }

        [ScriptIgnore]
        public string ConditionSummary
        {
            get
            {
                List<string> parts = new List<string>();
                parts.Add(string.IsNullOrWhiteSpace(ProcessName) ? "任意进程" : ProcessName);
                if (!string.IsNullOrWhiteSpace(PathKeyword))
                    parts.Add("路径:" + PathKeyword);
                if (!string.IsNullOrWhiteSpace(ClassName))
                    parts.Add("类名:" + ClassName);
                if (!string.IsNullOrWhiteSpace(TitleKeyword))
                    parts.Add("标题:" + TitleKeyword);
                if (!string.IsNullOrWhiteSpace(ExcludeTitleKeyword))
                    parts.Add("排除:" + ExcludeTitleKeyword);
                if (RequirePopupStyle)
                    parts.Add("仅弹窗样式");
                return string.Join(" · ", parts.ToArray());
            }
        }

        public PopupRule()
        {
            Id = Guid.NewGuid().ToString("N");
            GroupName = "自定义规则";
            _isEnabled = true;
            Region = PopupScreenRegion.Any;
            Action = PopupBlockAction.CloseWindow;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class InspectedWindowInfo
    {
        public IntPtr Hwnd { get; set; }
        public uint ProcessId { get; set; }
        public string ProcessName { get; set; }
        public string ExecutablePath { get; set; }
        public string Title { get; set; }
        public string ClassName { get; set; }
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long WindowStyle { get; set; }
        public long WindowExStyle { get; set; }
        public PopupScreenRegion Region { get; set; }
        public bool IsProtected { get; set; }
        public bool IsElevated { get; set; }
        public string SnapshotPath { get; set; }
        public int SuspicionScore { get; set; }
        public string HeuristicTags { get; set; }

        public string RegionText
        {
            get { return PopupRegionHelper.GetDisplayName(Region); }
        }
    }

    public class PopupWindowRecord
    {
        public string Id { get; set; }
        public long TimestampTicks { get; set; }
        public string TimeText { get; set; }
        public string ProcessName { get; set; }
        public string ExecutablePath { get; set; }
        public string WindowTitle { get; set; }
        public string ClassName { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public PopupScreenRegion Region { get; set; }
        public string SnapshotPath { get; set; }
        public bool WasBlocked { get; set; }
        public string MatchedRuleId { get; set; }
        public string MatchedRuleName { get; set; }
        public int SuspicionScore { get; set; }
        public string HeuristicTags { get; set; }

        [ScriptIgnore]
        public string RecordActionButtonText
        {
            get { return WasBlocked ? "误杀停用" : "加入拦截"; }
        }

        [ScriptIgnore]
        public string RegionText
        {
            get { return PopupRegionHelper.GetDisplayName(Region); }
        }

        [ScriptIgnore]
        public string DisplayTitle
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(WindowTitle))
                    return WindowTitle;
                return string.Format("[无标题窗口] {0} ({1})", ProcessName, ClassName);
            }
        }

        [ScriptIgnore]
        public string SizeAndClassText
        {
            get
            {
                string baseInfo = string.Format("{0} · {1}x{2} · 类名: {3}",
                    ProcessName, Width, Height, string.IsNullOrEmpty(ClassName) ? "-" : ClassName);
                if (!string.IsNullOrWhiteSpace(HeuristicTags))
                    return baseInfo + " · 特征: " + HeuristicTags;
                return baseInfo;
            }
        }

        [ScriptIgnore]
        public bool HasSuspicionBadge
        {
            get { return WasBlocked || SuspicionScore >= 45; }
        }

        [ScriptIgnore]
        public bool IsHighSuspicion
        {
            get { return !WasBlocked && SuspicionScore >= 65; }
        }

        [ScriptIgnore]
        public string SuspicionBadgeText
        {
            get
            {
                if (WasBlocked)
                    return string.IsNullOrWhiteSpace(MatchedRuleName) ? "已自动拦截" : ("已拦截 · " + MatchedRuleName);
                if (SuspicionScore >= 65)
                    return string.Format("高疑似广告 ({0}分)", SuspicionScore);
                if (SuspicionScore >= 45)
                    return string.Format("疑似弹窗 ({0}分)", SuspicionScore);
                return string.Empty;
            }
        }

        [ScriptIgnore]
        public ImageSource SnapshotPreview
        {
            get
            {
                return LoadUnlockedBitmap(SnapshotPath);
            }
        }

        public static ImageSource LoadUnlockedBitmap(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            try
            {
                BitmapImage bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource = new Uri(filePath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }
    }
}
