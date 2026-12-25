using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using ClaudeBatteryWin.Icons;
using ClaudeBatteryWin.Models;
using Xunit;

namespace ClaudeBatteryWin.Tests;

/// <summary>
/// U9 tray-renderer tests: color thresholds at the 20/45 boundaries, the issue-#11 signature
/// short-circuit (suppressed-counter increments on a duplicate tuple), the compact countdown
/// saturation/floor, and the square-cell geometry (every branch renders size x size at 16/24/32,
/// the fill run grows with remaining percent). These exercise the renderer's pure surface
/// (<c>BatteryColor</c>, <c>CountdownCellText</c>), the cache (<c>Render</c> returning null +
/// <c>SuppressedCount</c>), and the bitmap dimensions; GDI+ runs on the Windows CI host.
///
/// <see cref="RenderAllStates_WritesArtifactsWhenRequested"/> doubles as the developer's only way to
/// SEE the icon without a Windows box: set <c>CLAUDE_BATTERY_ICON_ARTIFACTS</c> to a directory and
/// CI writes one PNG per style x state x theme x size plus an 8x nearest-neighbour upscale of each.
/// </summary>
public class IconRenderTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 19, 12, 0, 0, TimeSpan.Zero);

    private static readonly int[] CellSizes = { 16, 24, 32 };

    /// <summary>Every render branch, named, for the geometry theories and the artifact dump.</summary>
    private static IEnumerable<(string Name, TrayRenderState State)> AllStates()
    {
        yield return ("battery-100-100", new TrayRenderState.Battery(Snapshot(100, 100)));
        yield return ("battery-75-40", new TrayRenderState.Battery(Snapshot(75, 40)));
        yield return ("battery-44-19", new TrayRenderState.Battery(Snapshot(44, 19)));
        yield return ("battery-10-5", new TrayRenderState.Battery(Snapshot(10, 5)));
        yield return ("battery-0-0", new TrayRenderState.Battery(Snapshot(0, 0)));
        foreach (int weekly in new[] { 100, 40, 19, 5, 0 })
        {
            yield return ($"weekly-only-{weekly}", new TrayRenderState.Battery(WeeklyOnly(weekly)));
        }
        yield return ("nolimits", new TrayRenderState.NoPlanLimits());
        yield return ("unauthenticated", new TrayRenderState.Unauthenticated());
        yield return ("authfailed", new TrayRenderState.AuthFailed());
        yield return ("statuserror", new TrayRenderState.StatusError());
        yield return ("statusloading", new TrayRenderState.StatusLoading());
    }

    public static IEnumerable<object[]> StateNamesBySize()
    {
        foreach (int size in CellSizes)
        {
            foreach (var (name, _) in AllStates())
            {
                yield return new object[] { name, size };
            }
        }
    }

    private static TrayRenderState StateNamed(string name)
    {
        foreach (var (candidate, state) in AllStates())
        {
            if (candidate == name)
            {
                return state;
            }
        }
        throw new ArgumentOutOfRangeException(nameof(name), name, "unknown state name");
    }

    private static UsageSnapshot Snapshot(double session, double weekly, DateTimeOffset? sessionReset = null) =>
        new()
        {
            SessionRemaining = session,
            WeeklyRemaining = weekly,
            SessionResetDate = sessionReset
        };

    /// <summary>A reading of an account without a 5-hour limit.</summary>
    private static UsageSnapshot WeeklyOnly(double weekly) => Snapshot(100, weekly) with { HasSessionLimit = false };

    // --- Color thresholds: <20 red, <45 orange, else green (clamped 0-100) ---

    // --- The tray's colour rule: a base tint, and red when nearly empty (R38, KD9) ---

    [Theory]
    [InlineData(0)]
    [InlineData(19)]
    [InlineData(19.999)]
    [InlineData(-5)]      // clamps up to 0
    public void NearlyEmpty_IsRedOnEitherTaskbarTheme(double remaining)
    {
        Assert.Equal(Color.Red.ToArgb(), TrayPalette.Fill(remaining, Color.White).ToArgb());
        Assert.Equal(Color.Red.ToArgb(), TrayPalette.Fill(remaining, Color.Black).ToArgb());
    }

    [Theory]
    [InlineData(20)]      // exactly at the threshold is not below it
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(100)]
    [InlineData(150)]     // clamps down to 100
    public void AnythingElse_IsTheBaseTint(double remaining)
    {
        // No orange, no green: at sixteen pixels a three-colour scale is a coloured dot, not a
        // reading. The panel keeps its scale; the tray does not.
        Assert.Equal(Color.White.ToArgb(), TrayPalette.Fill(remaining, Color.White).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), TrayPalette.Fill(remaining, Color.Black).ToArgb());
    }

    [Fact]
    public void TheTwoSidesAreColouredIndependently()
    {
        // A spent week reads red while a fresh session stays the base tint.
        Assert.Equal(Color.Red.ToArgb(), TrayPalette.Fill(5, Color.White).ToArgb());
        Assert.Equal(Color.White.ToArgb(), TrayPalette.Fill(90, Color.White).ToArgb());
    }

    [Theory]
    [InlineData(ThemeBucket.Dark, 255, 255, 255)]
    [InlineData(ThemeBucket.Light, 0, 0, 0)]
    public void TheBaseTint_IsWhiteOnADarkTaskbarAndBlackOnALightOne(ThemeBucket theme, int r, int g, int b) =>
        Assert.Equal(Color.FromArgb(r, g, b).ToArgb(), TrayPalette.BaseTint(theme).ToArgb());

    // --- Signature short-circuit (issue #11 port) ---

    [Fact]
    public void Render_IdenticalStateThemeCountdown_DoesNotReRender_SuppressedCounterIncrements()
    {
        using var renderer = new StackedBarsRenderer();
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.NotNull(first);
        Assert.Equal(0, renderer.SuppressedCount);

        // Same (state, theme, countdown) tuple: no bitmap, suppressed counter increments.
        Bitmap? second = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.Null(second);
        Assert.Equal(1, renderer.SuppressedCount);

        Bitmap? third = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.Null(third);
        Assert.Equal(2, renderer.SuppressedCount);
    }

    [Fact]
    public void Render_ChangedCountdownString_OnBattery_IsSuppressed()
    {
        // The square icon draws no countdown cell, so a per-minute tick that changes only the
        // countdown string must NOT re-rasterize the battery: every such call is suppressed.
        using var renderer = new StackedBarsRenderer();
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, countdown: "32m");
        Assert.NotNull(first);

        Bitmap? next = renderer.Render(state, ThemeBucket.Dark, countdown: "31m");
        Assert.Null(next);
        Assert.Equal(1, renderer.SuppressedCount);

        Bitmap? cleared = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.Null(cleared);
        Assert.Equal(2, renderer.SuppressedCount);
    }

    [Fact]
    public void Render_ThemeFlip_ReRenders()
    {
        using var renderer = new StackedBarsRenderer();
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? dark = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.NotNull(dark);

        using Bitmap? light = renderer.Render(state, ThemeBucket.Light, countdown: "");
        Assert.NotNull(light);
        Assert.Equal(0, renderer.SuppressedCount);
    }

    [Fact]
    public void Render_SubPercentDriftBelowDrawnDigit_DoesNotReRender()
    {
        // 75.2 and 75.8 both render the digit "75"; the signature keys on the rounded percent, so
        // a drift that does not change a drawn digit is suppressed (matches the Mac Int() cast).
        using var renderer = new StackedBarsRenderer();

        using Bitmap? first = renderer.Render(
            new TrayRenderState.Battery(Snapshot(session: 75.2, weekly: 43.9)),
            ThemeBucket.Dark, countdown: "");
        Assert.NotNull(first);

        Bitmap? second = renderer.Render(
            new TrayRenderState.Battery(Snapshot(session: 75.8, weekly: 43.1)),
            ThemeBucket.Dark, countdown: "");
        Assert.Null(second);
        Assert.Equal(1, renderer.SuppressedCount);
    }

    [Fact]
    public void ResetSignature_ForcesNextRenderEvenWhenTupleUnchanged()
    {
        using var renderer = new StackedBarsRenderer();
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.NotNull(first);

        renderer.ResetSignature(); // wake/button-loss analog

        using Bitmap? afterReset = renderer.Render(state, ThemeBucket.Dark, countdown: "");
        Assert.NotNull(afterReset); // not suppressed despite the identical tuple
        Assert.Equal(0, renderer.SuppressedCount);
    }

    [Fact]
    public void Render_StatusBranches_Rasterize()
    {
        using var renderer = new StackedBarsRenderer();
        using Bitmap? unauth = renderer.Render(new TrayRenderState.Unauthenticated(), ThemeBucket.Dark, "");
        using Bitmap? authFailed = renderer.Render(new TrayRenderState.AuthFailed(), ThemeBucket.Dark, "");
        using Bitmap? error = renderer.Render(new TrayRenderState.StatusError(), ThemeBucket.Light, "");
        using Bitmap? loading = renderer.Render(new TrayRenderState.StatusLoading(), ThemeBucket.Dark, "");

        Assert.NotNull(unauth);
        Assert.NotNull(authFailed);
        Assert.NotNull(error);
        Assert.NotNull(loading);
    }

    [Fact]
    public void Render_NonBatteryStatesIgnoreCountdown_SuppressAcrossCountdownChange()
    {
        // R6 (U5): the countdown cell only rides the battery branch, so it must NOT be part of a
        // non-battery signature. A per-minute countdown tick on a status/auth glyph would otherwise
        // force a needless repaint every minute even though the drawn output is identical. Two
        // DIFFERENT countdown strings on the same non-battery state therefore produce equal
        // signatures -> the second render is suppressed (no repaint across the minute tick).
        TrayRenderState[] states =
        {
            new TrayRenderState.Unauthenticated(),
            new TrayRenderState.AuthFailed(),
            new TrayRenderState.StatusError(),
            new TrayRenderState.StatusLoading(),
        };

        foreach (var state in states)
        {
            using var renderer = new StackedBarsRenderer();
            using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, "5h+");
            Assert.NotNull(first);

            Bitmap? second = renderer.Render(state, ThemeBucket.Dark, "3h+");
            Assert.Null(second); // countdown ignored for non-battery -> identical signature -> suppressed
            Assert.Equal(1, renderer.SuppressedCount);
        }
    }

    [Fact]
    public void Render_SizeOnlyChange_ReRenders_ContrastToCountdown()
    {
        // The cell size (SM_CXSMICON, a DPI-scaling change) IS part of the signature: the same
        // state/theme/countdown at a new size must repaint, while (above) a countdown-only change on
        // the same battery state must not.
        using var renderer = new StackedBarsRenderer();
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? at16 = renderer.Render(state, ThemeBucket.Dark, "5h+", size: 16);
        Assert.NotNull(at16);

        using Bitmap? at24 = renderer.Render(state, ThemeBucket.Dark, "5h+", size: 24);
        Assert.NotNull(at24); // a scaling change repaints
        Assert.Equal(24, at24!.Width);
        Assert.Equal(0, renderer.SuppressedCount);

        Bitmap? held = renderer.Render(state, ThemeBucket.Dark, "3h+", size: 24);
        Assert.Null(held); // same size, countdown-only change -> suppressed
        Assert.Equal(1, renderer.SuppressedCount);
    }

    // --- Square cell geometry ---

    [Theory]
    [MemberData(nameof(StateNamesBySize))]
    public void Render_EveryBranch_IsSquareAtTheRequestedCellSize(string stateName, int size)
    {
        // The Windows notification area draws each icon into a square SM_CXSMICON cell and stretches
        // whatever it gets; a non-square bitmap is squashed, so every branch must be size x size.
        foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
        {
            using var renderer = new StackedBarsRenderer();
            using Bitmap? bitmap = renderer.Render(StateNamed(stateName), theme, "", size);
            Assert.NotNull(bitmap);
            Assert.Equal(size, bitmap!.Width);
            Assert.Equal(size, bitmap.Height);
        }
    }

    [Fact]
    public void Render_DefaultSize_Is16()
    {
        using var renderer = new StackedBarsRenderer();
        using Bitmap? bitmap = renderer.Render(new TrayRenderState.Battery(Snapshot(50, 50)), ThemeBucket.Dark, "");
        Assert.NotNull(bitmap);
        Assert.Equal(16, bitmap!.Width);
        Assert.Equal(16, bitmap.Height);
    }

    [Fact]
    public void Render_TopBarFillRun_GrowsWithSessionRemaining()
    {
        // At 32 px the session bar is the top bar; count the painted pixels along its middle row.
        // Counted by opacity rather than by colour: since the Mac tray rule landed, the fill is the
        // same tint as the outline above twenty percent, so a colour test would see nothing.
        const int size = 32;
        int run0 = TopBarPaintedRun(Snapshot(session: 0, weekly: 50), size);
        int run25 = TopBarPaintedRun(Snapshot(session: 25, weekly: 50), size);
        int run75 = TopBarPaintedRun(Snapshot(session: 75, weekly: 50), size);

        Assert.True(run25 > run0, $"25% ({run25}) painted no more than an empty bar ({run0})");
        Assert.True(run75 > run25, $"75% run ({run75}) is not longer than 25% run ({run25})");
    }

    [Fact]
    public void Render_ZeroRemaining_PaintsNoFillOnTopBar()
    {
        // Halfway along the bar is inside the interior, well clear of the outline and the nub, so a
        // painted pixel there can only be fill. Both readings carry a live week: a spent week forces
        // the session number to zero (the exhausted-week rule), which would prove nothing here.
        Assert.False(TopBarMidpointIsPainted(Snapshot(session: 0, weekly: 50), 32));
        Assert.True(TopBarMidpointIsPainted(Snapshot(session: 75, weekly: 50), 32));
    }

    private static Bitmap RenderTopBar(UsageSnapshot usage, int size)
    {
        using var renderer = new StackedBarsRenderer(); // fresh: the signature cache must not suppress
        Bitmap? bitmap = renderer.Render(new TrayRenderState.Battery(usage), ThemeBucket.Dark, "", size);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    /// <summary>The middle row of the top bar: y = round(0.08 * size) + round(0.36 * size) / 2.</summary>
    private static int TopBarRow(int size) =>
        (int)Math.Round(size * 0.08) + (int)Math.Round(size * 0.36) / 2;

    private static int TopBarPaintedRun(UsageSnapshot usage, int size)
    {
        using Bitmap bitmap = RenderTopBar(usage, size);
        int row = TopBarRow(size);

        int painted = 0;
        for (int x = 0; x < size; x++)
        {
            if (bitmap.GetPixel(x, row).A > 127)
            {
                painted++;
            }
        }
        return painted;
    }

    private static bool TopBarMidpointIsPainted(UsageSnapshot usage, int size)
    {
        using Bitmap bitmap = RenderTopBar(usage, size);
        return bitmap.GetPixel(size / 2, TopBarRow(size)).A > 127;
    }

    // --- Icon artifacts for CI (the developer has no Windows box; this is how the icon is seen) ---

    [Fact]
    public void RenderAllStates_WritesArtifactsWhenRequested()
    {
        string? dir = Environment.GetEnvironmentVariable("CLAUDE_BATTERY_ICON_ARTIFACTS");
        bool write = !string.IsNullOrEmpty(dir);
        if (write)
        {
            Directory.CreateDirectory(dir!);
        }

        foreach (var style in new[] { TrayIconStyle.StackedBars, TrayIconStyle.DualArcGauge })
        {
            string styleName = style == TrayIconStyle.DualArcGauge ? "arcs" : "bars";
            foreach (int size in CellSizes)
            {
                foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
                {
                    foreach (var (name, state) in AllStates())
                    {
                        using var renderer = TrayIconStyles.Create(style); // fresh per state: no cache suppression
                        using Bitmap? bitmap = renderer.Render(state, theme, "", size);
                        Assert.NotNull(bitmap);
                        Assert.Equal(size, bitmap!.Width);
                        Assert.Equal(size, bitmap.Height);

                        if (!write)
                        {
                            continue;
                        }

                        string themeName = theme.ToString().ToLowerInvariant();
                        string stem = $"icon-{styleName}-{name}-{themeName}-{size}";
                        bitmap.Save(Path.Combine(dir!, stem + ".png"), ImageFormat.Png);

                        // The upscale sits on the taskbar colour the theme bucket targets, because a
                        // light outline on a transparent PNG is invisible in an image viewer.
                        using Bitmap upscaled = UpscaleNearest(bitmap, factor: 8, TaskbarColorFor(theme));
                        upscaled.Save(Path.Combine(dir!, stem + "-x8.png"), ImageFormat.Png);
                    }
                }
            }
        }
    }

    /// <summary>The stock Windows 11 taskbar colour for each theme bucket, for artifact backgrounds.</summary>
    private static Color TaskbarColorFor(ThemeBucket theme) =>
        theme == ThemeBucket.Dark ? Color.FromArgb(0x20, 0x20, 0x20) : Color.FromArgb(0xF3, 0xF3, 0xF3);

    /// <summary>Blocky nearest-neighbour upscale so a 16 px icon is readable in a PR artifact.</summary>
    private static Bitmap UpscaleNearest(Bitmap source, int factor, Color background)
    {
        var scaled = new Bitmap(source.Width * factor, source.Height * factor, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(scaled);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.Clear(background);
        g.DrawImage(source, new Rectangle(0, 0, scaled.Width, scaled.Height));
        return scaled;
    }

    // --- Compact countdown saturation / floor ---

    [Fact]
    public void CompactCountdown_SaturatesTo9hPlusAtOrAbove10Hours()
    {
        Assert.Equal("9h+", CountdownFormat.CompactCountdown(Now.AddHours(10), Now));
        Assert.Equal("9h+", CountdownFormat.CompactCountdown(Now.AddHours(23), Now));
        Assert.Equal("9h+", CountdownFormat.CompactCountdown(Now.AddDays(2), Now));
    }

    [Fact]
    public void CompactCountdown_NineHourBandIsNhPlus()
    {
        Assert.Equal("9h+", CountdownFormat.CompactCountdown(Now.AddHours(9).AddMinutes(59), Now));
        Assert.Equal("4h+", CountdownFormat.CompactCountdown(Now.AddHours(4).AddMinutes(30), Now));
        Assert.Equal("1h+", CountdownFormat.CompactCountdown(Now.AddHours(1), Now));
    }

    [Fact]
    public void CompactCountdown_MinuteBandIsNm()
    {
        Assert.Equal("59m", CountdownFormat.CompactCountdown(Now.AddMinutes(59).AddSeconds(59), Now));
        Assert.Equal("32m", CountdownFormat.CompactCountdown(Now.AddMinutes(32), Now));
        Assert.Equal("1m", CountdownFormat.CompactCountdown(Now.AddMinutes(1), Now));
    }

    [Fact]
    public void CompactCountdown_UnderOneMinuteIsLessThan1m()
    {
        Assert.Equal("<1m", CountdownFormat.CompactCountdown(Now.AddSeconds(59), Now));
        Assert.Equal("<1m", CountdownFormat.CompactCountdown(Now.AddSeconds(1), Now));
    }

    [Fact]
    public void CompactCountdown_NeverExceedsThreeCharacters()
    {
        foreach (var offset in new[]
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(59), TimeSpan.FromHours(9),
            TimeSpan.FromHours(10), TimeSpan.FromDays(7)
        })
        {
            string? s = CountdownFormat.CompactCountdown(Now + offset, Now);
            Assert.NotNull(s);
            Assert.True(s!.Length <= 3, $"'{s}' exceeds 3 chars");
        }
    }

    [Fact]
    public void CompactCountdown_NonPositiveOrNonFinite_ReturnsNull()
    {
        Assert.Null(CountdownFormat.CompactCountdown(Now, Now));            // exactly now
        Assert.Null(CountdownFormat.CompactCountdown(Now.AddSeconds(-1), Now)); // past
    }

    [Fact]
    public void CountdownCellText_OffOrNoResetDate_IsEmpty()
    {
        // Toggle off -> "" even with a reset date.
        Assert.Equal("", StackedBarsRenderer.CountdownCellText(
            Snapshot(50, 50, Now.AddMinutes(30)), enabled: false, Now));
        // No reset date -> "".
        Assert.Equal("", StackedBarsRenderer.CountdownCellText(
            Snapshot(50, 50, sessionReset: null), enabled: true, Now));
        // Null usage -> "".
        Assert.Equal("", StackedBarsRenderer.CountdownCellText(usage: null, enabled: true, Now));
    }

    [Fact]
    public void CountdownCellText_EnabledWithFutureReset_IsCompactString()
    {
        Assert.Equal("30m", StackedBarsRenderer.CountdownCellText(
            Snapshot(50, 50, Now.AddMinutes(30)), enabled: true, Now));
        Assert.Equal("9h+", StackedBarsRenderer.CountdownCellText(
            Snapshot(50, 50, Now.AddHours(12)), enabled: true, Now));
    }

    [Fact]
    public void CountdownCellText_EnabledButPastReset_IsEmpty()
    {
        // A past reset date yields no countdown -> "" (so the cell disappears), not a crash.
        Assert.Equal("", StackedBarsRenderer.CountdownCellText(
            Snapshot(50, 50, Now.AddMinutes(-5)), enabled: true, Now));
    }

    // --- The second style: two concentric arcs (R39, KD11) ---

    public static IEnumerable<object[]> BothStyles() =>
        new[] { new object[] { TrayIconStyle.StackedBars }, new object[] { TrayIconStyle.DualArcGauge } };

    public static IEnumerable<object[]> BothStylesBySize()
    {
        foreach (int size in CellSizes)
        {
            yield return new object[] { TrayIconStyle.StackedBars, size };
            yield return new object[] { TrayIconStyle.DualArcGauge, size };
        }
    }

    [Theory]
    [MemberData(nameof(BothStylesBySize))]
    public void EveryStyle_IsSquareAtTheRequestedCellSize(TrayIconStyle style, int size)
    {
        foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
        {
            foreach (var (_, state) in AllStates())
            {
                using var renderer = TrayIconStyles.Create(style);
                using Bitmap? bitmap = renderer.Render(state, theme, "", size);
                Assert.NotNull(bitmap);
                Assert.Equal(size, bitmap!.Width);
                Assert.Equal(size, bitmap.Height);
            }
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void DualArcGauge_DrawsTheWeekOutsideTheSessionAndLeavesAGapAtTheBottom(int size)
    {
        // A full week and an empty session: the outer ring is painted, the inner one is only its
        // faint track, and the bottom of both is bare so a full ring is not an empty one.
        using var renderer = new DualArcGaugeRenderer();
        using Bitmap? bitmap = renderer.Render(
            new TrayRenderState.Battery(Snapshot(session: 0, weekly: 100)), ThemeBucket.Dark, "", size);
        Assert.NotNull(bitmap);

        int centre = size / 2;
        int outer = (int)Math.Round(size * (8f / 20f));
        int inner = (int)Math.Round(size * (5f / 20f));

        // Straight up from the centre crosses the outer ring, then the inner one.
        Color onOuter = bitmap!.GetPixel(centre, centre - outer);
        Color onInner = bitmap.GetPixel(centre, centre - inner);
        Assert.True(onOuter.A > 127, $"outer ring not painted at {size}px (alpha {onOuter.A})");
        Assert.True(onOuter.A > onInner.A, "the filled week should be more solid than the empty session");

        // Straight down is the gap: nothing on either radius.
        Assert.True(bitmap.GetPixel(centre, centre + outer).A < 40, "the gap at the bottom is painted");
        Assert.True(bitmap.GetPixel(centre, centre + inner).A < 40, "the gap at the bottom is painted");
    }

    [Theory]
    [InlineData(16, ThemeBucket.Dark)]
    [InlineData(16, ThemeBucket.Light)]
    [InlineData(24, ThemeBucket.Dark)]
    [InlineData(32, ThemeBucket.Light)]
    public void DualArcGauge_StatusStatesAreToldApart(int size, ThemeBucket theme)
    {
        // Every status state used to draw the same two faint rings, so an expired session gave no
        // cue in the tray. They now carry the Mac's glyphs: "!" faded for auth failed and error,
        // "..." for loading, none for signed out.
        string Hash(TrayRenderState state)
        {
            using var renderer = new DualArcGaugeRenderer(); // fresh: the signature cache must not suppress
            using Bitmap? bitmap = renderer.Render(state, theme, "", size);
            Assert.NotNull(bitmap);
            return PixelHash(bitmap!);
        }

        string unauth = Hash(new TrayRenderState.Unauthenticated());
        string authFailed = Hash(new TrayRenderState.AuthFailed());
        string error = Hash(new TrayRenderState.StatusError());
        string loading = Hash(new TrayRenderState.StatusLoading());

        // The ones that need the user's attention differ from the ones that do not.
        Assert.NotEqual(unauth, authFailed);
        Assert.NotEqual(loading, authFailed);
        Assert.NotEqual(unauth, error);
        Assert.NotEqual(loading, error);

        Assert.NotEqual(unauth, loading);
    }

    [Theory]
    [MemberData(nameof(BothStyles))]
    public void EveryStyle_SuppressesAnIdenticalRenderAndRedrawsAfterAResetSignature(TrayIconStyle style)
    {
        using var renderer = TrayIconStyles.Create(style);
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, "");
        Assert.NotNull(first);

        Assert.Null(renderer.Render(state, ThemeBucket.Dark, ""));
        Assert.Equal(1, renderer.SuppressedCount);

        renderer.ResetSignature();
        using Bitmap? forced = renderer.Render(state, ThemeBucket.Dark, "");
        Assert.NotNull(forced);
        Assert.Equal(1, renderer.SuppressedCount);
    }

    [Fact]
    public void NeitherStyleDrawsTheCountdown_SoACountdownTickRepaintsNothing()
    {
        // Both square styles leave the numbers to the tooltip, so the per-minute tick that changes
        // only the countdown string must not rasterize anything.
        foreach (var style in new[] { TrayIconStyle.StackedBars, TrayIconStyle.DualArcGauge })
        {
            using var renderer = TrayIconStyles.Create(style);
            var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

            using Bitmap? first = renderer.Render(state, ThemeBucket.Dark, "32m");
            Assert.NotNull(first);

            Assert.Null(renderer.Render(state, ThemeBucket.Dark, "31m"));
            Assert.Equal(1, renderer.SuppressedCount);
        }
    }

    // --- Only the limits Claude reports, and red when one is used up ---
    // Only Windows CI can draw these pictures, so each message says what was found in them.

    [Theory]
    [MemberData(nameof(BothStylesBySize))]
    public void NothingLeft_IsRed_AndAnIconWithoutAReadingNeverIs(TrayIconStyle style, int size)
    {
        // An empty side has no fill to turn red, so its outline or ring does. In the arcs style a
        // used-up week was the same picture as signed out.
        string[] empty = { "battery-0-0", "weekly-only-0" };
        string[] neutral =
        {
            "unauthenticated", "authfailed", "statuserror", "statusloading", "nolimits",
            "battery-75-40", "weekly-only-40",
        };

        foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
        {
            foreach (string name in empty.Concat(neutral))
            {
                using Bitmap bitmap = Draw(style, StateNamed(name), theme, size);
                bool expected = empty.Contains(name);
                Assert.True(
                    Pixels(bitmap).Any(p => IsRed(p.Color)) == expected,
                    $"{style}, {size} px, {theme} taskbar: {name} should {(expected ? "" : "not ")}hold red. "
                        + $"Found {Describe(bitmap)}.");
            }
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void StackedBars_WithoutAFiveHourLimit_DrawsOneBarInTheMiddle(int size)
    {
        // Halfway across the cell, a full bar is one unbroken run of painted rows.
        List<(int First, int Last)> Bars(UsageSnapshot usage)
        {
            using Bitmap bitmap = Draw(TrayIconStyle.StackedBars, new TrayRenderState.Battery(usage), ThemeBucket.Dark, size);
            var bars = new List<(int First, int Last)>();
            foreach (int y in Pixels(bitmap).Where(p => p.X == size / 2 && p.Color.A > 0).Select(p => p.Y))
            {
                if (bars.Count > 0 && bars[^1].Last == y - 1)
                {
                    bars[^1] = (bars[^1].First, y);
                }
                else
                {
                    bars.Add((y, y));
                }
            }
            return bars;
        }

        var both = Bars(Snapshot(100, 100));
        var alone = Bars(WeeklyOnly(100));
        string found = $"{size} px: rows {string.Join(", ", both)} with a session, {string.Join(", ", alone)} without";

        Assert.True(both.Count == 2 && alone.Count == 1, "expected two bars, then one. " + found);
        Assert.True(
            alone[0].Last - alone[0].First == both[1].Last - both[1].First,
            "the week should keep the height of its bar. " + found);
        // Half a pixel, because GDI+ draws everything that much low.
        Assert.True(
            Math.Abs((alone[0].First + alone[0].Last) / 2.0 - (size - 1) / 2.0) <= 0.5,
            "the bar should be in the middle. " + found);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void DualArcGauge_WithoutAFiveHourLimit_LeavesTheInnerRingOut(int size)
    {
        // Everything up to the middle of where the inner ring goes, which the outer one never reaches.
        int PaintedInside(Bitmap bitmap) => Pixels(bitmap).Count(p =>
            p.Color.A > 0 && Math.Sqrt(Math.Pow(p.X - size / 2, 2) + Math.Pow(p.Y - size / 2, 2)) <= size * 5 / 20.0);

        using Bitmap both = Draw(
            TrayIconStyle.DualArcGauge, new TrayRenderState.Battery(Snapshot(100, 100)), ThemeBucket.Dark, size);
        using Bitmap alone = Draw(
            TrayIconStyle.DualArcGauge, new TrayRenderState.Battery(WeeklyOnly(100)), ThemeBucket.Dark, size);
        Color onOuter = alone.GetPixel(size / 2, size / 2 - (int)Math.Round(size * 8 / 20.0));
        string found = $"{size} px: {PaintedInside(both)} painted inside with a session, {PaintedInside(alone)} without, "
            + $"outer ring opacity {onOuter.A}. Without it: {Describe(alone)}";

        Assert.True(PaintedInside(both) > 0, "the session ring is not where this test looks for it. " + found);
        Assert.True(PaintedInside(alone) == 0, "something is drawn where the session ring was. " + found);
        Assert.True(onOuter.A > 127, "the weekly ring is missing. " + found);
    }

    [Theory]
    [MemberData(nameof(BothStylesBySize))]
    public void NoLimits_CanBeToldFromTheOtherIcons(TrayIconStyle style, int size)
    {
        foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
        {
            using Bitmap noLimits = Draw(style, new TrayRenderState.NoPlanLimits(), theme, size);
            using Bitmap signedOut = Draw(style, new TrayRenderState.Unauthenticated(), theme, size);

            // The "-": a solid block in the middle, twice as wide as high at least. As text it was three
            // faint pixels in a 16 px cell.
            Color ink = theme == ThemeBucket.Dark ? Color.White : Color.Black;
            var dash = Pixels(noLimits).Zip(Pixels(signedOut))
                .Where(p => p.First.Color != p.Second.Color).Select(p => p.First).ToList();
            Assert.True(dash.Count > 0, $"{style}, {size} px, {theme} taskbar: nothing tells it from signed out.");
            int left = dash.Min(p => p.X), right = dash.Max(p => p.X), top = dash.Min(p => p.Y), bottom = dash.Max(p => p.Y);
            int width = right - left + 1, height = bottom - top + 1;
            string found = $"{style}, {size} px, {theme} taskbar: {dash.Count} pixels in columns {left}-{right} and rows "
                + $"{top}-{bottom}, faintest {dash.Min(p => p.Color.A)}.";
            Assert.True(
                dash.Count == width * height && dash.All(p => p.Color.ToArgb() == ink.ToArgb()),
                "the dash should be one solid block in the colour of the icon. " + found);
            Assert.True(
                width >= size * 5 / 16 && width <= size / 2 && height >= size / 8 && width >= 2 * height,
                "the dash is too small to read, or not a dash. " + found);
            Assert.True(
                Math.Abs(left + right - (size - 1)) <= 2 && Math.Abs(top + bottom - (size - 1)) <= 2,
                "the dash should be in the middle. " + found);

            foreach (string other in new[] { "unauthenticated", "statusloading", "authfailed", "weekly-only-0" })
            {
                using Bitmap bitmap = Draw(style, StateNamed(other), theme, size);
                int different = Pixels(noLimits).Zip(Pixels(bitmap))
                    .Count(p => Math.Abs(p.First.Color.A - p.Second.Color.A) > 60 || IsRed(p.Second.Color));
                Assert.True(
                    different >= 8,
                    $"{style}, {size} px, {theme} taskbar: only {different} pixels differ clearly from {other}. "
                        + $"No limits: {Describe(noLimits)}. {other}: {Describe(bitmap)}.");
            }
        }
    }

    [Theory]
    [MemberData(nameof(BothStylesBySize))]
    public void AFailure_ShowsAMarkThatCanBeRead(TrayIconStyle style, int size)
    {
        foreach (ThemeBucket theme in new[] { ThemeBucket.Light, ThemeBucket.Dark })
        {
            foreach (string failure in new[] { "authfailed", "statuserror" })
            {
                using Bitmap bitmap = Draw(style, StateNamed(failure), theme, size);

                // The "!": in the two middle columns, a stem, a gap and a dot, in the full colour. As text at
                // half strength it was a grey line one pixel wide.
                int ink = (theme == ThemeBucket.Dark ? Color.White : Color.Black).ToArgb();
                var rows = Enumerable.Range(0, size)
                    .Where(y => bitmap.GetPixel(size / 2 - 1, y).ToArgb() == ink && bitmap.GetPixel(size / 2, y).ToArgb() == ink)
                    .ToList();
                string found = $"{style}, {size} px, {theme} taskbar, {failure}: full colour in rows {string.Join(' ', rows)}.";
                Assert.True(rows.Count >= size / 4, "the mark is too small to read. " + found);

                var gaps = rows.Zip(rows.Skip(1)).Where(p => p.Second > p.First + 1).ToList();
                Assert.True(gaps.Count == 1, "the mark should be a stem and a dot. " + found);
                int stem = gaps[0].First - rows[0] + 1, dot = rows[^1] - gaps[0].Second + 1;
                Assert.True(stem >= 2 * dot, "the dot should be under the stem, and smaller. " + found);
                Assert.True(Math.Abs(rows[0] + rows[^1] - (size - 1)) <= 2, "the mark should be in the middle. " + found);
            }
        }
    }

    [Theory]
    [MemberData(nameof(BothStyles))]
    public void LosingTheFiveHourLimit_RedrawsTheIcon_EvenWithEqualNumbers(TrayIconStyle style)
    {
        using var renderer = TrayIconStyles.Create(style);
        using Bitmap? pro = renderer.Render(new TrayRenderState.Battery(Snapshot(100, 60)), ThemeBucket.Dark, "");
        using Bitmap? ultra = renderer.Render(new TrayRenderState.Battery(WeeklyOnly(60)), ThemeBucket.Dark, "");

        Assert.NotNull(pro);
        Assert.NotNull(ultra);
        Assert.NotEqual(PixelHash(pro!), PixelHash(ultra!));
        Assert.Null(renderer.Render(new TrayRenderState.Battery(WeeklyOnly(60)), ThemeBucket.Dark, ""));
    }

    private static Bitmap Draw(TrayIconStyle style, TrayRenderState state, ThemeBucket theme, int size)
    {
        using var renderer = TrayIconStyles.Create(style); // fresh: the signature cache must not suppress
        Bitmap? bitmap = renderer.Render(state, theme, "", size);
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    private static IEnumerable<(int X, int Y, Color Color)> Pixels(Bitmap bitmap)
    {
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                yield return (x, y, bitmap.GetPixel(x, y));
            }
        }
    }

    /// <summary>Red at any opacity. Everything else in an icon is white, black or grey.</summary>
    private static bool IsRed(Color px) => px.A > 0 && px.R > 128 && px.G < 96 && px.B < 96;

    /// <summary>What is in a picture, for the message of a test that failed.</summary>
    private static string Describe(Bitmap bitmap)
    {
        var painted = Pixels(bitmap).Where(p => p.Color.A > 0).ToList();
        if (painted.Count == 0)
        {
            return "an empty picture";
        }

        return $"{painted.Count} painted pixels in columns {painted.Min(p => p.X)}-{painted.Max(p => p.X)} and rows "
            + $"{painted.Min(p => p.Y)}-{painted.Max(p => p.Y)}, {painted.Count(p => IsRed(p.Color))} of them red, "
            + $"highest opacity {painted.Max(p => p.Color.A)}";
    }

    // --- Choosing a style (R39) ---

    [Fact]
    public void AStoredStyleName_RoundTripsAndAnUnknownOneFallsBackToTheBars()
    {
        Assert.Equal(TrayIconStyle.StackedBars, TrayIconStyles.Parse(TrayIconStyles.StackedBarsName));
        Assert.Equal(TrayIconStyle.DualArcGauge, TrayIconStyles.Parse(TrayIconStyles.DualArcGaugeName));
        Assert.Equal(TrayIconStyle.StackedBars, TrayIconStyles.Parse("Something Else"));
        Assert.Equal(TrayIconStyle.StackedBars, TrayIconStyles.Parse(null));
        Assert.Equal(new[] { "Stacked Bars", "Dual Arc Gauge" }, TrayIconStyles.AllNames);
    }

    [Fact]
    public void SwitchingStyle_ChangesWhatIsDrawnAndTheFirstPaintAfterTheSwitchIsNotSuppressed()
    {
        using var host = new TrayIconRendererHost(TrayIconStyle.StackedBars);
        var state = new TrayRenderState.Battery(Snapshot(session: 75, weekly: 43));

        using Bitmap? bars = host.Render(state, ThemeBucket.Dark, "");
        Assert.NotNull(bars);
        Assert.Null(host.Render(state, ThemeBucket.Dark, "")); // settled on the old style

        Assert.True(host.SetStyle(TrayIconStyle.DualArcGauge));
        Assert.Equal(TrayIconStyle.DualArcGauge, host.Style);

        using Bitmap? arcs = host.Render(state, ThemeBucket.Dark, "");
        Assert.NotNull(arcs); // the identical state must still repaint, in the new style
        Assert.Equal(0, host.SuppressedCount); // a fresh renderer, so nothing carried over

        // The two styles really do draw different pictures.
        Assert.NotEqual(PixelHash(bars!), PixelHash(arcs!));
    }

    [Fact]
    public void SettingTheSameStyleAgain_ChangesNothing()
    {
        using var host = new TrayIconRendererHost(TrayIconStyle.DualArcGauge);
        var before = host.Current;

        Assert.False(host.SetStyle(TrayIconStyle.DualArcGauge));
        Assert.Same(before, host.Current);
    }

    [Fact]
    public void TheStoredStyleSurvivesARestart()
    {
        string path = Path.Combine(Path.GetTempPath(), "cbw-iconstyle", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            var settings = new ClaudeBatteryWin.Services.AppSettings(path);
            Assert.Equal(TrayIconStyle.StackedBars, settings.IconStyle); // the beta's style is the default

            var changes = 0;
            settings.Changed += (_, _) => changes++;
            settings.IconStyle = TrayIconStyle.DualArcGauge;
            Assert.Equal(1, changes);

            Assert.Equal(TrayIconStyle.DualArcGauge, new ClaudeBatteryWin.Services.AppSettings(path).IconStyle);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static string PixelHash(Bitmap bitmap)
    {
        var bytes = new List<byte>(bitmap.Width * bitmap.Height * 4);
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                Color px = bitmap.GetPixel(x, y);
                bytes.Add(px.A);
                bytes.Add(px.R);
                bytes.Add(px.G);
                bytes.Add(px.B);
            }
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.ToArray()));
    }
}
