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
using Codalus.Shell.Theming;

namespace Codalus.Shell.Tests;

/// <summary>
/// The minimize, maximize and close buttons Avalonia draws in the title bar (Windows, and Linux's merged title bar, #619).
/// The headless platform draws no decorations, so the tests add them to the main window as the windowing platform
/// does, with the application's theme for them (Dock's), and render them over the title row.
/// </summary>
public sealed class CaptionButtonsTests
{
    private static readonly string[] s_buttons = ["PART_MinimizeButton", "PART_MaximizeButton", "PART_CloseButton"];

    /// <summary>
    /// Adds the drawn decorations to the window's host as a platform with drawn decorations does (internal in Avalonia
    /// 12: <c>TopLevelHost.UpdateDrawnDecorations</c>), with every part on, and returns the minimize, maximize and close
    /// buttons in the overlay over the window.
    /// </summary>
    private static List<Button> Decorate(Window window)
    {
        var host = Assert.IsAssignableFrom<Control>(window.GetVisualParent());
        var update = host.GetType().GetMethod("UpdateDrawnDecorations", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(update);
        var parts = Nullable.GetUnderlyingType(update.GetParameters()[0].ParameterType);
        Assert.NotNull(parts);
        Assert.True(Application.Current!.TryFindResource(typeof(WindowDrawnDecorations), null, out var theme));
        update.Invoke(host, [Enum.ToObject(parts, 0xFF), WindowState.Normal, Assert.IsType<ControlTheme>(theme)]);
        ShellFixture.RenderFrame(window);

        // Over the window, not in it (Dock's tool windows have a PART_CloseButton too).
        var overlay = host.GetVisualChildren().Where(c => c != window).SelectMany(c => c.GetVisualDescendants()).OfType<Button>().ToList();
        var buttons = s_buttons.Select(name => overlay.Single(b => b.Name == name)).ToList();
        Assert.All(buttons, b => Assert.True(b.IsEffectivelyVisible && b.Bounds.Width > 0, $"{b.Name} isn't shown"));
        return buttons;
    }

    /// <summary>
    /// The close button's X was about 6 px while minimize's line and maximize's square were 10 (the maintainer's
    /// screenshot): Dock's template draws it from DockIconCloseGeometry, which the shell makes the document tab's
    /// smaller X. It spans the same width as the others now.
    /// </summary>
    [AvaloniaFact]
    public async Task The_close_glyph_is_as_wide_as_minimize_and_maximize()
    {
        await using var f = ShellFixture.Create();
        var window = f.Window;
        var buttons = Decorate(window);

        using var frame = HeadlessWindowExtensions.CaptureRenderedFrame(window)!;
        using var buffer = frame.Lock();
        var scale = frame.PixelSize.Width / window.Bounds.Width;
        byte Green(int x, int y) => Marshal.ReadByte(buffer.Address, (y * buffer.RowBytes) + (x * 4) + 1);
        int Ink(Button button)
        {
            // The glyph's columns: pixels that differ from the button's top left corner, the title bar.
            var origin = button.TranslatePoint(default, window)!.Value;
            var (left, top) = ((int)Math.Ceiling(origin.X * scale), (int)Math.Ceiling(origin.Y * scale));
            var (right, bottom) = (Math.Min(left + (int)(button.Bounds.Width * scale), frame.PixelSize.Width), Math.Min(top + (int)(button.Bounds.Height * scale), frame.PixelSize.Height));
            var background = Green(left, top);
            var columns = new List<int>();
            for (var x = left; x < right; x++)
            {
                for (var y = top; y < bottom; y++)
                {
                    if (Math.Abs(Green(x, y) - background) > 48)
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

    /// <summary>
    /// The glyphs are in the title bar's text color in every theme: they were Dock's black or white by the theme's mode,
    /// black on Harbor Light's navy title bar.
    /// </summary>
    [AvaloniaFact]
    public async Task The_glyphs_take_the_title_bar_s_text_color_in_every_theme()
    {
        await using var f = ShellFixture.Create();
        var window = f.Window;
        var buttons = Decorate(window);
        var variants = typeof(ThemeService).GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.FieldType == typeof(ThemeVariant)).Select(field => (ThemeVariant)field.GetValue(null)!).Prepend(ThemeVariant.Dark).Prepend(ThemeVariant.Light).ToList();
        Assert.Contains(ThemeService.HarborLight, variants);
        var before = Application.Current!.RequestedThemeVariant;
        try
        {
            foreach (var variant in variants)
            {
                Application.Current!.RequestedThemeVariant = variant;
                ShellFixture.RenderFrame(window);
                Assert.True(Application.Current.TryFindResource("Shell.TitleBar.Foreground", variant, out var foreground));
                var expected = Assert.IsAssignableFrom<ISolidColorBrush>(foreground).Color;
                foreach (var button in buttons)
                {
                    var glyph = button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single();
                    Assert.True(glyph.Fill is ISolidColorBrush { Color: var color } && color == expected, $"{variant}: {button.Name}'s glyph is {glyph.Fill}, the title bar's text {expected}");
                }
            }
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = before;
        }
    }
}
