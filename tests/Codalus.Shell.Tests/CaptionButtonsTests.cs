using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Codalus.Shell.Tests;

/// <summary>
/// The minimize, maximize and close buttons Avalonia draws in the title bar (Windows, and Linux's merged title bar, #619).
/// The headless platform draws no decorations, so the test builds them from the application's theme for them (Dock's)
/// with the shell's styles, and renders their overlay.
/// </summary>
public sealed class CaptionButtonsTests
{
    private static readonly string[] s_buttons = ["PART_MinimizeButton", "PART_MaximizeButton", "PART_CloseButton"];

    /// <summary>Holds the decorations in the window's logical tree, so the application's styles reach them, and draws their overlay.</summary>
    private sealed class DecorationsHost : Control
    {
        public DecorationsHost(WindowDrawnDecorations decorations, Control overlay)
        {
            LogicalChildren.Add(decorations);
            VisualChildren.Add(overlay);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (var child in VisualChildren.OfType<Control>())
            {
                child.Measure(availableSize);
            }

            return availableSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (var child in VisualChildren.OfType<Control>())
            {
                child.Arrange(new Rect(finalSize));
            }

            return finalSize;
        }
    }

    /// <summary>
    /// The close button's X was about 6 px while minimize's line and maximize's square were 10 (the maintainer's
    /// screenshot): Dock's template draws it from DockIconCloseGeometry, which the shell makes the document tab's
    /// smaller X. It spans the same width as the others now.
    /// </summary>
    [AvaloniaFact]
    public void The_close_glyph_is_as_wide_as_minimize_and_maximize()
    {
        Assert.True(Application.Current!.TryFindResource(typeof(WindowDrawnDecorations), null, out var theme));
        var decorations = new WindowDrawnDecorations { Theme = Assert.IsType<ControlTheme>(theme) };
        decorations.ApplyStyling();
        // Internal in Avalonia 12: the window builds the template and turns on the parts the platform offers.
        const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(WindowDrawnDecorations);
        var applyTemplate = type.GetMethod("ApplyTemplate", Internal);
        Assert.NotNull(applyTemplate);
        applyTemplate.Invoke(decorations, null);
        var parts = Assert.IsAssignableFrom<PropertyInfo>(type.GetProperty("EnabledParts", Internal));
        parts.SetValue(decorations, Enum.ToObject(parts.PropertyType, 0xFF));
        var overlay = Assert.IsAssignableFrom<Control>(decorations.Content?.Overlay);

        var background = Color.Parse("#808080");
        var window = new Window { Width = 300, Height = 40, Background = new SolidColorBrush(background), Content = new DecorationsHost(decorations, overlay) };
        window.Show();
        try
        {
            ShellFixture.RenderFrame(window);
            Button Part(string name) => overlay.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
            var buttons = s_buttons.Select(Part).ToList();
            Assert.All(buttons, b => Assert.True(b.IsEffectivelyVisible && b.Bounds.Width > 0, $"{b.Name} isn't shown"));

            using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window)!;
            using var buffer = frame.Lock();
            var scale = frame.PixelSize.Width / window.Bounds.Width;
            int Ink(Button button)
            {
                // The glyph's columns: pixels that differ from the window's gray.
                var origin = button.TranslatePoint(default, window)!.Value;
                var (left, top) = ((int)(origin.X * scale), (int)(origin.Y * scale));
                var (width, height) = ((int)(button.Bounds.Width * scale), (int)(button.Bounds.Height * scale));
                var columns = new List<int>();
                for (var x = Math.Max(left, 0); x < Math.Min(left + width, frame.PixelSize.Width); x++)
                {
                    for (var y = Math.Max(top, 0); y < Math.Min(top + height, frame.PixelSize.Height); y++)
                    {
                        var green = Marshal.ReadByte(buffer.Address, (y * buffer.RowBytes) + (x * 4) + 1);
                        if (Math.Abs(green - background.G) > 48)
                        {
                            columns.Add(x);
                            break;
                        }
                    }
                }

                return columns.Count == 0 ? 0 : columns.Max() - columns.Min() + 1;
            }

            var (minimize, maximize, close) = (Ink(buttons[0]), Ink(buttons[1]), Ink(buttons[2]));
            Assert.True(maximize >= 9 * scale, $"maximize's glyph is {maximize} px");
            Assert.True(Math.Abs(close - maximize) <= scale && Math.Abs(close - minimize) <= scale, $"close's X is {close} px, minimize's line {minimize}, maximize's square {maximize}");
        }
        finally
        {
            window.Close();
        }
    }
}
