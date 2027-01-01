using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Pynelith.Island.Views;
using Xunit;

namespace Pynelith.Tests;

public class GlassTabBarRenderProbe
{
    [Fact]
    public void RendersBarToPng()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                string[] keys = { "general", "appearance", "display", "size", "notify", "blob", "music", "plugins", "siri" };
                var bar = new GlassTabBar();
                foreach (string key in keys)
                {
                    bar.AddTab(GlassTabIcons.Create(key, key));
                }

                bar.SetSelected("general", false);
                bar.Measure(new Size(700, 120));
                bar.Arrange(new Rect(0, 0, 700, 86));
                bar.UpdateLayout();

                // 深色背景模拟设置窗口
                var host = new System.Windows.Controls.Grid { Background = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x18)), Width = 720, Height = 110 };
                host.Children.Add(bar);

                var bmp = new RenderTargetBitmap(720, 110, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(host);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                string path = Path.Combine(Path.GetTempPath(), "pynelith-tabbar-probe.png");
                using (var fs = File.Create(path))
                {
                    encoder.Save(fs);
                }

                Assert.True(new FileInfo(path).Length > 2000);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(error);
    }
}
