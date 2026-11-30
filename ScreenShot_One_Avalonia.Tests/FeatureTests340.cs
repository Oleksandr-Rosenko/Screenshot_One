using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using ScreenShot_One_Avalonia;
using Xunit;

namespace ScreenShot_One_Avalonia.Tests
{
    [Collection("UI")]
    public class FeatureTests340
    {
        [Fact]
        public void SmartRedactor_DetectsSensitivePatterns_AndIgnoresNormalText()
        {
            var words = new List<OcrWordBox>
            {
                new("Hello", new Rect(10, 10, 40, 16)),
                new("v3.3.1", new Rect(60, 10, 45, 16)),
                new("user@example.com", new Rect(120, 10, 110, 16)),

                new("Card:", new Rect(10, 40, 35, 16)),
                new("4149", new Rect(50, 40, 35, 16)),
                new("4991", new Rect(90, 40, 35, 16)),
                new("1234", new Rect(130, 40, 35, 16)),
                new("5678", new Rect(170, 40, 35, 16)),

                new("Пароль:", new Rect(10, 70, 50, 16)),
                new("MySecret!99", new Rect(70, 70, 80, 16)),

                new("ghp_1234567890abcdef123456", new Rect(10, 100, 180, 16)),

                new("+380", new Rect(10, 130, 35, 16)),
                new("67", new Rect(50, 130, 20, 16)),
                new("123", new Rect(75, 130, 25, 16)),
                new("45", new Rect(105, 130, 20, 16)),
                new("67", new Rect(130, 130, 20, 16)),
            };

            var regions = SmartRedactor.FindSensitiveRegions(words, padding: 2);

            // Очікуємо 5 областей: email, 4x4 картка, значення після «Пароль:», GitHub токен, телефон
            Assert.Equal(5, regions.Count);
            // Звичайний текст і номер версії не повинні потрапити під розмиття
            Assert.DoesNotContain(regions, r => r.Intersects(new Rect(10, 10, 40, 16)));
            Assert.DoesNotContain(regions, r => r.Intersects(new Rect(60, 10, 45, 16)));
        }

        [Fact]
        public void AppSettings_DefaultSystemAudioOff_AndClicksOn()
        {
            var s = new AppSettings();
            Assert.False(s.RecordSystemAudio);
            Assert.False(s.RecordMicrophone);
            Assert.True(s.ShowMouseClicks);
        }

        [Fact]
        public void LineTool_SnapTo45_SnapsToHorizontalAndDiagonal()
        {
            var h = LineTool.SnapTo45(new Point(0, 0), new Point(100, 8));
            Assert.True(System.Math.Abs(h.Y) < 0.01);

            var d = LineTool.SnapTo45(new Point(0, 0), new Point(100, 95));
            Assert.True(System.Math.Abs(d.X - d.Y) < 0.01);
        }

        [Fact]
        public void RectangleTool_DrawsAndCommitsShape()
        {
            HeadlessAvalonia.Run(() =>
            {
                var canvas = new Canvas { Width = 300, Height = 300 };
                Control? committed = null;
                var ctx = new ShapeToolContext
                {
                    Canvas = canvas,
                    GetBrush = () => Brushes.Red,
                    GetStrokeWidth = () => 3,
                    CommitShape = c => committed = c,
                    ApplyBlur = _ => { },
                    ApplyPixelate = _ => { },
                    AddSpotlight = _ => { },
                    CreateStamp = () => new Panel()
                };

                var tool = new RectangleTool();
                Assert.True(tool.OnPointerPressed(ctx, new Point(10, 20), KeyModifiers.None));
                Assert.True(tool.IsDrawing);
                tool.OnPointerMoved(ctx, new Point(110, 70), KeyModifiers.None);
                tool.OnPointerReleased(ctx, new Point(110, 70), KeyModifiers.None);

                Assert.False(tool.IsDrawing);
                Assert.NotNull(committed);
                Assert.Equal(100, committed!.Width);
                Assert.Equal(50, committed.Height);
                Assert.Single(canvas.Children);
            });
        }
    }
}
