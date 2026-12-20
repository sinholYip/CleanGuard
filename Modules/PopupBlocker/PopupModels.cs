using System;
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
        public string GroupName { get; set; } // "自定义规则" / "内置规则"
        public string ProcessName { get; set; } // 例如 "wps.exe" (不含路径)
        public string ExecutablePath { get; set; }
        public string ClassName { get; set; }
        public string TitleKeyword { get; set; }
        public PopupScreenRegion Region { get; set; }
        public int MaxWidth { get; set; }
        public int MaxHeight { get; set; }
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
                string proc = string.IsNullOrWhiteSpace(ProcessName) ? "任意进程" : ProcessName;
                string cls = string.IsNullOrWhiteSpace(ClassName) ? "" : (" · 类名:" + ClassName);
                string ttl = string.IsNullOrWhiteSpace(TitleKeyword) ? "" : (" · 标题含:" + TitleKeyword);
                return proc + cls + ttl;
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
        public PopupScreenRegion Region { get; set; }
        public bool IsProtected { get; set; }
        public bool IsElevated { get; set; }
        public string SnapshotPath { get; set; }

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
        public string MatchedRuleName { get; set; }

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
                return string.Format("{0} · {1}x{2} · 类名: {3}",
                    ProcessName, Width, Height, string.IsNullOrEmpty(ClassName) ? "-" : ClassName);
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
