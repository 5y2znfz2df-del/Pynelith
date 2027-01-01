using System;
using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>一次隐私能力（麦克风 / 摄像头 / 捕获）使用状态的读取结果。</summary>
    public sealed class PrivacyUsage
    {
        public static readonly PrivacyUsage Unsupported = new PrivacyUsage(false, false, string.Empty);

        public PrivacyUsage(bool categoryExists, bool inUse, string appName)
        {
            CategoryExists = categoryExists;
            InUse = inUse;
            AppName = appName ?? string.Empty;
        }

        /// <summary>注册表里是否存在该能力的用量分类（不存在说明系统不支持统计）。</summary>
        public bool CategoryExists { get; }

        /// <summary>当前是否有应用正在使用。</summary>
        public bool InUse { get; }

        /// <summary>正在使用的应用显示名（取不到时为空）。</summary>
        public string AppName { get; }
    }

    /// <summary>
    /// Windows「隐私与安全」页同源的用量统计读取：
    /// <c>HKCU\...\CapabilityAccessManager\ConsentStore\&lt;类别&gt;</c> 下每个应用一个子键，
    /// <c>LastUsedTimeStop == 0</c> 表示正在使用。
    /// 只读 HKCU，不需要任何提权。
    /// </summary>
    public static class PrivacyConsentReader
    {
        public const string MicrophoneCategory = "microphone";
        public const string CameraCategory = "webcam";
        public const string ScreenCaptureCategory = "graphicsCaptureProgrammatic";

        private const string ConsentStoreRoot =
            @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

        /// <summary>判断一对开始 / 结束时间戳是否代表「正在使用」。</summary>
        public static bool IsInUse(long lastUsedStart, long lastUsedStop)
        {
            return lastUsedStart > 0 && lastUsedStop <= 0;
        }

        /// <summary>
        /// 把注册表子键名还原成可显示的应用名。
        /// 桌面应用是 <c>C:#Program Files#Foo#foo.exe</c>，商店应用是 AUMID。
        /// </summary>
        public static string DescribeApp(string subKeyName)
        {
            if (string.IsNullOrWhiteSpace(subKeyName))
            {
                return string.Empty;
            }

            if (subKeyName.Contains('#'))
            {
                string path = subKeyName.Replace('#', '\\');
                string name = Path.GetFileNameWithoutExtension(path);
                return string.IsNullOrWhiteSpace(name) ? path : name;
            }

            int bang = subKeyName.IndexOf('!');
            string id = bang > 0 ? subKeyName.Substring(0, bang) : subKeyName;
            int underscore = id.IndexOf('_');
            return underscore > 0 ? id.Substring(0, underscore) : id;
        }

        /// <summary>读取某个能力分类当前是否被占用。</summary>
        public static PrivacyUsage Read(string category)
        {
            using RegistryKey? categoryKey = Registry.CurrentUser.OpenSubKey(ConsentStoreRoot + category);
            if (categoryKey == null)
            {
                return PrivacyUsage.Unsupported;
            }

            PrivacyUsage? nested = Scan(categoryKey, "NonPackaged");
            if (nested != null)
            {
                return nested;
            }

            PrivacyUsage? direct = Scan(categoryKey, null);
            return direct ?? new PrivacyUsage(true, false, string.Empty);
        }

        private static PrivacyUsage? Scan(RegistryKey parent, string? nestedName)
        {
            using RegistryKey key = nestedName == null
                ? parent
                : parent.OpenSubKey(nestedName) ?? parent;

            foreach (string name in key.GetSubKeyNames())
            {
                if (nestedName == null && string.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using RegistryKey? app = key.OpenSubKey(name);
                if (app == null)
                {
                    continue;
                }

                long start = ReadLong(app, "LastUsedTimeStart");
                long stop = ReadLong(app, "LastUsedTimeStop");
                if (!IsInUse(start, stop))
                {
                    continue;
                }

                return new PrivacyUsage(true, true, DescribeApp(name));
            }

            return null;
        }

        private static long ReadLong(RegistryKey key, string name)
        {
            object? raw = key.GetValue(name);
            if (raw == null)
            {
                return -1;
            }

            try
            {
                return Convert.ToInt64(raw);
            }
            catch (Exception)
            {
                return -1;
            }
        }
    }

    /// <summary>
    /// 隐私能力占用监听（麦克风 / 摄像头）：每秒读一次隐私用量注册表，状态变化时回调。
    /// 只报告「有没有应用在用」和占用者名字，不采集任何音频或画面。
    /// </summary>
    public sealed class PrivacyUsageMonitor : IDisposable
    {
        private readonly string _category;
        private readonly string _label;
        private readonly DispatcherTimer _timer;
        private readonly Action<bool, string>? _changed;
        private readonly Action<string>? _log;
        private bool? _lastInUse;
        private string _lastApp = string.Empty;
        private bool _disposed;

        public PrivacyUsageMonitor(
            string category,
            string label,
            Action<bool, string>? changed,
            Action<string>? log = null)
        {
            _category = category;
            _label = label;
            _changed = changed;
            _log = log;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _timer.Tick += (_, _) => Poll();
        }

        /// <summary>系统是否支持该统计。不支持时永远不产生事件。</summary>
        public bool IsSupported { get; private set; } = true;

        public void Start()
        {
            if (_disposed)
            {
                return;
            }

            Poll();
            _timer.Start();
        }

        public void Stop() => _timer.Stop();

        private void Poll()
        {
            PrivacyUsage usage;
            try
            {
                usage = PrivacyConsentReader.Read(_category);
            }
            catch (Exception)
            {
                return;
            }

            if (!usage.CategoryExists)
            {
                if (IsSupported)
                {
                    IsSupported = false;
                    _log?.Invoke($"系统未提供{_label}用量统计，{_label}融球已停用");
                }

                _timer.Stop();
                return;
            }

            if (_lastInUse == usage.InUse && string.Equals(_lastApp, usage.AppName, StringComparison.Ordinal))
            {
                return;
            }

            _lastInUse = usage.InUse;
            _lastApp = usage.AppName;
            _changed?.Invoke(usage.InUse, usage.AppName);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Stop();
        }
    }
}
