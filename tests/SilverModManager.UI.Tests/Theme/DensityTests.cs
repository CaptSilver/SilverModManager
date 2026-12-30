using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAssertions;
using SilverModManager.App.UI.Controls;
using SilverModManager.App.UI.Settings;
using SilverModManager.App.UI.Windows;
using SilverModManager.UI.Tests.Framework;

namespace SilverModManager.UI.Tests.Theme;

// The Couch merge changes the one Application's resources, and showing a window pumps the dispatcher, so a page
// snapshot rendering in parallel would be drawn at Couch sizes.
[Collection(HeadlessUi.Collection)]
public class DensityTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData(UiDensity.Auto, true, UiDensity.Couch)]
    [InlineData(UiDensity.Auto, false, UiDensity.Desktop)]
    [InlineData(UiDensity.Desktop, true, UiDensity.Desktop)]
    [InlineData(UiDensity.Couch, false, UiDensity.Couch)]
    public void ResolveTurnsAutoIntoCouchOnlyInGameMode(UiDensity setting, bool gameMode, UiDensity expected)
    {
        DensityService.Resolve(setting, gameMode).Should().Be(expected);
    }

    // A TextBlock carrying the theme, shown in a window, reads the size the theme setter points at.
    private double HeadingSize()
    {
        var theme = (ControlTheme)Application.Current!.FindResource("Heading2XLSemiTheme")!;
        var text = new TextBlock { Text = "Heading", Theme = theme };
        var window = Track(new Window { Content = text });
        ShowRendered(window);
        return text.FontSize;
    }

    [Fact]
    public async Task ATextBlockCreatedAfterTheCouchMergeGetsTheCouchHeadingSize()
    {
        var (desktop, couch, after) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var desktop = HeadingSize();
            double couch;
            using (DensityService.Apply(Application.Current!, UiDensity.Couch)) couch = HeadingSize();
            return (desktop, couch, HeadingSize());
        });

        desktop.Should().Be(60);
        couch.Should().Be(80);
        after.Should().Be(60, "disposing the merge puts the Desktop sizes back");
    }

    [Fact]
    public async Task DesktopMergesNothing()
    {
        var size = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            using (DensityService.Apply(Application.Current!, UiDensity.Desktop)) return HeadingSize();
        });

        size.Should().Be(60);
    }

    [Fact]
    public async Task BorderToolbarSeparatorResolvesPositiveHeightWithNoBindingErrors()
    {
        var (height, bindingErrors) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var capture = new BindingErrorCapture();
            var previousSink = Logger.Sink;
            Logger.Sink = capture;
            try
            {
                var separator = new Separator();
                var stack = new StackPanel();
                stack.Children.Add(new StandardButton { Text = "One", Size = StandardButton.Sizes.Small });
                stack.Children.Add(separator);
                stack.Children.Add(new StandardButton { Text = "Two", Size = StandardButton.Sizes.Small });

                var border = new Border { Classes = { "Toolbar" }, Child = stack };
                var window = Track(new Window { Width = 600, Height = 200, Content = border });
                ShowRendered(window);
                Render(window);
                return (separator.Bounds.Height, capture.Errors.ToArray());
            }
            finally
            {
                Logger.Sink = previousSink;
            }
        });

        bindingErrors.Should().BeEmpty("Border.Toolbar Separator must not produce Avalonia binding errors");
        height.Should().BeGreaterThan(1, "vertical toolbar separator must stretch past the 1px horizontal default");
    }

    [Fact]
    public async Task StatusbarSeparatorResolvesPositiveHeightWithNoBindingErrors()
    {
        var (height, bindingErrors) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var capture = new BindingErrorCapture();
            var previousSink = Logger.Sink;
            Logger.Sink = capture;
            try
            {
                var separator = new Separator();
                var statusbar = new Statusbar();
                statusbar.Items.Add(new StandardButton { Text = "One", Size = StandardButton.Sizes.Toolbar });
                statusbar.Items.Add(separator);
                statusbar.Items.Add(new StandardButton { Text = "Two", Size = StandardButton.Sizes.Toolbar });

                var window = Track(new Window { Width = 600, Height = 200, Content = statusbar });
                ShowRendered(window);
                Render(window);
                return (separator.Bounds.Height, capture.Errors.ToArray());
            }
            finally
            {
                Logger.Sink = previousSink;
            }
        });

        bindingErrors.Should().BeEmpty("Statusbar Separator must not produce Avalonia binding errors");
        height.Should().BeGreaterThan(1, "vertical statusbar separator must stretch past the 1px horizontal default");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("FileConflictsTreeDataGrid")]
    [InlineData("SortOrderTreeDataGrid")]
    public async Task CouchDensityUpdatesTreeDataGridRowMinHeight(string? gridName)
    {
        var (desktop, couch, after) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var row = new TreeDataGridRow();
            var window = Track(new Window
            {
                Width = 400,
                Height = 200,
                Content = new TreeDataGrid
                {
                    Name = gridName,
                    Template = new Avalonia.Controls.Templates.FuncControlTemplate<TreeDataGrid>((_, _) => row),
                },
            });
            ShowRendered(window);

            var desktopMinHeight = row.MinHeight;
            double couchMinHeight;
            using (DensityService.Apply(Application.Current!, UiDensity.Couch))
            {
                Render(window);
                couchMinHeight = row.MinHeight;
            }

            Render(window);
            return (desktopMinHeight, couchMinHeight, row.MinHeight);
        });

        desktop.Should().Be(44);
        couch.Should().Be(56);
        after.Should().Be(44);
    }

    [Fact]
    public async Task CouchDensityUpdatesFocusRingThickness()
    {
        var (desktop, couch, after) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var button = new Button { Content = "Focus me" };
            var window = Track(new Window { Width = 300, Height = 200, Content = button });
            ShowRendered(window);
            button.Focus(NavigationMethod.Tab);
            Render(window);

            double ReadFocusThickness()
            {
                var adornerLayer = AdornerLayer.GetAdornerLayer(button);
                adornerLayer.Should().NotBeNull();
                var shape = adornerLayer!.GetVisualDescendants().OfType<Shape>().FirstOrDefault();
                shape.Should().NotBeNull("keyboard/gamepad focus should render a focus ring shape");
                return shape!.StrokeThickness;
            }

            var desktopThickness = ReadFocusThickness();
            double couchThickness;
            using (DensityService.Apply(Application.Current!, UiDensity.Couch))
            {
                Render(window);
                couchThickness = ReadFocusThickness();
            }

            Render(window);
            return (desktopThickness, couchThickness, ReadFocusThickness());
        });

        desktop.Should().Be(2);
        couch.Should().Be(3);
        after.Should().Be(2);
    }

    private sealed class BindingErrorCapture : ILogSink
    {
        public List<string> Errors { get; } = [];

        public bool IsEnabled(LogEventLevel level, string area) =>
            area == LogArea.Binding && level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        {
            if (IsEnabled(level, area)) Errors.Add(messageTemplate);
        }

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
                Errors.Add($"{messageTemplate} [{string.Join(", ", propertyValues)}]");
        }
    }
}
