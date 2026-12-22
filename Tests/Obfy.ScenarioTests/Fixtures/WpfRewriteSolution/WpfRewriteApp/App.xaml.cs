using System.Buffers.Binary;
using System.IO;
using System.Resources;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Baml2006;
using System.Windows.Media;
using System.Windows.Threading;

namespace WpfRewriteApp;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        if (!e.Args.Any(a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase)))
        {
            var normalWindow = new MainWindow();
            MainWindow = normalWindow;
            normalWindow.Show();
            return;
        }

        try
        {
            var bamlNodes = WalkCompiledBamlStreams();
            if (bamlNodes <= 0)
                throw new InvalidOperationException("No BAML nodes were read.");

            var window = new MainWindow();
            window.ApplyTemplate();
            window.Measure(new Size(400, 300));
            window.Arrange(new Rect(0, 0, 400, 300));
            window.UpdateLayout();
            FlushDispatcher();

            var conv = window.FindResource("TitleConv");
            if (conv is not IValueConverter)
                throw new InvalidOperationException("TitleConv resource was not an IValueConverter.");

            var badgeStyle = (Style)window.FindResource("BadgeStyle");
            if (badgeStyle.TargetType != window.StatusBadgeControl.GetType())
                throw new InvalidOperationException($"BadgeStyle.TargetType mismatch: {badgeStyle.TargetType?.FullName}");

            AssertEqual("StyledBadgeControl.BadgeText", window.StyledBadgeControl.BadgeText, "StyledDefault");
            var brush = (SolidColorBrush)window.StyledBadgeControl.Foreground;
            AssertEqual("StyledBadgeControl.Foreground", brush.Color.ToString(), Colors.Teal.ToString());
            AssertEqual("HintHelper.TagHint", WpfRewriteLib.Controls.HintHelper.GetTagHint(window.StatusBadgeControl), "HINT-OK");
            AssertEqual("Initial TitleBlock", window.TitleBlock.Text, "FMT:InitialTitle");
            AssertEqual("Initial CountBlock", window.CountBlock.Text, "0");
            AssertEqual("Initial SummaryBlock", window.SummaryBlock.Text, "Count=0");
            AssertEqual("Initial BannerBlock", window.BannerBlock.Text, "BANNER-42");
            AssertEqual("Initial StaticFieldBlock", window.StaticFieldBlock.Text, "FIELD-99");
            AssertEqual("Initial WindowTitleBlock", window.WindowTitleBlock.Text, "WpfRewrite");
            AssertEqual("Initial MirroredBadge", window.MirroredBadge.Text, "Initial");

            var vm = (MainViewModel)window.DataContext;
            var dataTemplate = (DataTemplate)window.FindResource(new DataTemplateKey(typeof(MainViewModel)));
            var templateRoot = (FrameworkElement)dataTemplate.LoadContent();
            templateRoot.DataContext = vm;
            templateRoot.Measure(new Size(200, 50));
            templateRoot.Arrange(new Rect(0, 0, 200, 50));
            templateRoot.UpdateLayout();
            var templateText = templateRoot as TextBlock ?? FindDescendantTextBlock(templateRoot);
            if (templateText is null)
                throw new InvalidOperationException("DataTemplate did not materialize a TextBlock.");
            AssertEqual("Initial TemplateText", templateText.Text, "InitialTitle");

            var untypedTemplate = (DataTemplate)window.FindResource("UntypedOrderTemplate");
            var orderRoot = (FrameworkElement)untypedTemplate.LoadContent();
            orderRoot.DataContext = new OrderItem();
            orderRoot.Measure(new Size(200, 50));
            orderRoot.Arrange(new Rect(0, 0, 200, 50));
            orderRoot.UpdateLayout();
            var orderText = orderRoot as TextBlock ?? FindDescendantTextBlock(orderRoot);
            if (orderText is null)
                throw new InvalidOperationException("UntypedOrderTemplate did not materialize a TextBlock.");
            AssertEqual("UntypedOrderTemplate ItemTitle", orderText.Text, "ORDER-7");

            if (window.FindName("StatusBadgeControl") is null)
                throw new InvalidOperationException("FindName(StatusBadgeControl) returned null.");

            vm.Title = "UpdatedTitle";
            FlushDispatcher();
            AssertEqual("Updated TitleBlock", window.TitleBlock.Text, "FMT:UpdatedTitle");
            AssertEqual("Updated TemplateText", templateText.Text, "UpdatedTitle");
            AssertEqual("WindowTitleBlock After Vm Change", window.WindowTitleBlock.Text, "WpfRewrite");

            vm.IncrementCommand.Execute(null);
            FlushDispatcher();
            AssertEqual("Updated CountBlock", window.CountBlock.Text, "1");
            AssertEqual("Updated SummaryBlock", window.SummaryBlock.Text, "Count=1");

            window.IncButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            FlushDispatcher();
            AssertEqual("ClickHandlerCount", window.ClickCount.ToString(), "1");

            if (window.IncButton.Command is null)
                throw new InvalidOperationException("IncButton.Command binding resolved to null.");
            window.IncButton.Command.Execute(null);
            FlushDispatcher();
            AssertEqual("CommandAfterClick CountBlock", window.CountBlock.Text, "2");
            AssertEqual("CommandAfterClick SummaryBlock", window.SummaryBlock.Text, "Count=2");

            vm.Reset();
            FlushDispatcher();
            AssertEqual("AfterReset TitleBlock", window.TitleBlock.Text, "FMT:ResetTitle");
            AssertEqual("AfterReset TemplateText", templateText.Text, "ResetTitle");

            var routedFired = false;
            window.StatusBadgeControl.BadgeClicked += (_, _) => routedFired = true;
            window.StatusBadgeControl.RaiseBadgeClicked();
            if (!routedFired)
                throw new InvalidOperationException("StatusBadge.BadgeClicked did not fire.");

            window.StatusBadgeControl.BadgeText = "UpdatedBadge";
            FlushDispatcher();
            AssertEqual("Updated MirroredBadge", window.MirroredBadge.Text, "UpdatedBadge");

            Console.WriteLine($"BAML_NODES:{bamlNodes}");
            Console.WriteLine("WPF_REWRITE_SMOKE_OK");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            Shutdown(2);
        }
    }

    private static int WalkCompiledBamlStreams()
    {
        var asm = typeof(App).Assembly;
        var totalNodes = 0;
        var bamlStreams = 0;

        foreach (var resName in asm.GetManifestResourceNames())
        {
            if (!resName.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
                continue;

            using var stream = asm.GetManifestResourceStream(resName)
                ?? throw new InvalidOperationException($"Missing resource stream: {resName}");
            using var reader = new ResourceReader(stream);
            var enumerator = reader.GetEnumerator();
            while (enumerator.MoveNext())
            {
                if (enumerator.Key is not string entryName ||
                    !entryName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                reader.GetResourceData(entryName, out var resType, out var data);
                if (!string.Equals(resType, "ResourceTypeCode.Stream", StringComparison.Ordinal) || data.Length < 4)
                    throw new InvalidOperationException($"Unexpected resource data for {entryName}: {resType}");

                var len = BinaryPrimitives.ReadInt32LittleEndian(data);
                using var bamlStream = new MemoryStream(data, 4, len, writable: false);
                var settings = new System.Xaml.XamlReaderSettings { LocalAssembly = asm };
                using var bamlReader = new Baml2006Reader(bamlStream, settings);
                while (bamlReader.Read())
                    totalNodes++;
                bamlStreams++;
            }
        }

        if (bamlStreams == 0)
            throw new InvalidOperationException("No .baml streams found in *.g.resources.");

        return totalNodes;
    }

    private static TextBlock? FindDescendantTextBlock(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb)
                return tb;
            var nested = FindDescendantTextBlock(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static void AssertEqual(string label, string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"{label}: expected '{expected}' but got '{actual}'.");
    }
}
