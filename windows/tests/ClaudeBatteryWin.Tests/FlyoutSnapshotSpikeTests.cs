using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;
using ClaudeBatteryWin.Icons;
using ClaudeBatteryWin.Models;
using ClaudeBatteryWin.Services;
using ClaudeBatteryWin.ViewModels;
using ClaudeBatteryWin.Views;
using ShapePath = System.Windows.Shapes.Path;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U1 spike (R3): can the WPF flyout be rendered to an image inside a CI test run?
///
/// The tray icon is pure GDI+ and already renders to PNG artifacts (<see cref="IconRenderTests"/>),
/// but the panel is WPF, and <c>RenderTargetBitmap</c> has a documented history of returning blank
/// images on headless and service sessions (dotnet/wpf issues 2811 and 3765; the headless fix in
/// dotnet/wpf pull 11467 is unmerged and targets .NET 12). The only known mitigation is the
/// AppContext switch set in <see cref="EnableHeadlessRendering"/>.
///
/// Two kinds of render live here. The first is the spike itself: the real gauge dial, built from the real
/// <see cref="GaugeCard"/> record through the real <see cref="GaugeArcConverter"/> and
/// <see cref="GaugeTicksConverter"/>, asserted not to be one flat colour. The second renders the
/// whole panel out of <see cref="FlyoutWindow"/> itself, which is the image the layout requirements
/// (R26, R30) are actually judged from. A fail means the fallback applies: layout is judged from the
/// smoke-launch desktop screenshots with the flyout open (KD12).
///
/// Set <c>CLAUDE_BATTERY_ICON_ARTIFACTS</c> (CI does) and the PNGs land beside the tray icons.
/// </summary>
public class FlyoutSnapshotSpikeTests
{
    /// <summary>The 58x58 dial host box the gauge template uses. The converters draw at these
    /// absolute coordinates, so the render surface has to be exactly that box.</summary>
    private const int DialBox = 58;

    /// <summary>
    /// The switch from dotnet/wpf issue 2811. Without it, WPF can refuse to compose on a session
    /// with no display device and <c>RenderTargetBitmap</c> comes back empty.
    /// </summary>
    private static void EnableHeadlessRendering() =>
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);

    private static GaugeCard SessionCardAt76Percent() => new()
    {
        Title = "Session",
        RemainingPercent = 76,
        Color = UsageColor.Green,
        TickCount = 5,
        TimeRemainingPercent = 40,
        Pace = PaceStatus.OnTrack,
        PaceCaption = "On Track",
        PaceCaptionColor = UsageColor.Green,
        Countdown = "Resets in 2h 00m"
    };

    /// <summary>
    /// The dial as the flyout draws it: track arc, ticks, fill arc, centred percent label, on an
    /// opaque panel background. Built in code rather than from the window's XAML because the template
    /// lives inside <c>FlyoutWindow.xaml</c> and instantiating the window needs the whole app.
    /// </summary>
    private static FrameworkElement BuildDial(GaugeCard card)
    {
        var arc = new GaugeArcConverter();
        var ticks = new GaugeTicksConverter();

        Geometry Arc(string which) =>
            (Geometry)arc.Convert(card, typeof(Geometry), which, System.Globalization.CultureInfo.InvariantCulture)!;

        var host = new Grid { Width = DialBox, Height = DialBox, Background = Brushes.White };

        host.Children.Add(new ShapePath
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)),
            StrokeThickness = 5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Arc("track")
        });
        host.Children.Add(new ShapePath
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99)),
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = (Geometry)ticks.Convert(card, typeof(Geometry), null, System.Globalization.CultureInfo.InvariantCulture)!
        });
        host.Children.Add(new ShapePath
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x2E, 0xA0, 0x43)),
            StrokeThickness = 5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Arc("fill")
        });
        host.Children.Add(new TextBlock
        {
            Text = card.PercentLabel,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.Black
        });

        return host;
    }

    /// <summary>Lays the element out and renders it at the given DPI scale.</summary>
    private static RenderTargetBitmap RenderAtScale(FrameworkElement element, double scale)
    {
        var size = new Size(DialBox, DialBox);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();

        var dpi = 96 * scale;
        var target = new RenderTargetBitmap(
            (int)Math.Round(DialBox * scale),
            (int)Math.Round(DialBox * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        target.Render(element);
        return target;
    }

    /// <summary>True when the bitmap holds more than one distinct pixel value.</summary>
    private static bool HasNonUniformPixels(BitmapSource bitmap)
    {
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);

        for (int i = 4; i < pixels.Length; i += 4)
        {
            if (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] ||
                pixels[i + 2] != pixels[2] || pixels[i + 3] != pixels[3])
            {
                return true;
            }
        }
        return false;
    }

    private static void SavePng(BitmapSource bitmap, string stem)
    {
        string? dir = Environment.GetEnvironmentVariable("CLAUDE_BATTERY_ICON_ARTIFACTS");
        if (string.IsNullOrEmpty(dir))
        {
            return; // no artifact directory: the assertion above is the whole point of the run
        }

        Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(System.IO.Path.Combine(dir, stem + ".png"));
        encoder.Save(stream);
    }

    /// <summary>
    /// The spike itself. Renders the Session dial at 76 percent remaining at 100 and 200 percent
    /// scaling and asserts each PNG has more than one pixel value. If this fails on the CI runner,
    /// KD12 applies: skip this test with the reason and judge layout from the smoke-launch shots.
    /// </summary>
    [WpfTheory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void GaugeDial_RendersNonBlank(double scale)
    {
        EnableHeadlessRendering();

        var card = SessionCardAt76Percent();
        var bitmap = RenderAtScale(BuildDial(card), scale);

        SavePng(bitmap, $"flyout-dial-session-76-{(int)(scale * 100)}");

        Assert.True(
            HasNonUniformPixels(bitmap),
            $"RenderTargetBitmap produced a uniform image at {scale:0.#}x scale. " +
            "The headless render path is unavailable on this runner; apply the KD12 fallback.");
    }

    // --- The whole panel, as the user sees it -----------------------------------------------------

    /// <summary>
    /// The panel image the layout requirements are judged from: the real <see cref="FlyoutWindow"/>
    /// content, with its real templates, converters and theme tokens, rendered at 100 and 200 percent
    /// scaling (R3, R26, R30).
    ///
    /// The dial spike above proves the render path works; this proves the layout. It is the only way
    /// anyone sees the Windows panel without a Windows machine, so the reading it carries is
    /// deliberately busy: both dials with a pace word, a countdown and a run-out line, an update
    /// notice at the top, model bars, a credits row and two accounts.
    /// </summary>
    [WpfTheory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void FlyoutPanel_RendersTheWholeCard(double scale)
    {
        var vm = BusyPanelViewModel();
        var (root, target) = RenderPanel(vm, scale);

        SavePng(target, $"flyout-panel-{(int)(scale * 100)}");

        Assert.True(
            root.ActualHeight > 200, $"the panel laid out only {root.ActualHeight:0} DIP tall; it is not showing its content");

        // The image is the evidence, so assert it shows what the evidence is supposed to show.
        Assert.NotNull(vm.SessionCard);
        Assert.NotNull(vm.WeeklyCard);
        Assert.True(vm.SessionCard!.HasRunOutLine, "the session dial has no run-out line to show");
        Assert.True(vm.WeeklyCard!.HasRunOutLine, "the weekly dial has no run-out line to show");
        Assert.True(vm.HasUpdate, "the update notice is not showing");
        Assert.True(
            HasNonUniformPixels(target),
            $"the panel rendered as one flat colour at {scale:0.#}x scale; apply the KD12 fallback.");
        Assert.Empty(Visible<ScrollBar>(root)); // everything fits
    }

    /// <summary>
    /// The panel of an account without a 5-hour limit: one wide Weekly card, with its lines beside the
    /// dial. Healthy, running out before the reset, and empty.
    /// </summary>
    [WpfTheory]
    [InlineData("healthy", 64, "")]
    [InlineData("low", 25, "Out in ~1d 08h")]
    [InlineData("empty", 0, "")]
    public void FlyoutPanel_WithoutAFiveHourLimit_ShowsOneWideWeeklyCard(string name, double weekly, string runOut)
    {
        var vm = BusyPanelViewModel();
        vm.LatestReading = new UsageReading(
            vm.LatestUsage! with { WeeklyRemaining = weekly, SessionResetDate = null, HasSessionLimit = false }, PlanRatio: null);

        var (root, target) = RenderPanel(vm, scale: 2);
        SavePng(target, $"flyout-panel-weekly-only-{name}-200");

        var texts = VisibleTexts(root);
        string found = "Visible: " + string.Join(" | ", texts.Select(t => t.Text));
        Assert.DoesNotContain("Session", texts.Select(t => t.Text));
        Assert.True(texts.Count(t => t.Text == "Weekly") == 1, "expected one Weekly card. " + found);
        Assert.Equal(runOut, texts.SingleOrDefault(t => t.Text.StartsWith("Out in", StringComparison.Ordinal))?.Text ?? "");

        var percent = Place(texts.First(t => t.Text == vm.WeeklyCard!.PercentLabel), root);
        var countdown = Place(texts.Single(t => t.Text == vm.WeeklyCard!.Countdown), root);
        Assert.True(
            countdown.Left > percent.Right && countdown.Top < percent.Bottom + 40,
            $"the countdown should be beside the dial. Percentage at {percent}, countdown at {countdown}. {found}");
    }

    /// <summary>The panel of an account without any limits: the card, Credits, the accounts and the footer.</summary>
    [WpfFact]
    public void FlyoutPanel_WithoutAnyLimit_ShowsTheCardInPlaceOfTheDials()
    {
        var vm = BusyPanelViewModel();
        vm.LatestReading = new UsageReading(UsageAnswers.Read(UsageAnswers.Enterprise), PlanRatio: null);

        var (root, target) = RenderPanel(vm, scale: 2);
        SavePng(target, "flyout-panel-no-limits-200");

        var texts = VisibleTexts(root).Select(t => t.Text).ToList();
        Assert.Contains("Claude is not reporting usage limits for this account.", texts);
        Assert.Contains("Credits", texts);
        Assert.Contains("work@example.com", texts);
        Assert.Contains(vm.FooterText, texts);
        // Neither a dial nor a model bar: both would carry a percentage of their own.
        Assert.DoesNotContain("Weekly", texts);
        Assert.DoesNotContain(texts, t => t.EndsWith('%'));
    }

    /// <summary>
    /// With no numbers to show, the account list and the footer are still there. The buttons are listed from
    /// top to bottom by the names a screen reader says, which the smoke-launch job looks for too.
    /// </summary>
    [WpfTheory]
    [InlineData("expired", 2, "Session expired",
        "Sign in again, you@example.com, Rename this account, work@example.com, Rename this account, Add Account, Settings")]
    [InlineData("loading", 2, "Fetching usage...",
        "you@example.com, Rename this account, work@example.com, Rename this account, Add Account, Settings")]
    [InlineData("loading-one-account", 1, "Fetching usage...", "Add another account, Settings")]
    public void WithoutNumbers_TheAccountsAndTheFooterStay(string name, int accounts, string says, string buttons)
    {
        var vm = BusyPanelViewModel();
        vm.Accounts = vm.Accounts.Take(accounts).ToArray();
        vm.LatestReading = null;
        vm.IsFailing = name == "expired";
        vm.Refusal = vm.IsFailing ? AuthFailureKind.Session : null;

        var (root, picture) = RenderPanel(vm, scale: 2);
        SavePng(picture, $"flyout-accounts-{name}-200");

        var shown = Visible<Button>(root).ToList();
        Assert.Equal(buttons, string.Join(", ", shown.Select(AutomationProperties.GetName)));
        Assert.Equal(shown.OrderBy(b => Place(b, root).Top), shown);
        var texts = VisibleTexts(root).Select(t => t.Text).ToList();
        Assert.Contains(says, texts);
        Assert.Contains(vm.FooterText, texts);
    }

    /// <summary>
    /// Ten accounts on a screen with 550 units above the taskbar. Everything but the footer scrolls, so the
    /// footer is always there and the last account can be reached. The scroll bar is a slim one in the gap
    /// beside the cards.
    /// </summary>
    [WpfTheory]
    [InlineData(ThemeBucket.Dark, "")]
    [InlineData(ThemeBucket.Light, "-light")]
    public void TenAccountsOnALowScreen_ScrollAboveAFooterThatStays(ThemeBucket theme, string suffix)
    {
        var vm = PanelWithManyAccounts(10);
        var limit = FlyoutPlacement.MaxHeightDips(new PlacementRect(0, 0, 1000, 550), sy: 1);

        var (root, picture) = RenderPanel(vm, scale: 2, limit, theme);
        SavePng(picture, $"flyout-ten-accounts-top-200{suffix}");

        Assert.InRange(root.ActualHeight, limit - 1, limit);
        var scroller = Visible<ScrollViewer>(root).First();
        var rows = Visible<Button>(root)
            .Where(b => AutomationProperties.GetName(b).EndsWith("@example.com", StringComparison.Ordinal)).ToList();
        var footer = VisibleTexts(root).Single(t => t.Text == vm.FooterText);
        var gear = Visible<Button>(root).Single(b => AutomationProperties.GetName(b) == "Settings");
        Assert.True(Place(rows[^1], root).Top > Place(scroller, root).Bottom, "the panel is too short to need scrolling");

        // A line between two rows and none above the first. With it a row is as high as on the Mac.
        Assert.Equal(new double[] { 0, 1, 1, 1, 1, 1, 1, 1, 1, 1 }, rows.Select(b => b.BorderThickness.Top));
        Assert.All(rows.Skip(1), b => Assert.Equal(35, b.ActualHeight, 0));

        // The cards are as wide as without a scroll bar: the panel's 300 less a gap of 12 on each side. The
        // bar and its thumb are in that gap, and the thumb can be told from the panel.
        Assert.Equal(276, rows[0].ActualWidth, 0);
        var bar = Assert.Single(Visible<ScrollBar>(root));
        Assert.InRange(bar.ActualWidth, 4, 8);
        Assert.InRange(Place(bar, root).Left, Place(rows[0], root).Right, 300 - bar.ActualWidth);
        var thumb = Assert.Single(Visible<Thumb>(bar));
        Assert.Equal(bar.ActualWidth, thumb.ActualWidth, 0);
        Assert.Equal(Place(bar, root).Top, Place(thumb, root).Top, 0);
        var middle = Place(thumb, root).Top + thumb.ActualHeight / 2;
        var contrast = Brightness(picture, Place(thumb, root).Left + thumb.ActualWidth / 2, middle, scale: 2)
            - Brightness(picture, Place(bar, root).Left - 1, middle, scale: 2);
        Assert.True(Math.Abs(contrast) > 60, $"the thumb is hard to see, it differs from the panel by {contrast} of 255");

        var before = (Place(footer, root), Place(gear, root));
        scroller.ScrollToEnd();
        root.UpdateLayout();
        SavePng(Draw(root, scale: 2), $"flyout-ten-accounts-end-200{suffix}");
        Assert.Equal(Place(bar, root).Bottom, Place(thumb, root).Bottom, 0);

        Assert.Equal(before, (Place(footer, root), Place(gear, root)));
        Assert.InRange(Place(gear, root).Bottom, Place(scroller, root).Bottom, root.ActualHeight);
        Assert.InRange(Place(rows[^1], root).Bottom, Place(scroller, root).Top, Place(scroller, root).Bottom + 1);

        // Dragged up by ten units, the thumb takes the panel with it. A click above it moves up by one page,
        // which is all the way here, and one below it moves down again.
        thumb.RaiseEvent(new DragDeltaEventArgs(0, -10));
        root.UpdateLayout();
        Assert.InRange(scroller.VerticalOffset, 1, scroller.ScrollableHeight - 10);
        var pages = Visible<RepeatButton>(bar).OrderBy(b => Place(b, root).Top).ToList();
        Assert.Equal(2, pages.Count);
        ((RoutedCommand)pages[0].Command).Execute(null, pages[0]);
        root.UpdateLayout();
        Assert.Equal(0, scroller.VerticalOffset);
        ((RoutedCommand)pages[1].Command).Execute(null, pages[1]);
        root.UpdateLayout();
        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset, 0);
    }

    /// <summary>
    /// The icon fonts of this Windows have every symbol the app shows, so none is drawn as an empty box.
    /// Windows 10 has only one of the two fonts, so neither may lack a symbol.
    /// </summary>
    [WpfFact]
    public void EverySymbolTheAppShows_IsInTheIconFontsOfThisPC()
    {
        var fonts = Fonts.SystemFontFamilies.Where(f => f.Source is "Segoe Fluent Icons" or "Segoe MDL2 Assets").ToList();
        Assert.NotEmpty(fonts);

        foreach (var font in fonts)
        {
            Assert.True(font.GetTypefaces().First().TryGetGlyphTypeface(out var glyphs), $"{font.Source} cannot be read");
            Assert.Empty(FlyoutStateTests.SymbolsShown()
                .Where(s => !glyphs.CharacterToGlyphMap.ContainsKey(char.ConvertToUtf32(s.Symbol, 0)))
                .Select(s => $"{font.Source} lacks U+{char.ConvertToUtf32(s.Symbol, 0):X4}, used in {s.Place}"));
        }
    }

    /// <summary>
    /// The window keeps to the screen by itself, and always opens at its top. This many accounts are too high
    /// for any screen.
    /// </summary>
    [WpfFact]
    public void APanelTooTallForTheScreen_OpensInsideIt()
    {
        EnsureApplication();
        var window = new FlyoutWindow { DataContext = PanelWithManyAccounts(100) };
        try
        {
            window.ShowAtTray();

            var screen = SystemParameters.WorkArea;
            Assert.InRange(window.ActualHeight, screen.Height / 2, screen.Height);
            Assert.InRange(window.Top, screen.Top, screen.Bottom - window.ActualHeight + 1);

            // Closed while it is scrolled down, with the keyboard on the last account, as after a click on it.
            var scroller = Visible<ScrollViewer>(window).First();
            Visible<Button>(window).Last(b => AutomationProperties.GetName(b).StartsWith("person", StringComparison.Ordinal)).Focus();
            scroller.ScrollToEnd();
            window.UpdateLayout();
            Assert.True(scroller.VerticalOffset > 0, "the panel did not scroll, so this proves nothing");
            window.Hide();

            window.ShowAtTray();
            window.UpdateLayout();
            Assert.Equal(0, scroller.VerticalOffset);
        }
        finally
        {
            window.Close();
        }
    }

    private static FlyoutViewModel PanelWithManyAccounts(int count)
    {
        var vm = BusyPanelViewModel();
        vm.Accounts = Enumerable.Range(1, count)
            .Select(i => SignInRig.Stored($"person{i}@example.com", $"sk-{i}", $"org-{i}"))
            .ToArray();
        vm.ActiveAccountId = vm.Accounts[0].Id;
        vm.CanAddAccount = false;
        return vm;
    }

    /// <summary>Where on the panel an element is.</summary>
    private static Rect Place(FrameworkElement element, FrameworkElement root) =>
        element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    /// <summary>The text blocks a user would see.</summary>
    private static List<TextBlock> VisibleTexts(DependencyObject parent) =>
        Visible<TextBlock>(parent).Where(t => t.Text.Length > 0).ToList();

    /// <summary>The elements of one kind a user would see. A collapsed part of the panel still has its elements in the tree.</summary>
    private static IEnumerable<T> Visible<T>(DependencyObject parent) where T : UIElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }
            if (child is T found)
            {
                yield return found;
            }
            foreach (var nested in Visible<T>(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>
    /// The content of a real <see cref="FlyoutWindow"/>, laid out no higher than <paramref name="maxHeight"/>
    /// and drawn at the given scale.
    /// </summary>
    private static (FrameworkElement Root, RenderTargetBitmap Picture) RenderPanel(
        FlyoutViewModel vm, double scale, double maxHeight = double.PositiveInfinity, ThemeBucket theme = ThemeBucket.Dark)
    {
        EnableHeadlessRendering();
        EnsureApplication();

        var window = new FlyoutWindow { DataContext = vm };
        window.ApplyTheme(theme);
        var root = (FrameworkElement)window.Content;

        // The window is 300 DIP wide with SizeToContent=Height; measure against that.
        // Twice: the account list realises its rows during the first layout pass, so the height the
        // first pass asks for is short by however many rows appeared, and the last one is cut off.
        for (var pass = 0; pass < 2; pass++)
        {
            root.Measure(new Size(300, maxHeight));
            root.Arrange(new Rect(0, 0, 300, root.DesiredSize.Height));
            root.UpdateLayout();
        }

        return (root, Draw(root, scale));
    }

    /// <summary>How bright the picture is at one spot of the panel, from 0 to 255. The panel's neutral
    /// colours are greys, so one channel says it.</summary>
    private static int Brightness(BitmapSource picture, double x, double y, double scale)
    {
        var pixel = new byte[4];
        picture.CopyPixels(new Int32Rect((int)(x * scale), (int)(y * scale), 1, 1), pixel, stride: 4, offset: 0);
        return pixel[0];
    }

    /// <summary>The panel as it is laid out now.</summary>
    private static RenderTargetBitmap Draw(FrameworkElement root, double scale)
    {
        var dpi = 96 * scale;
        var target = new RenderTargetBitmap(
            (int)Math.Round(root.ActualWidth * scale),
            (int)Math.Round(root.ActualHeight * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        target.Render(root);
        return target;
    }

    /// <summary>
    /// The failure card where the user meets it: above the first dial while a reading is kept, or the
    /// card for an account without limits, and alone when there is no reading. The pictures show how its
    /// longer texts wrap.
    /// </summary>
    [WpfTheory]
    [InlineData("region", AuthFailureKind.RegionUnavailable, "Session", "Retry Now")]
    [InlineData("region-weekly-only", AuthFailureKind.RegionUnavailable, "Weekly", "Retry Now")]
    [InlineData("blocked", AuthFailureKind.CloudflareBlock, null, "Retry Now, Sign In Again")]
    [InlineData("blocked-no-limits", AuthFailureKind.CloudflareBlock, FlyoutViewModel.NoPlanLimitsText, "Retry Now, Sign In Again")]
    [InlineData("no-plan", AuthFailureKind.NoPlanUsage, "Session", "Sign In Again")]
    [InlineData("expired", AuthFailureKind.Session, null, "Sign In Again")]
    [InlineData("not-visible", AuthFailureKind.OrganizationNotVisible, null, "Sign In Again")]
    [InlineData("unreachable", null, null, "Retry Now")]
    public void FailureCard_IsDrawnWithItsTextAndButtonsThatWork(
        string name, AuthFailureKind? refusal, string? below, string buttons)
    {
        var vm = BusyPanelViewModel();
        vm.Refusal = refusal;
        vm.IsFailing = true;
        vm.LatestReading = below switch
        {
            "Session" => vm.LatestReading,
            "Weekly" => new UsageReading(
                vm.LatestUsage! with { SessionResetDate = null, HasSessionLimit = false }, PlanRatio: null),
            FlyoutViewModel.NoPlanLimitsText => new UsageReading(UsageAnswers.Read(UsageAnswers.Enterprise), PlanRatio: null),
            _ => null,
        };
        var asked = new List<string>();
        vm.RetryRequested += () => asked.Add("Retry Now");
        vm.SignInRequested += () => asked.Add("Sign In Again");

        var (root, picture) = RenderPanel(vm, scale: 1);
        SavePng(picture, $"flyout-failure-{name}");

        var texts = VisibleTexts(root);
        var title = Assert.Single(texts, t => t.Text == vm.FailureCard!.Title);
        Assert.Single(texts, t => t.Text == vm.FailureCard!.Message);
        var next = texts.FirstOrDefault(t => t.Text is "Session" or "Weekly" or FlyoutViewModel.NoPlanLimitsText);
        Assert.Equal(below, next?.Text);
        if (next is not null)
        {
            Assert.True(title.TranslatePoint(default, root).Y < next.TranslatePoint(default, root).Y);
        }

        var shown = Visible<Button>(root).Where(b => b.Content is "Retry Now" or "Sign In Again").ToList();
        Assert.Equal(buttons, string.Join(", ", shown.Select(b => b.Content)));
        shown.ForEach(b => b.Command.Execute(b.CommandParameter));
        Assert.Equal(buttons, string.Join(", ", asked));

        // While a request is out only Retry Now is off.
        Assert.All(shown, b => Assert.True(b.IsEnabled));
        vm.IsRequestRunning = true;
        var (whileAsking, _) = RenderPanel(vm, scale: 1);
        Assert.All(
            Visible<Button>(whileAsking).Where(b => b.Content is "Retry Now" or "Sign In Again"),
            b => Assert.Equal(b.Content is "Sign In Again", b.IsEnabled));
    }

    /// <summary>The window expects an Application instance to resolve its resources through. The
    /// test host has none, so make one; it is never started.</summary>
    private static void EnsureApplication()
    {
        if (Application.Current is null)
        {
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
    }

    /// <summary>A reading with something in every row, so nothing in the panel is left undrawn.</summary>
    private static FlyoutViewModel BusyPanelViewModel()
    {
        var now = new DateTimeOffset(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);
        var vm = new FlyoutViewModel(() => now)
        {
            IsAuthenticated = true,
            LastSuccessfulFetch = now.AddMinutes(-2),
            AvailableUpdateVersion = "1.73",
        };

        var account = new Account
        {
            Email = "you@example.com",
            SessionKey = "sk",
            OrganizationId = "org-1",
            OrganizationName = "Personal",
        };
        var other = new Account
        {
            Email = "work@example.com",
            SessionKey = "sk",
            OrganizationId = "org-2",
            OrganizationName = "Acme",
        };

        vm.Accounts = new[] { account, other };
        vm.ActiveAccountId = account.Id;
        vm.LatestReading = new UsageReading(
            new UsageSnapshot
            {
                // Spending faster than the clock on both windows, so each dial carries all three
                // lines: the pace word, the run-out estimate, and the countdown. A comfortable
                // reading hides the run-out line, which is correct and proves less.
                SessionRemaining = 25,
                SessionResetDate = now.AddHours(3),
                SessionPercentWasRead = true,
                WeeklyRemaining = 30,
                WeeklyResetDate = now.AddDays(3),
                WeeklyPercentWasRead = true,
                ModelUsages = new[]
                {
                    new ModelUsage { DisplayName = "Opus", RemainingPercent = 12, ResetDate = now.AddDays(3) },
                    new ModelUsage { DisplayName = "Sonnet", RemainingPercent = 64, ResetDate = now.AddDays(3) },
                },
                Credits = new UsageCredits
                {
                    StateKind = CreditsStateKind.Enabled,
                    Spent = 12.5,
                    SpendPercent = 25,
                    SpendCurrency = "USD",
                    StateResetDate = now.AddDays(17),
                },
            },
            PlanRatio: null);

        return vm;
    }

    /// <summary>
    /// With no artifact directory set the spike writes nothing and still runs its assertion, so a
    /// local run never litters the working tree.
    /// </summary>
    [WpfFact]
    public void SavePng_WithoutArtifactDirectory_WritesNothing()
    {
        EnableHeadlessRendering();

        string? previous = Environment.GetEnvironmentVariable("CLAUDE_BATTERY_ICON_ARTIFACTS");
        Environment.SetEnvironmentVariable("CLAUDE_BATTERY_ICON_ARTIFACTS", null);
        try
        {
            var bitmap = RenderAtScale(BuildDial(SessionCardAt76Percent()), 1.0);
            SavePng(bitmap, "should-not-exist");
            Assert.False(File.Exists("should-not-exist.png"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_BATTERY_ICON_ARTIFACTS", previous);
        }
    }
}
