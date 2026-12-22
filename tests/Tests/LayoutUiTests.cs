using System.Reflection;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Core.Fishing;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestFishingRunSwitches()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"fishing-run-switches-{Guid.NewGuid():N}");
        var app = new App();
        app.InitializeComponent();
        var store = new PortableStore(root);
        using var session = new WorkingSession(store);
        var viewModel = new WorkbenchViewModel(session);
        var window = new MainWindow { DataContext = viewModel, Width = 730, Height = 505 };
        app.MainWindow = window;
        try
        {
            viewModel.SelectedModule = viewModel.Fishing;
            window.Show();
            window.UpdateLayout();
            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            var switches = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "CommonFishingSwitches")
                ?? throw new InvalidOperationException("The fishing switches were not rendered.");
            var toggles = switches.Children.OfType<ToggleSwitch>().ToArray();
            Check(toggles.Length == 4 &&
                toggles.Select(toggle => toggle.Content).SequenceEqual(
                    new[] { "体力", "识别统计", "月/季卡跳过", "足迹领取" }),
                "Run detail exposes the four fishing switches with the updated card label");
            foreach (var width in new[] { 730d, 1060d })
            {
                window.Width = width;
                window.UpdateLayout();
                var positions = toggles.Select(toggle => toggle.TranslatePoint(new Point(), switches)).ToArray();
                Check(positions[0].X < positions[1].X && positions[2].X < positions[3].X &&
                    Math.Abs(positions[0].Y - positions[1].Y) <= 1 &&
                    Math.Abs(positions[2].Y - positions[3].Y) <= 1 &&
                    positions[0].Y < positions[2].Y,
                    $"the four switches use two aligned rows and columns at window width {width}");
                var switchOrigin = switches.TranslatePoint(new Point(), pageScroll);
                Check(switchOrigin.X >= 0 &&
                    switchOrigin.X + switches.ActualWidth <= pageScroll.ViewportWidth + 1,
                    $"the switch grid fits the viewport at width {width} " +
                    $"(left={switchOrigin.X}, width={switches.ActualWidth}, viewport={pageScroll.ViewportWidth})");
                foreach (var toggle in toggles)
                {
                    var label = FindVisual<TextBlock>(toggle, text => text.Text == toggle.Content?.ToString())
                        ?? throw new InvalidOperationException("A switch label was not rendered.");
                    var labelOrigin = label.TranslatePoint(new Point(), toggle);
                    Check(labelOrigin.X + label.ActualWidth <= toggle.ActualWidth + 1,
                        $"the {toggle.Content} label fits its switch at window width {width}");
                }
            }

            var footprint = toggles.Single(toggle => Equals(toggle.Content, "足迹领取"));
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            window.UpdateLayout();
            Check(session.FishingOptions.FootprintClaimEnabled &&
                viewModel.Fishing.FootprintClaimEnabled,
                "the Run detail footprint switch writes through to fishing settings");
            session.SaveFishingTemplate("运行页足迹开关测试", false);
            Check(viewModel.Fishing.FishingEnabledSteps.Contains("足迹领取"),
                "the selected template summary includes the saved footprint setting");
            session.SetFishingOptions(session.FishingOptions with { FootprintClaimEnabled = false });
            window.UpdateLayout();
            Check(footprint.IsChecked == false,
                "external fishing settings refresh the Run detail footprint switch");
            footprint.SetCurrentValue(ToggleButton.IsCheckedProperty, true);

            viewModel.Navigate.Execute("Fishing");
            window.UpdateLayout();
            var tabs = FindVisual<TabControl>(window, control =>
                control.Items.OfType<TabItem>().Any(item => Equals(item.Header, "足迹领取")))
                ?? throw new InvalidOperationException("The fishing tabs were not rendered.");
            tabs.SetCurrentValue(Selector.SelectedItemProperty,
                tabs.Items.OfType<TabItem>().Single(item => Equals(item.Header, "足迹领取")));
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(tabs, toggle => toggle.IsVisible) is null,
                "the Footprint Claim tab has no duplicate enable switch");
            var hour = FindVisual<IntegerBox>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "FootprintClaimHour")
                ?? throw new InvalidOperationException("The footprint hour field was not rendered.");
            var minute = FindVisual<IntegerBox>(tabs,
                control => AutomationProperties.GetAutomationId(control) == "FootprintClaimMinute")
                ?? throw new InvalidOperationException("The footprint minute field was not rendered.");
            hour.SetCurrentValue(IntegerBox.ValueProperty, 5);
            minute.SetCurrentValue(IntegerBox.ValueProperty, 58);
            Check(session.FishingOptions.FootprintClaimTime == new TimeOnly(5, 58),
                "the Footprint Claim tab still configures the daily claim time");
            using var restored = new WorkingSession(store);
            Check(restored.FishingOptions.FootprintClaimEnabled &&
                restored.FishingOptions.FootprintClaimTime == new TimeOnly(5, 58),
                "the relocated footprint switch and time persist across sessions");
        }
        finally
        {
            window.Close();
            app.Shutdown();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("PASS fishing Run detail switch layout, bindings and footprint time persistence");
    }

    private static void TestLayoutUi()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"layout-ui-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var app = new App();
            app.InitializeComponent();
            Check(((DataTemplate)app.FindResource("ChildRecognitionPage")).LoadContent() is not null &&
                ((DataTemplate)app.FindResource("RecognitionStatisticsBlock")).LoadContent() is not null,
                "the twin recognition page and shared statistics block templates instantiate");
            var store = new PortableStore(Path.Combine(root, "working"));
            using var session = new WorkingSession(store);
            var viewModel = new WorkbenchViewModel(session);
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 730,
                Height = 505
            };
            app.MainWindow = window;
            window.Show();
            window.UpdateLayout();

            var surface = window.Template.FindName("Surface", window) as RoundedClipBorder;
            Check(surface?.Clip is RectangleGeometry clip &&
                clip.RadiusX > 0 &&
                Math.Abs(clip.Rect.Width - surface.ActualWidth) <= 1 &&
                Math.Abs(clip.Rect.Height - surface.ActualHeight) <= 1,
                "main window clips its content to the rounded surface");
            Check(window.CaptionActions is null &&
                window.Template.FindName("MaximizeButton", window) is Button { Visibility: Visibility.Collapsed, ActualWidth: 0 } &&
                window.Template.FindName("MinimizeButton", window) is Button { IsVisible: true },
                "the main title bar has no GitHub or maximize slot and still shows minimize");

            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            Check(Math.Abs(window.ActualWidth - window.MinWidth) <= 1,
                "layout verification uses the minimum main-window width");

            void CheckHorizontalFit(string page)
            {
                viewModel.Navigate.Execute(page);
                window.UpdateLayout();
                var pageContent = FindVisual<ContentControl>(window,
                    control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                    ?? throw new InvalidOperationException("Main page content was not rendered.");
                var overflow = Descendants(pageContent)
                    .OfType<FrameworkElement>()
                    .Where(element => element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0)
                    .Where(element => element is TextBlock or ButtonBase or TextBox or ComboBox)
                    .Select(element => (Element: element, Bounds: element.TranslatePoint(new Point(), pageScroll)))
                    .Where(item => item.Bounds.X < -1 || item.Bounds.X + item.Element.ActualWidth > pageScroll.ViewportWidth + 1)
                    .ToArray();
                Check(overflow.Length == 0,
                    $"{page} keeps visible labels and controls inside the viewport" +
                    (overflow.Length == 0 ? "" : $": {string.Join(", ", overflow.Select(item => item.Element.GetType().Name))}"));
            }

            var titlePositions = new List<Point>();
            var titleRowHeight = (double)app.FindResource("ControlHeight");
            foreach (var (page, title) in new[]
            {
                ("Run", "运行"),
                ("Debug", "日志"),
                ("Fishing", "钓鱼"),
                ("Recognition", "获取统计"),
                ("Wood", "砍树"),
                ("Settings", "设置")
            })
            {
                viewModel.Navigate.Execute(page);
                window.UpdateLayout();
                var pageContent = FindVisual<ContentControl>(window,
                    control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                    ?? throw new InvalidOperationException($"{page} page content was not rendered.");
                var titleBlock = FindVisual<TextBlock>(pageContent,
                    text => text.Text == title && text.Style == app.FindResource("PageTitle"))
                    ?? throw new InvalidOperationException($"The {page} page title was not rendered.");
                var titleRow = page == "Run"
                    ? VisualTreeHelper.GetParent(titleBlock) as FrameworkElement
                    : titleBlock;
                Check(titleRow is not null &&
                    Math.Abs(titleRow.ActualHeight - titleRowHeight) <= 1 &&
                    Math.Abs(titleRow.Margin.Bottom - 16) <= 0.1,
                    $"{page} uses the shared title row height and bottom spacing");
                titlePositions.Add(titleBlock.TranslatePoint(new Point(), pageScroll));
            }
            var firstTitlePosition = titlePositions[0];
            Check(titlePositions.All(position =>
                    Math.Abs(position.X - firstTitlePosition.X) <= 1 &&
                    Math.Abs(position.Y - firstTitlePosition.Y) <= 1),
                "all main page titles share the same viewport position");

            CheckHorizontalFit("Wood");
            CheckHorizontalFit("Recognition");
            var recognitionContent = FindVisual<ContentControl>(window,
                control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)!;
            var statistics = FindVisual<ContentControl>(recognitionContent, control =>
                control.Content is IReadOnlyList<RecognitionDetailGroup>)
                ?? throw new InvalidOperationException("The recognition statistics content was not bound.");
            var detailExpander = FindVisual<Expander>(recognitionContent, expander =>
                AutomationProperties.GetAutomationId(expander) == "RecognitionDetails")
                ?? throw new InvalidOperationException("The recognition details expander was not rendered.");
            var runRuntimeValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRunRuntimeValue");
            var runCountValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRunCountValue");
            var runtimeValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRuntimeValue");
            var totalValue = FindVisual<TextBlock>(recognitionContent, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionTotalCountValue");
            Check(runRuntimeValue is { FontSize: >= 20 } && runRuntimeValue.FontWeight.ToOpenTypeWeight() >= 600 &&
                runCountValue is { FontSize: >= 20 } && runCountValue.FontWeight.ToOpenTypeWeight() >= 600 &&
                runtimeValue is { FontSize: >= 16 } && totalValue is { FontSize: >= 16 } &&
                FindVisual<ContentControl>(recognitionContent, control => ReferenceEquals(control.Content, viewModel.OcrRegion)) is not null &&
                FindVisual<Button>(recognitionContent, button => button.Command == viewModel.EditCatalog) is not null &&
                detailExpander.IsExpanded &&
                FindVisual<TextBlock>(recognitionContent, text =>
                    text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path?.Path
                        is nameof(ModuleRow.Status) or nameof(ModuleRow.Phase)) is null &&
                ReferenceEquals(statistics.Content, viewModel.RecognitionDetailGroups),
                "statistics keeps the recognition area, emphasizes this-run metrics, and omits page status text");

            CheckHorizontalFit("DesktopTwin");
            var twinNavigation = FindVisual<Button>(window, button => Equals(button.CommandParameter, "DesktopTwin"))
                ?? throw new InvalidOperationException("The desktop twin navigation button was not rendered.");
            var navigationItems = ((StackPanel)twinNavigation.Parent).Children;
            var twinNavigationIndex = navigationItems.IndexOf(twinNavigation);
            Check(twinNavigationIndex >= 2 &&
                navigationItems[twinNavigationIndex - 2] is TextBlock { Text: "工具" } &&
                navigationItems[twinNavigationIndex - 1] is Button { CommandParameter: "FlowerHybridization" } &&
                Selector.GetIsSelected(twinNavigation),
                "the selected desktop twin entry appears in Tools after flower hybridization");
            var twinHelpButton = FindVisual<Button>(window,
                button => AutomationProperties.GetName(button) == "桌面分身使用说明");
            Check(twinHelpButton is { IsVisible: true, Width: 24, Height: 24 } &&
                ReferenceEquals(twinHelpButton.Command, viewModel.OpenDesktopTwinHelp),
                "the desktop twin title exposes the help command");
            var twinHelp = new DesktopTwinHelpDialog { Owner = window };
            try
            {
                twinHelp.Show();
                twinHelp.UpdateLayout();
                var helpContent = (StackPanel)((ScrollViewer)twinHelp.Content).Content;
                Check(twinHelp.Title == "桌面分身使用说明" &&
                    helpContent.Children[^1] is TextBlock acknowledgment &&
                    acknowledgment.Text.Contains("BetterGI"),
                    "the desktop twin help dialog ends with the BetterGI acknowledgment");
            }
            finally
            {
                twinHelp.Close();
            }

            CheckHorizontalFit("Settings");
            var settingsContent = FindVisual<ContentControl>(window,
                control => ReferenceEquals(control.Content, viewModel) && control.IsVisible)!;
            var path = FindVisual<TextBlock>(settingsContent, text => text.Text == viewModel.DataDirectory);
            Check(path is { TextWrapping: TextWrapping.Wrap } &&
                FindVisual<Button>(settingsContent, button => Equals(button.Content, "导入旧版数据")) is null &&
                FindVisual<ToggleSwitch>(settingsContent, control => Equals(control.Content, "管理员启动")) is not null &&
                FindVisual<Button>(settingsContent, button => AutomationProperties.GetAutomationId(button) == "OpenControls") is null &&
                FindVisual<TextBlock>(settingsContent, text => text.Text == "控件展示") is null,
                "settings keeps data and startup controls without import or the controls showcase");
            var settingsGrid = FindVisual<Grid>(settingsContent,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsContent");
            Check(settingsGrid is { MaxWidth: 760 } && settingsGrid.ActualWidth <= settingsGrid.MaxWidth,
                "settings content is limited to a readable width");
            var aboutRow = FindVisual<Grid>(settingsContent,
                grid => AutomationProperties.GetAutomationId(grid) == "SettingsAbout")
                ?? throw new InvalidOperationException("The settings About row was not rendered.");
            var aboutTitle = FindVisual<TextBlock>(aboutRow, text => text.Text == "关于");
            var aboutContent = FindVisual<StackPanel>(aboutRow, panel => Grid.GetColumn(panel) == 1);
            var githubRepository = FindVisual<Button>(aboutRow,
                button => AutomationProperties.GetAutomationId(button) == "GitHubRepositoryButton");
            Check(githubRepository is null,
                "the GitHub repository button is removed for personal-use builds");
            Check(aboutRow is { ColumnDefinitions.Count: 2 } &&
                aboutRow.ColumnDefinitions[0].Width.Value == 100 &&
                aboutTitle is not null && Grid.GetColumn(aboutTitle) == 0 &&
                aboutContent is not null &&
                FindVisual<TextBlock>(settingsContent,
                    text => text.Text is "01" or "02" or "03") is null,
                "settings About uses the same unnumbered section row layout");
            var licenseButton = FindVisual<Button>(settingsContent, button => Equals(button.Content, "查看许可证"));
            var projectNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.Contains("GPL-3.0-only"));
            var licensePathNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.Contains("LICENSE.txt"));
            var fanNotice = FindVisual<TextBlock>(settingsContent, text => text.Text.StartsWith("独立非官方粉丝项目"));
            Check(licenseButton is null && licensePathNotice is not null &&
                projectNotice is not null && projectNotice.Text.Contains("自用") && fanNotice is not null,
                "settings shows the personal-use project license and packaged license path without a button");

            viewModel.Navigate.Execute("Debug");
            window.UpdateLayout();
            var debugContent = FindVisual<Grid>(window,
                grid => AutomationProperties.GetAutomationId(grid) == "DebugContent")
                ?? throw new InvalidOperationException("Debug content was not rendered.");
            var debugTabs = FindVisual<TabControl>(debugContent, tabs => tabs.Items.Count == 2)
                ?? throw new InvalidOperationException("Debug tabs were not rendered.");
            debugTabs.SetCurrentValue(Selector.SelectedIndexProperty, 1);
            window.UpdateLayout();
            var cleanupSettings = FindVisual<Grid>(debugContent,
                grid => AutomationProperties.GetAutomationId(grid) == "LogCleanupSettings");
            var manualSettings = FindVisual<Grid>(debugContent,
                grid => AutomationProperties.GetAutomationId(grid) == "LogManualSettings");
            Check(debugContent.MaxWidth == 760 && debugContent.ActualWidth <= debugContent.MaxWidth &&
                cleanupSettings is { ColumnDefinitions.Count: 2 } &&
                cleanupSettings.ColumnDefinitions[0].Width.Value == 100 &&
                manualSettings is { ColumnDefinitions.Count: 2 } &&
                manualSettings.ColumnDefinitions[0].Width.Value == 100,
                "log cleanup uses the settings page's bounded two-column section layout");

            CheckHorizontalFit("Fishing");
            const string renamedTemplate = "改名后的模板";
            var originalTemplate = viewModel.SelectedFishingTemplate!;
            var savedThreshold = session.ReadFishingTemplate(originalTemplate)!.Detection.Threshold;
            var templateSelector = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板")
                ?? throw new InvalidOperationException("Fishing template selector was not rendered.");
            Check(Equals(templateSelector.SelectedItem, originalTemplate), "the original fishing template is initially selected");
            viewModel.DetectionThreshold = savedThreshold == 73 ? 74 : 73;
            viewModel.TemplateNamePrompt = _ => renamedTemplate;
            viewModel.RenameFishingTemplate.Execute(null);
            window.UpdateLayout();
            Check(Equals(templateSelector.SelectedItem, renamedTemplate),
                "confirming a template rename selects the new name in the fishing page");
            Check(viewModel.DetectionThreshold == savedThreshold && viewModel.TemplateDifferences.Count == 0,
                "confirming a template rename reapplies its saved settings");

            viewModel.Navigate.Execute("Run");
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            var runTemplateSelector = FindVisual<ComboBox>(window, box => AutomationProperties.GetName(box) == "钓鱼模板");
            Check(Equals(runTemplateSelector?.SelectedItem, renamedTemplate),
                "the Run page reflects the renamed template");
            var moduleDetail = FindVisual<Border>(window,
                border => AutomationProperties.GetAutomationId(border) == "ModuleDetailPane")
                ?? throw new InvalidOperationException("The run module detail pane was not rendered.");
            var tutorialButton = FindVisual<Button>(window,
                button => AutomationProperties.GetName(button) == "钓鱼模块使用教程")
                ?? throw new InvalidOperationException("The fishing tutorial button was not rendered.");
            var dpi = VisualTreeHelper.GetDpi(tutorialButton);
            var pixel = 1 / Math.Min(dpi.DpiScaleX, dpi.DpiScaleY);
            Check(tutorialButton is { IsVisible: true, Width: 24, Height: 24 } &&
                ReferenceEquals(tutorialButton.Command, viewModel.OpenFishingTutorial) &&
                Math.Abs(tutorialButton.ActualWidth - 24) <= pixel &&
                Math.Abs(tutorialButton.ActualHeight - 24) <= pixel &&
                Math.Abs(tutorialButton.ActualWidth - tutorialButton.ActualHeight) <= pixel,
                $"the fishing module title exposes a 24-by-24 tutorial button (actual {tutorialButton.RenderSize})");
            var lineColor = ((SolidColorBrush)tutorialButton.FindResource("Line")).Color;
            var mutedColor = ((SolidColorBrush)tutorialButton.FindResource("Muted")).Color;
            var fillColor = tutorialButton.IsMouseOver
                ? ((SolidColorBrush)tutorialButton.FindResource("Rail")).Color
                : Colors.Transparent;
            Check(tutorialButton.BorderBrush is SolidColorBrush outline && outline.Color == lineColor &&
                tutorialButton.Foreground is SolidColorBrush glyph && glyph.Color == mutedColor &&
                tutorialButton.Background is SolidColorBrush fill && fill.Color == fillColor &&
                tutorialButton.BorderThickness == new Thickness(1) && tutorialButton.FontSize == 13,
                "the tutorial button uses a muted symbol, thin neutral outline, and quiet fill");
            var fishingDetailTop = moduleDetail.TranslatePoint(new Point(), window).Y;
            viewModel.SelectedModule = viewModel.Recognition;
            window.UpdateLayout();
            Check(tutorialButton.Visibility == Visibility.Collapsed,
                "the tutorial help button is hidden for the recognition module");
            Check(Math.Abs(moduleDetail.TranslatePoint(new Point(), window).Y - fishingDetailTop) <= pixel,
                "the module detail stays in place when the tutorial button is hidden");
            var runtimeLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "运行时间");
            var detailRuntimeValue = FindVisual<TextBlock>(moduleDetail, text =>
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path ==
                nameof(ModuleRow.RecognitionRuntime));
            var totalLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "统计总数");
            var detailTotalValue = FindVisual<TextBlock>(moduleDetail, text =>
                text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path ==
                nameof(ModuleRow.RecognitionTotalCount));
            viewModel.SelectedModule = viewModel.Fishing;
            window.UpdateLayout();
            var tutorial = new FishingTutorialDialog { Owner = window };
            try
            {
                tutorial.Show();
                tutorial.UpdateLayout();
                var tutorialScrollViewer = (ScrollViewer)tutorial.Content;
                var tutorialContent = tutorialScrollViewer.Content as StackPanel;
                var tutorialImage = FindVisual<Image>(tutorial,
                    image => AutomationProperties.GetName(image) == "老实钓鱼，很枯燥吧？")
                    ?? throw new InvalidOperationException("The fishing tutorial image was not rendered.");
                var tutorialLakeImage = FindVisual<Image>(tutorial,
                    image => AutomationProperties.GetName(image) == "湖钓示意图")
                    ?? throw new InvalidOperationException("The lake fishing tutorial image was not rendered.");
                var tutorialDetailsPanel = tutorialContent?.Children[0] as StackPanel
                    ?? throw new InvalidOperationException("The fishing tutorial detail panel was not rendered.");
                var tutorialScrollBar = FindVisual<ScrollBar>(tutorial,
                    bar => bar.Orientation == Orientation.Vertical)
                    ?? throw new InvalidOperationException("The fishing tutorial scroll bar was not rendered.");
                Check(tutorial.Title == "钓鱼模块使用教程" && tutorial.ResizeMode == ResizeMode.NoResize &&
                    tutorial.Width == 520 && tutorial.Height == 360 &&
                    tutorialImage.Source is BitmapSource { PixelWidth: 2048, PixelHeight: 1152 } &&
                    tutorialLakeImage.Source is BitmapSource { PixelWidth: 916, PixelHeight: 780 } &&
                    tutorialContent is { Children.Count: 2 } &&
                    tutorialDetailsPanel.Children.Count == 5 &&
                    ReferenceEquals(tutorialDetailsPanel.Children[1], tutorialLakeImage) &&
                    ReferenceEquals(tutorialContent.Children[1], tutorialImage) &&
                    tutorialScrollViewer.VerticalScrollBarVisibility == ScrollBarVisibility.Auto &&
                    tutorialScrollViewer.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled &&
                    tutorialScrollViewer.ScrollableHeight > 0 &&
                    tutorialScrollBar.Style?.BasedOn == tutorial.FindResource("PageScrollBar") &&
                    tutorialScrollBar.Width == 12,
                    "the fishing tutorial dialog keeps its size and uses the shared styled vertical scroll bar");
                var tutorialCaption = (Border)tutorial.Template.FindName("Caption", tutorial);
                var tutorialTitle = FindVisual<TextBlock>(tutorialCaption, text => text.Text == tutorial.Title);
                Check(Math.Abs(tutorialCaption.ActualHeight - 38) <= pixel && tutorialTitle is { FontSize: 14 },
                    "the fishing tutorial dialog renders a compact title bar");
                Check(tutorialImage.Stretch == Stretch.Uniform && tutorialImage.ActualWidth > 0 &&
                    Math.Abs(tutorialImage.ActualWidth * 9 / 16 - tutorialImage.ActualHeight) <= pixel,
                    "the fishing tutorial image is displayed at its original aspect ratio");
                Check(tutorialLakeImage.Stretch == Stretch.Uniform && tutorialLakeImage.ActualWidth > 0 &&
                    Math.Abs(tutorialLakeImage.ActualWidth * 780 / 916 - tutorialLakeImage.ActualHeight) <= pixel &&
                    tutorialLakeImage.ActualWidth <= 460 + pixel,
                    "the lake fishing tutorial image appears below the lake-fishing detail at its original aspect ratio");
                var tutorialDetails = new[]
                {
                    (Name: "①湖钓：需要用地面贴图在湖边画上白线，围成一个圈即可循环自动钓鱼。", Heading: "①湖钓："),
                    (Name: "②海钓：走到海边启动钓鱼模块即可沿着海岸线自动寻路找鱼钓鱼，需要地图全开才可实现循环。", Heading: "②海钓："),
                    (Name: "③体力：需要先配置好食物，0体力时自动补充。", Heading: "③体力："),
                    (Name: "④拉线：自动识别咬钩标志并拉线；支持海钓红线自动拉线；支持后台拉线。", Heading: "④拉线：")
                };
                Check(tutorialDetails.All(detail =>
                {
                    var detailBlock = FindVisual<TextBlock>(tutorial,
                        text => AutomationProperties.GetName(text) == detail.Name);
                    return detailBlock?.Inlines.FirstInline is Run heading &&
                        heading.Text == detail.Heading && heading.FontWeight == FontWeights.Bold;
                }), "the fishing tutorial dialog bolds the four detail headings");
            }
            finally
            {
                tutorial.Close();
            }
            var fishingTemplateLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "钓鱼模板");
            var fishingStepsLabel = FindVisual<TextBlock>(moduleDetail, text => text.Text == "已开启步骤");
            var enabledSteps = FindVisual<TextBlock>(moduleDetail,
                text => AutomationProperties.GetAutomationId(text) == "FishingEnabledStepsValue")
                ?? throw new InvalidOperationException("The enabled fishing steps text was not rendered.");
            Check(fishingTemplateLabel?.Margin.Bottom == runtimeLabel?.Margin.Bottom &&
                runTemplateSelector?.Margin.Bottom == detailRuntimeValue?.Margin.Bottom &&
                fishingStepsLabel?.Margin.Bottom == totalLabel?.Margin.Bottom &&
                enabledSteps.Margin.Bottom == detailTotalValue?.Margin.Bottom,
                "fishing and statistics module details use matching field spacing");
            using (var reopened = new WorkingSession(store))
            {
                Check(reopened.SelectedFishingTemplate == renamedTemplate &&
                    reopened.ReadFishingTemplate(originalTemplate) is null &&
                    reopened.CurrentFishingPreset.Detection.Threshold == savedThreshold,
                    "the renamed template and applied settings persist across restarts");
            }
            session.SetFishingOptions(session.FishingOptions with
            {
                AutoPatrol = true,
                PatrolMethod = PatrolMethod.WhiteLine,
                AutoFind = true,
                Cast = false,
                Reel = true,
                Stamina = true,
                MonthlyCard = true,
                FootprintClaimEnabled = true
            });
            session.SaveFishingTemplate("运行页步骤测试", false);
            window.UpdateLayout();
            var commonStamina = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonStaminaSwitch");
            var commonOcr = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonOcrSwitch");
            var commonMonthlyCard = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonMonthlyCardSwitch");
            var commonFootprintClaim = FindVisual<ToggleSwitch>(moduleDetail,
                control => AutomationProperties.GetAutomationId(control) == "CommonFootprintClaimSwitch");
            var commonFishingSwitches = FindVisual<Grid>(moduleDetail,
                grid => AutomationProperties.GetAutomationId(grid) == "CommonFishingSwitches");
            Check(Equals(runTemplateSelector?.SelectedItem, "运行页步骤测试") &&
                enabledSteps.Text == "白线巡线 - 找鱼 - 收线 - 体力检测 - 月/季卡跳过 - 足迹领取" &&
                commonStamina is not null && commonOcr is not null &&
                commonMonthlyCard is not null && commonMonthlyCard.Content?.ToString() == "月/季卡跳过" &&
                commonMonthlyCard.IsChecked == true &&
                commonFootprintClaim is not null && commonFootprintClaim.Content?.ToString() == "足迹领取" &&
                commonFootprintClaim.IsChecked == true &&
                AutomationProperties.GetAutomationId(commonFootprintClaim) == "CommonFootprintClaimSwitch" &&
                commonFishingSwitches?.Children.OfType<ToggleSwitch>().Count() == 4 &&
                fishingStepsLabel is not null &&
                commonStamina.TranslatePoint(new Point(), moduleDetail).Y <
                fishingStepsLabel.TranslatePoint(new Point(), moduleDetail).Y &&
                FindVisual<ToggleSwitch>(moduleDetail, control => Equals(control.Content, "寻路")) is null,
                "the Run detail shows all four common fishing switches above the enabled steps");
            if (commonStamina is not null && commonOcr is not null &&
                commonMonthlyCard is not null && commonFootprintClaim is not null)
            {
                var staminaPosition = commonStamina.TranslatePoint(new Point(), moduleDetail);
                var ocrPosition = commonOcr.TranslatePoint(new Point(), moduleDetail);
                var monthlyCardPosition = commonMonthlyCard.TranslatePoint(new Point(), moduleDetail);
                var footprintPosition = commonFootprintClaim.TranslatePoint(new Point(), moduleDetail);
                Check(staminaPosition.X < ocrPosition.X &&
                    monthlyCardPosition.X < footprintPosition.X &&
                    staminaPosition.Y < monthlyCardPosition.Y &&
                    ocrPosition.Y < footprintPosition.Y,
                    "the four Run detail switches render in two columns");
            }
            session.SetFishingOptions(session.FishingOptions with
            {
                AutoPatrol = false,
                AutoFind = false,
                Cast = false,
                Reel = false,
                Stamina = false,
                MonthlyCard = false,
                FootprintClaimEnabled = false
            });
            session.SaveFishingTemplate("运行页全部关闭", false);
            window.UpdateLayout();
            Check(enabledSteps.Text == "无",
                "the Run detail reports no enabled steps for a template with every step disabled");
            viewModel.Navigate.Execute("Fishing");
            window.UpdateLayout();
            var fishingTabs = FindVisual<TabControl>(window, tabs => tabs.Items.Count == 7)
                ?? throw new InvalidOperationException("Fishing tabs were not rendered.");
            var footprintIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "足迹领取"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, footprintIndex);
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimEnabled") is null &&
                FindVisual<IntegerBox>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimHour") is not null &&
                FindVisual<IntegerBox>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "FootprintClaimMinute") is not null,
                "the Footprint Claim page keeps daily time controls without its enable switch");
            var seekIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "寻路"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, seekIndex);
            window.UpdateLayout();
            Check(FindVisual<ToggleSwitch>(fishingTabs,
                    control => AutomationProperties.GetAutomationId(control) == "PatrolTestSwitch") is null &&
                FindVisual<Label>(fishingTabs, label => Equals(label.Content, "寻路方法")) is not null,
                "the standalone patrol test is removed while pathfinding settings remain");

            var castIndex = fishingTabs.Items
                .Cast<TabItem>()
                .Select((item, index) => (item.Header, index))
                .Single(item => Equals(item.Header, "抛竿"))
                .index;
            fishingTabs.SetCurrentValue(Selector.SelectedIndexProperty, castIndex);
            window.UpdateLayout();
            var correction = FindVisual<Button>(fishingTabs,
                button => AutomationProperties.GetAutomationId(button) == "DragCorrectionAction" &&
                    Equals(button.Content, "拖动修正"));
            var apply = FindVisual<Button>(fishingTabs,
                button => AutomationProperties.GetAutomationId(button) == "ApplyDragCorrection");
            Check(correction is { IsVisible: true } && apply is { IsVisible: true },
                "drag correction and apply actions are visible on the Cast page");

            var runField = typeof(WorkingSession).GetField("calibrationRun",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Calibration cancellation state was not found.");
            var run = Activator.CreateInstance(runField.FieldType, nonPublic: true)
                ?? throw new InvalidOperationException("Calibration run state could not be created.");
            var source = (CancellationTokenSource?)runField.FieldType
                .GetProperty("Source", BindingFlags.Instance | BindingFlags.Public)?.GetValue(run)
                ?? throw new InvalidOperationException("Calibration run cancellation source was not found.");
            var completion = (TaskCompletionSource?)runField.FieldType
                .GetProperty("Completion", BindingFlags.Instance | BindingFlags.Public)?.GetValue(run)
                ?? throw new InvalidOperationException("Calibration run completion state was not found.");
            runField.SetValue(session, run);
            try
            {
                typeof(WorkbenchViewModel).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(viewModel, null);
                window.UpdateLayout();
                Check(viewModel.ToggleCalibration.CanExecute(null) &&
                    viewModel.CalibrationLabel == "取消拖动修正" &&
                    correction?.Content as string == "取消拖动修正",
                    "running drag correction remains cancellable from the Cast page");
                viewModel.ToggleCalibration.Execute(null);
                Check(source.IsCancellationRequested,
                    "the active drag correction action cancels its session token");
            }
            finally
            {
                if (!source.IsCancellationRequested)
                    source.Cancel();
                runField.SetValue(session, null);
                source.Dispose();
                completion.SetResult();
            }

            TestRecognitionStatisticsPresentation();
            window.Close();
            app.Shutdown();
            Console.WriteLine("PASS minimum-width statistics/settings layouts and fishing control placement");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRecognitionStatisticsPresentation()
    {
        var viewModel = new WorkbenchViewModel(new PreviewSession());
        viewModel.Navigate.Execute("Recognition");
        var window = new MainWindow { DataContext = viewModel, Width = 900, Height = 600 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var page = FindVisual<ContentControl>(window, control =>
                ReferenceEquals(control.Content, viewModel) && control.IsVisible)
                ?? throw new InvalidOperationException("The recognition statistics page was not rendered.");
            var details = FindVisual<Expander>(page, expander =>
                AutomationProperties.GetAutomationId(expander) == "RecognitionDetails")
                ?? throw new InvalidOperationException("The recognition details expander was not rendered.");
            var groups = FindVisual<ItemsControl>(details, control =>
                AutomationProperties.GetAutomationId(control) == "RecognitionCounts")
                ?? throw new InvalidOperationException("The recognition groups were not rendered.");
            var habitats = Descendants(groups).OfType<Expander>().ToArray();
            var river = habitats.Single(expander =>
                expander.DataContext is RecognitionDetailGroup group && group.Habitat == "河流");
            var coast = habitats.Single(expander =>
                expander.DataContext is RecognitionDetailGroup group && group.Habitat == "海岸");
            var riverTotal = FindVisual<TextBlock>(river, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionHabitatTotal")
                ?? throw new InvalidOperationException("The river total was not rendered.");
            var coastTotal = FindVisual<TextBlock>(coast, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionHabitatTotal")
                ?? throw new InvalidOperationException("The coast total was not rendered.");
            var runtimeValue = FindVisual<TextBlock>(page, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionRuntimeValue")
                ?? throw new InvalidOperationException("The recognition runtime was not rendered.");
            var totalValue = FindVisual<TextBlock>(page, text =>
                AutomationProperties.GetAutomationId(text) == "RecognitionTotalCountValue")
                ?? throw new InvalidOperationException("The recognition total was not rendered.");

            Check(details.IsExpanded && habitats.All(expander => !expander.IsExpanded) &&
                riverTotal.Text == "8" && coastTotal.Text == "4" && viewModel.RecognitionTotalCount == 12,
                "recognition details stay open while habitat groups start collapsed and show summed counts");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            var pageScroll = (ScrollViewer)window.FindName("PageScroll");
            var overflow = Descendants(page)
                .OfType<FrameworkElement>()
                .Where(element => element.IsVisible && element.ActualWidth > 0 && element.ActualHeight > 0)
                .Where(element => element is TextBlock or ButtonBase or TextBox or ComboBox)
                .Select(element => (Element: element, Bounds: element.TranslatePoint(new Point(), pageScroll)))
                .Where(item => item.Bounds.X < -1 ||
                    item.Bounds.X + item.Element.ActualWidth > pageScroll.ViewportWidth + 1)
                .ToArray();
            Check(overflow.Length == 0, "habitat labels and totals fit the minimum-width statistics page");

            river.IsExpanded = true;
            coast.IsExpanded = true;
            window.UpdateLayout();
            var riverFish = FindVisual<TextBlock>(river, text => text.Text == "溪鱼")
                ?? throw new InvalidOperationException("The river creature row was not rendered.");
            var coastFish = FindVisual<TextBlock>(coast, text => text.Text == "银鳍鱼")
                ?? throw new InvalidOperationException("The coast creature row was not rendered.");
            Check(riverFish.IsVisible && coastFish.IsVisible,
                "habitat creature rows render when their groups are expanded");
            river.IsExpanded = false;
            window.UpdateLayout();
            Check(details.IsExpanded && !riverFish.IsVisible && coast.IsExpanded && coastFish.IsVisible,
                "collapsing one habitat leaves the other habitat and details section open");
            river.IsExpanded = true;
            window.UpdateLayout();
            details.IsExpanded = false;
            window.UpdateLayout();
            Check(!details.IsExpanded && river.IsExpanded && !riverFish.IsVisible,
                "collapsing the details section preserves each habitat's independent state");
            Check(runtimeValue.IsVisible && totalValue.IsVisible,
                "runtime and total metrics remain visible while details are collapsed");
            details.IsExpanded = true;
            window.UpdateLayout();
            Check(riverFish.IsVisible,
                "reopening the details section restores the still-expanded habitat records");
        }
        finally
        {
            window.Close();
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }
}
