using System.Windows;
using System.Windows.Media;
using Pynelith.Island.Views;
using Xunit;

namespace Pynelith.Tests;

/// <summary>底部玻璃标签栏的图标几何必须都能被 WPF 解析（解析失败会在打开设置窗口时抛异常）。</summary>
public class GlassTabBarTests
{
    private static readonly string[] Keys =
    {
        "general", "appearance", "display", "size", "notify", "blob", "music", "plugins", "siri",
    };

    [Fact]
    public void EveryIcon_ParsesIntoGeometry()
    {
        foreach (string key in Keys)
        {
            GlassTabBar.Tab tab = GlassTabIcons.Create(key, key);
            Assert.False(string.IsNullOrWhiteSpace(tab.StrokePath), $"{key} 缺少描边路径");
            Geometry stroke = Geometry.Parse(tab.StrokePath);
            Assert.False(stroke.Bounds.IsEmpty, $"{key} 描边几何为空");
            if (!string.IsNullOrEmpty(tab.FillPath))
            {
                Geometry fill = Geometry.Parse(tab.FillPath);
                Assert.False(fill.Bounds.IsEmpty, $"{key} 填充几何为空");
            }
        }
    }

    [Fact]
    public void Icons_StayInsideThe28Box()
    {
        foreach (string key in Keys)
        {
            GlassTabBar.Tab tab = GlassTabIcons.Create(key, key);
            Rect bounds = Geometry.Parse(tab.StrokePath).Bounds;
            Assert.InRange(bounds.Width, 6, 28.5);
            Assert.InRange(bounds.Height, 6, 28.5);
            Assert.InRange(bounds.Right, 0, 28.5);
            Assert.InRange(bounds.Bottom, 0, 28.5);
        }
    }

    [Fact]
    public void UnknownKey_ReturnsEmptyIconWithoutThrowing()
    {
        GlassTabBar.Tab tab = GlassTabIcons.Create("nope", "未知");
        Assert.Equal("nope", tab.Key);
        Assert.Equal("未知", tab.Title);
        Assert.Equal(string.Empty, tab.StrokePath);
    }
}
