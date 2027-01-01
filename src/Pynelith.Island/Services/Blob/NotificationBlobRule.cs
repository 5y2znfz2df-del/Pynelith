using System;
using System.Collections.Generic;
using Pynelith.Island.Models;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>
    /// 通知是否该升级为融球的判定规则。
    ///
    /// Windows 的通知监听 API 不暴露优先级，这里用「应用白名单 + 关键词」代替：
    /// - 两个列表都为空时一律不触发（默认关闭，避免任何通知都弹球）；
    /// - 应用名（或分组键）命中白名单，或标题 / 正文命中关键词，才升级为融球。
    /// </summary>
    public sealed class NotificationBlobRule
    {
        private readonly List<string> _apps = new List<string>();
        private readonly List<string> _keywords = new List<string>();

        /// <summary>应用白名单：比较应用显示名与分组键，忽略大小写。</summary>
        public IReadOnlyList<string> Apps => _apps;

        /// <summary>关键词：比较标题 + 正文，忽略大小写。</summary>
        public IReadOnlyList<string> Keywords => _keywords;

        /// <summary>是否配置了任何规则。为 false 时永远不升级。</summary>
        public bool HasRules => _apps.Count > 0 || _keywords.Count > 0;

        public void SetApps(IEnumerable<string>? apps)
        {
            _apps.Clear();
            AddRange(_apps, apps);
        }

        public void SetKeywords(IEnumerable<string>? keywords)
        {
            _keywords.Clear();
            AddRange(_keywords, keywords);
        }

        /// <summary>解析逗号 / 分号 / 竖线分隔的配置文本。</summary>
        public static List<string> ParseList(string? text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return result;
            }

            string[] parts = text.Split(new[] { ',', '，', ';', '；', '|' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    result.Add(trimmed);
                }
            }

            return result;
        }

        public bool ShouldPromote(NotificationItem? item)
        {
            if (item == null || !HasRules)
            {
                return false;
            }

            foreach (string app in _apps)
            {
                if (Contains(item.AppName, app) || Contains(item.AppKey, app))
                {
                    return true;
                }
            }

            if (_keywords.Count == 0)
            {
                return false;
            }

            string text = item.FullText;
            foreach (string keyword in _keywords)
            {
                if (Contains(text, keyword))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool Contains(string? source, string value)
        {
            return !string.IsNullOrEmpty(source)
                && source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void AddRange(List<string> target, IEnumerable<string>? values)
        {
            if (values == null)
            {
                return;
            }

            foreach (string value in values)
            {
                string trimmed = value?.Trim() ?? string.Empty;
                if (trimmed.Length > 0)
                {
                    target.Add(trimmed);
                }
            }
        }
    }
}
