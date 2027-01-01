using System.Collections.Generic;
using Pynelith.Island.Models;
using Pynelith.Island.Services.Blob;
using Xunit;

namespace Pynelith.Tests
{
    /// <summary>通知升级规则：逗号 / 中文标点分隔解析，白名单与关键词匹配。</summary>
    public sealed class NotificationBlobRuleTests
    {
        private static NotificationItem Item(string app, string title, string body = "")
            => new NotificationItem
            {
                AppName = app,
                AppKey = app,
                Title = title,
                Body = body,
            };

        [Fact]
        public void ParseList_SplitsBothAsciiAndChineseSeparators()
        {
            List<string> values = NotificationBlobRule.ParseList(" 微信, QQ；钉钉，飞书 | 企业微信 ;; ");

            Assert.Equal(new[] { "微信", "QQ", "钉钉", "飞书", "企业微信" }, values);
        }

        [Fact]
        public void ParseList_EmptyInput_ReturnsEmpty()
        {
            Assert.Empty(NotificationBlobRule.ParseList(null));
            Assert.Empty(NotificationBlobRule.ParseList("   "));
            Assert.Empty(NotificationBlobRule.ParseList(",,；"));
        }

        [Fact]
        public void ShouldPromote_WithoutRules_AlwaysFalse()
        {
            var rule = new NotificationBlobRule();
            rule.SetApps(new[] { "   " });
            rule.SetKeywords(new[] { "" });

            Assert.False(rule.HasRules);
            Assert.False(rule.ShouldPromote(Item("微信", "消息")));
            Assert.False(rule.ShouldPromote(null));
        }

        [Fact]
        public void ShouldPromote_AppWhitelist_MatchesNameCaseInsensitively()
        {
            var rule = new NotificationBlobRule();
            rule.SetApps(new[] { "wechat" });

            Assert.True(rule.ShouldPromote(Item("WeChat", "任意内容")));
            Assert.False(rule.ShouldPromote(Item("QQ", "任意内容")));
        }

        [Fact]
        public void ShouldPromote_Keyword_MatchesTitleOrBody()
        {
            var rule = new NotificationBlobRule();
            rule.SetKeywords(new[] { "转账", "验证码" });

            Assert.True(rule.ShouldPromote(Item("支付宝", "到账提醒", "你收到一笔转账")));
            Assert.True(rule.ShouldPromote(Item("短信", "验证码 1234")));
            Assert.False(rule.ShouldPromote(Item("微博", "有人点赞了你的动态")));
        }

        [Fact]
        public void SetApps_ReplacesPreviousList()
        {
            var rule = new NotificationBlobRule();
            rule.SetApps(new[] { "微信" });
            rule.SetApps(new[] { "QQ" });

            Assert.Single(rule.Apps);
            Assert.Equal("QQ", rule.Apps[0]);
            Assert.False(rule.ShouldPromote(Item("微信", "消息")));
            Assert.True(rule.ShouldPromote(Item("QQ", "消息")));
        }
    }
}
