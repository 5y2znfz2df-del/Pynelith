using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Pynelith.Island.Configuration
{
    /// <summary>
    /// config.json 的读写。文件固定位于 <c>%AppData%\Pynelith\config.json</c>。
    /// 读取失败（首启动 / 文件损坏 / 无权限）时回退到默认配置，绝不让 UI 起不来。
    /// </summary>
    public static class ConfigStore
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            // 让中文应用名在文件里保持可读，而不是 \uXXXX
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>配置目录：%AppData%\Pynelith。</summary>
        public static string Directory
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pynelith");

        /// <summary>配置文件完整路径。</summary>
        public static string FilePath => Path.Combine(Directory, "config.json");

        /// <summary>读取配置；任何异常都返回默认配置。</summary>
        public static IslandConfig Load()
        {
            try
            {
                string path = FilePath;
                if (!File.Exists(path))
                {
                    var fresh = new IslandConfig();
                    ApplyScreenDefaults(fresh);
                    return fresh;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                var config = JsonSerializer.Deserialize<IslandConfig>(json, Options) ?? new IslandConfig();
                Migrate(config);
                return config;
            }
            catch (Exception)
            {
                return new IslandConfig();
            }
        }

        /// <summary>
        /// 旧版默认值迁移到新规范：高 26→36、宽 200→180、圆角 26→24。
        /// 只在这些值仍是旧默认时才改，用户自己调过的数值保持不动。
        /// </summary>
        private static void Migrate(IslandConfig config)
        {
            if (Math.Abs(config.CollapsedHeight - 26) < 0.01)
            {
                config.CollapsedHeight = 36;
            }

            if (Math.Abs(config.ExpandedWidth - 200) < 0.01)
            {
                config.ExpandedWidth = 180;
            }

            if (Math.Abs(config.CornerRadius - 26) < 0.01)
            {
                config.CornerRadius = 24;
            }

            // 融球直径基准从「胶囊高度的 55%」改成「与胶囊等高」：旧默认值直接升级，
            // 用户自己调过比例的保持不动。
            if (Math.Abs(config.BlobDiameterRatio - 0.55) < 0.001)
            {
                config.BlobDiameterRatio = 1.0;
            }

            // 融球来源一次性精简：旧版把八种来源全开，实际只有系统隐私占用有意义。
            // 迁移只做一次，之后用户在设置里的选择不会被再覆盖。
            if (!config.BlobProfileTrimmed)
            {
                config.BlobPerformance = false;
                config.BlobNotification = false;
                config.BlobSiri = false;
                config.BlobPlugin = false;
                config.BlobProfileTrimmed = true;
            }

            // 老配置里插件市场地址是空的：补上官方市场，升级后开箱即用
            if (string.IsNullOrWhiteSpace(config.PluginCatalogUrl))
            {
                config.PluginCatalogUrl = IslandConfig.DefaultPluginCatalogUrl;
            }
        }

        /// <summary>
        /// 基准高度 = 主屏高度 × 0.033（1080p ≈ 36，1440p ≈ 48）。
        /// 只用于首启动默认值，之后由设置里的滑块接管。
        /// </summary>
        private static void ApplyScreenDefaults(IslandConfig config)
        {
            int screenHeight = GetSystemMetrics(1 /* SM_CYSCREEN */);
            if (screenHeight > 0)
            {
                config.CollapsedHeight = Math.Clamp(Math.Round(screenHeight * 0.033), 32, 52);
            }
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        /// <summary>导出配置到指定文件（JSON，与 config.json 同格式，便于备份 / 跨机迁移）。</summary>
        public static void Export(IslandConfig config, string path)
        {
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("导出路径为空", nameof(path));
            }

            string? folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
            {
                System.IO.Directory.CreateDirectory(folder);
            }

            File.WriteAllText(path, JsonSerializer.Serialize(config, Options), Encoding.UTF8);
        }

        /// <summary>
        /// 从导出文件读回配置；文件不存在 / 损坏 / 格式不对时返回 null，
        /// 由调用方提示用户，绝不覆盖现有配置。
        /// </summary>
        public static IslandConfig? Import(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return null;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                IslandConfig? config = JsonSerializer.Deserialize<IslandConfig>(json, Options);
                if (config == null)
                {
                    return null;
                }

                Migrate(config);
                return config;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>写入配置（先写临时文件再替换，避免半截文件）。</summary>
        public static void Save(IslandConfig config)
        {
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            string directory = Directory;
            System.IO.Directory.CreateDirectory(directory);

            string json = JsonSerializer.Serialize(config, Options);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, json, Encoding.UTF8);
            File.Move(temp, FilePath, true);
        }
    }
}
