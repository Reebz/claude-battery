import AppKit
import SwiftUI
import Combine
import os

private let logger = Logger(
    subsystem: Bundle.main.bundleIdentifier ?? "com.claudebattery.app",
    category: "MenuBar"
)

/// Appearance names the menu-bar icon distinguishes between. Sub-variants
/// (e.g. `NSAppearanceNameAccessibilityHighContrastDarkAqua`) collapse onto
/// these via `bestMatch(from:)`.
private let menuBarAppearanceBuckets: [NSAppearance.Name] = [.darkAqua, .aqua]

@MainActor
class MenuBarController: NSObject {
    private let statusItem: NSStatusItem
    private let popover = NSPopover()
    private var cancellables = Set<AnyCancellable>()
    private let accountStore: AccountStore
    private let authManager: AuthManager
    private let usageService: UsageService
    private let updateChecker: UpdateChecker
    private var settingsWindowController: NSWindowController?
    /// Carries a guided manual sign-in request into the Settings window (issue #49).
    private let manualSignInGuide = ManualSignInGuide()
    private var appearanceObservation: NSKeyValueObservation?
    private var iconStyleObservation: NSKeyValueObservation?
    private var showSessionCountdownObservation: NSKeyValueObservation?
    private var wakeObserver: NSObjectProtocol?
    private var stalenessTimer: Timer?
    private var counterFlushTimer: Timer?

    /// Dedicated per-minute timer that re-renders the menu-bar icon so the composed countdown
    /// cell ticks down. Kept separate from `stalenessTimer` so its interval is independent.
    /// Started only while the countdown toggle is on. Its `updateIcon` re-render is gated to one
    /// render per countdown-string change by the IconSignature `countdown` field (issue #11 safe).
    private var countdownTimer: Timer?

    /// The popover's one minute clock (KD10, KTD10). Started in `popoverWillShow`, stopped in
    /// `popoverDidClose`, so it runs only while the popover is on screen. Its tick is observed by
    /// the three text-line views in the popover and by nothing else: it writes no published
    /// property on the services, no defaults, and never calls `updateIcon`.
    private let popoverClock = PopoverClock()

    @AppStorage("iconStyle") private var iconStyleRaw: String = IconStyle.dualHorizontal.rawValue

    /// Signature of the last successful render. Used by updateIcon to short-circuit
    /// when all inputs that determine the rendered output are unchanged.
    private var lastRenderedSignature: IconSignature?

    // Per-minute diagnostic counters. Flushed to os_log .notice by counterFlushTimer
    // so affected users in extended desktop mode can paste Console.app output into
    // issue #11. Three counters triangulate which path is driving CPU:
    //   - appearanceKVODispatched: bestMatch guard passed, Task dispatched.
    //     Low count + high CPU + high suppressed = loop driver is NOT the appearance
    //     KVO, so the guard+signature fix is masking the wrong path.
    //   - updateIconRendered: button.image was actually reassigned.
    //   - updateIconSuppressedBySignature: signature matched cached value, no render.
    private var appearanceKVODispatched: Int = 0
    private var updateIconRendered: Int = 0
    private var updateIconSuppressedBySignature: Int = 0

    private var isMenuBarDark: Bool {
        guard let button = statusItem.button else { return true }
        return button.effectiveAppearance.bestMatch(from: menuBarAppearanceBuckets) == .darkAqua
    }

    /// `statusBar` is the system's except in tests, which keep their icon out of the menu bar on screen.
    init(accountStore: AccountStore, authManager: AuthManager, usageService: UsageService, updateChecker: UpdateChecker,
         statusBar: NSStatusBar = .system) {
        self.accountStore = accountStore
        self.authManager = authManager
        self.usageService = usageService
        self.updateChecker = updateChecker

        statusItem = statusBar.statusItem(withLength: NSStatusItem.variableLength)

        super.init()

        setupButton()
        setupPopover()
        setupObservers()

        updateIcon(nil, isAuthenticated: accountStore.isAuthenticated)
    }

    // MARK: - Setup

    private func setupButton() {
        guard let button = statusItem.button else { return }
        button.sendAction(on: [.leftMouseUp, .rightMouseUp])
        button.action = #selector(handleClick)
        button.target = self
    }

    private func setupPopover() {
        popover.contentSize = NSSize(width: 300, height: 300)
        popover.behavior = .transient
        // The delegate hooks start and stop the minute clock on AppKit's show/close signals; SwiftUI
        // onAppear/onDisappear are not reliable for a hosting view that stays in the popover
        // between shows (KTD10 rule 3).
        popover.delegate = self
        popover.contentViewController = NSHostingController(
            rootView: UsagePopoverView(
                accountStore: accountStore,
                authManager: authManager,
                usageService: usageService,
                updateChecker: updateChecker,
                clock: popoverClock,
                onSignIn: { [weak self] in self?.authManager.presentLogin() },
                onOpenSettings: { [weak self] in
                    self?.popover.performClose(nil)
                    self?.showSettings()
                }
            )
        )
    }

    private func setupObservers() {
        // Combine pipeline with deduplication and throttle to prevent unnecessary icon re-renders.
        // Without these, every @Published write (even identical values) triggers updateIcon().
        usageService.$latestUsage
            .combineLatest(usageService.$consecutiveFailures, accountStore.$activeAccountId)
            .combineLatest(usageService.$pollError)
            .removeDuplicates { prev, next in
                prev.0.0 == next.0.0 && prev.0.1 == next.0.1 && prev.0.2 == next.0.2 && prev.1 == next.1
            }
            .throttle(for: .milliseconds(500), scheduler: RunLoop.main, latest: true)
            .receive(on: RunLoop.main)
            .sink { [weak self] combined, pollError in
                let (usage, _, activeId) = combined
                self?.updateIcon(usage, isAuthenticated: activeId != nil, pollError: pollError)
            }
            .store(in: &cancellables)

        // Targeted KVO on the iconStyle key only — replaces the global
        // UserDefaults.didChangeNotification which fired for EVERY defaults write
        // across the entire process (including SwiftUI @AppStorage), causing high CPU.
        // Dedup is handled inside updateIcon by the signature short-circuit.
        iconStyleObservation = UserDefaults.standard.observe(\.iconStyle, options: [.new]) { [weak self] _, _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
            }
        }

        // Targeted KVO on the countdown toggle key only (mirrors iconStyle, never a global
        // observer - the v1.46 CPU anti-pattern, KTD4). On change: start/stop the dedicated
        // timer and re-render the icon so the cell appears/disappears immediately.
        showSessionCountdownObservation = UserDefaults.standard.observe(\.showSessionCountdown, options: [.new]) { [weak self] _, _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.syncCountdownTimer()
                self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
            }
        }

        // KVO on the button's effectiveAppearance. The bestMatch dedup runs synchronously
        // on whatever thread AppKit fires the observation on (bestMatch on an immutable
        // NSAppearance is thread-safe per Apple docs), so suppressed fires never allocate
        // a @MainActor Task. Only real dark/light transitions reach the main actor.
        // See issue #11 — .name comparison leaks AccessibilityHighContrast sub-variants
        // whose names differ but whose brightness bucket is identical.
        appearanceObservation = statusItem.button?.observe(
            \.effectiveAppearance, options: [.new, .old]
        ) { [weak self] _, change in
            guard Self.shouldReactToAppearanceChange(old: change.oldValue, new: change.newValue) else { return }
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.appearanceKVODispatched += 1
                // The countdown cell is composed into button.image, so a normal updateIcon
                // re-render (different isMenuBarDark -> different signature) repaints the cell in
                // the new color too. No separate title-color refresh needed.
                self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
            }
        }

        // Invalidate the render-signature cache on wake. The button may have been
        // reset during sleep/wake display reconfiguration, so a matching signature
        // must not suppress the first post-wake render.
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.lastRenderedSignature = nil
                self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
            }
        }

        // 60-second staleness timer — isStale is a time-dependent computed property
        // not in the Combine pipeline. Without this timer, the icon won't transition
        // to the faded "stale" state when polling stalls during active use.
        stalenessTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
            }
        }
        stalenessTimer?.tolerance = 30

        // Per-minute counter flush, offset by 30 seconds from the staleness timer so
        // counter windows capture the staleness timer's work mid-window rather than
        // resetting at the same moment. Emits counts via os_log .notice so the values
        // survive in the persistent log store and can be retrieved from affected
        // users via `log show` or Console.app filtered by subsystem + category.
        counterFlushTimer = Timer(timeInterval: 60, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.flushCounters()
            }
        }
        counterFlushTimer?.tolerance = 30
        counterFlushTimer?.fireDate = Date(timeIntervalSinceNow: 30)
        if let counterFlushTimer { RunLoop.main.add(counterFlushTimer, forMode: .common) }

        // Initialize the countdown timer to the current toggle state. The icon itself is
        // rendered by the init updateIcon call (and subsequent re-renders carry the cell).
        syncCountdownTimer()
    }

    private func flushCounters() {
        logger.notice("counter=appearanceKVODispatched value=\(self.appearanceKVODispatched)")
        logger.notice("counter=updateIconRendered value=\(self.updateIconRendered)")
        logger.notice("counter=updateIconSuppressedBySignature value=\(self.updateIconSuppressedBySignature)")
        appearanceKVODispatched = 0
        updateIconRendered = 0
        updateIconSuppressedBySignature = 0
    }

    deinit {
        stalenessTimer?.invalidate()
        counterFlushTimer?.invalidate()
        countdownTimer?.invalidate()
        appearanceObservation?.invalidate()
        iconStyleObservation?.invalidate()
        showSessionCountdownObservation?.invalidate()
        if let wakeObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(wakeObserver)
        }
    }

    // MARK: - Click Handling

    @objc private func handleClick() {
        let event = NSApp.currentEvent
        // The live key state as well as the event's: macOS 27 sends a click with no modifier flags on it.
        let opensMenu = Self.clickOpensMenu(eventType: event?.type,
                                            modifiers: (event?.modifierFlags ?? []).union(NSEvent.modifierFlags),
                                            pressedMouseButtons: NSEvent.pressedMouseButtons)
        if opensMenu {
            showContextMenu()
        } else {
            togglePopover()
        }
    }

    /// Whether a press on the icon opens the menu instead of the popover: a right click, or a left click
    /// with Control held. The right button still being down covers a right click that macOS reports as an
    /// ordinary one. Control-Option is VoiceOver's own key pair, and VoiceOver, Voice Control and menu
    /// bar managers press the icon with no event at all, so both of those open the popover.
    nonisolated static func clickOpensMenu(eventType: NSEvent.EventType?, modifiers: NSEvent.ModifierFlags,
                                           pressedMouseButtons: Int) -> Bool {
        switch eventType {
        case .rightMouseDown, .rightMouseUp:
            return true
        case .leftMouseDown, .leftMouseUp:
            return pressedMouseButtons & 0b10 != 0
                || (modifiers.contains(.control) && !modifiers.contains(.option))
        default:
            return false
        }
    }

    private func togglePopover() {
        if popover.isShown {
            popover.performClose(nil)
        } else {
            showPopover()
        }
    }

    private func showPopover() {
        guard let button = statusItem.button else { return }
        NSApp.activate(ignoringOtherApps: true)
        Self.present(popover, relativeTo: button.bounds, of: button)
    }

    /// Shows the popover under the status item, makes its window key, and leaves no button focused.
    /// With macOS Keyboard navigation on, AppKit hands the first focusable control keyboard focus on
    /// every open: the one-account Add Account link, which then wore a blue focus ring every time
    /// the popover appeared (#53 follow-up). Clearing it on each open, here and again after makeKey,
    /// means focus only arrives when the user presses Tab, with a ring drawn at the current text
    /// size. The reused popover keeps its focus between opens, so the first open alone is not enough.
    static func present(_ popover: NSPopover, relativeTo rect: NSRect, of view: NSView) {
        popover.show(relativeTo: rect, of: view, preferredEdge: .minY)
        clearFocus(in: popover)
        DispatchQueue.main.async {
            popover.contentViewController?.view.window?.makeKey()
            clearFocus(in: popover)
        }
    }

    /// A text field being typed in keeps its focus, so a rename left open when the popover closed
    /// still takes typing when it reopens.
    private static func clearFocus(in popover: NSPopover) {
        guard let window = popover.contentViewController?.view.window,
              !(window.firstResponder is NSText) else { return }
        _ = window.makeFirstResponder(nil)
    }

    private func showContextMenu() {
        let menu = NSMenu()
        // Greyed version row first (#48). Its action is nil, so the target loop below skips it
        // and it stays inert; disabled explicitly so it never highlights. Omitted when the
        // bundle carries no version (the test host).
        if let versionTitle = Self.versionMenuTitle(AppVersion.marketing) {
            let versionItem = NSMenuItem(title: versionTitle, action: nil, keyEquivalent: "")
            versionItem.isEnabled = false
            menu.addItem(versionItem)
            menu.addItem(.separator())
        }
        menu.addItem(NSMenuItem(title: "Settings...", action: #selector(showSettings), keyEquivalent: ","))
        menu.addItem(.separator())
        menu.addItem(NSMenuItem(title: "Quit", action: #selector(quit), keyEquivalent: "q"))

        for item in menu.items where item.action != nil {
            item.target = self
        }

        menu.delegate = self
        statusItem.menu = menu
        if let button = statusItem.button {
            menu.popUp(positioning: nil, at: NSPoint(x: 0, y: button.bounds.height + 5), in: button)
        }
    }

    /// Open (or focus) Settings for a manual sign-in request from the sign-in window. An SSO
    /// request also guides Settings to the paste field (issue #49).
    func showManualSignIn(for reason: ManualSignInReason) {
        manualSignInGuide.request(reason)
        showSettings()
    }

    /// Open (or focus) the Settings window. Internal + `@objc` so it serves both the menu-item
    /// selector and `showManualSignIn(for:)`, which routes a stuck user from the login error overlay
    /// to the paste section (U5).
    @objc func showSettings() {
        if let wc = settingsWindowController {
            wc.window?.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }

        let settingsView = SettingsView(
            accountStore: accountStore,
            authManager: authManager,
            manualSignInGuide: manualSignInGuide,
            closeWindow: { [weak self] in
                self?.settingsWindowController?.close()
            }
        )
        let hostingController = NSHostingController(rootView: settingsView)
        let window = NSWindow(contentViewController: hostingController)
        window.title = "Claude Battery Settings"
        window.styleMask = [.titled, .closable]
        window.delegate = self

        // Position below the status item button
        if let button = statusItem.button, let buttonWindow = button.window {
            let buttonRect = button.convert(button.bounds, to: nil)
            let screenRect = buttonWindow.convertToScreen(buttonRect)
            let x = screenRect.midX - window.frame.width / 2
            let y = screenRect.minY - window.frame.height - 4
            window.setFrameOrigin(NSPoint(x: x, y: y))
        } else {
            window.center()
        }

        let controller = NSWindowController(window: window)
        settingsWindowController = controller
        controller.showWindow(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func quit() {
        NSApp.terminate(nil)
    }

    // MARK: - Icon Rendering

    private func updateIcon(_ usage: UsageData?, isAuthenticated: Bool, pollError: UsagePollError? = nil) {
        // If the button has disappeared, invalidate the cache so a returning button
        // starts from a clean state rather than inheriting a suppressed signature.
        guard let button = statusItem.button else {
            lastRenderedSignature = nil
            return
        }

        let isMenuBarDark = button.effectiveAppearance.bestMatch(from: menuBarAppearanceBuckets) == .darkAqua
        let style = IconStyle(rawValue: iconStyleRaw) ?? .dualHorizontal
        let render = Self.renderState(
            isAuthenticated: isAuthenticated,
            pollError: pollError,
            usage: usage,
            consecutiveFailures: usageService.consecutiveFailures,
            isStale: usageService.isStale
        )
        // Ahead of the signature check, because a first failure or a passing refusal changes the words
        // and not the icon.
        let words = Self.spokenStatus(render, pollError: pollError, consecutiveFailures: usageService.consecutiveFailures)
        if button.accessibilityLabel() != words { button.setAccessibilityLabel(words) }
        // Empty text when the toggle is off or there is nothing to count down. Folding it into the
        // signature is what makes the per-minute timer re-render exactly once per change of text
        // or tone (e.g. "32m" -> "31m") and never in a loop - same-cell fires short-circuit below.
        let countdown = Self.countdownCell(
            usage: usage,
            enabled: UserDefaults.standard.bool(forKey: MenuBarDefaults.showSessionCountdownKey),
            paceGradedAt: usageService.lastSuccessfulFetch
        )
        let signature = IconSignature(style: style, isMenuBarDark: isMenuBarDark, render: render, countdown: countdown)

        guard signature != lastRenderedSignature else {
            updateIconSuppressedBySignature += 1
            return
        }

        let color: NSColor = isMenuBarDark ? .white : .black
        let base = Self.makeImage(for: render, style: style, color: color)
        // The countdown cell only rides the battery render; status/auth glyphs stay bare.
        if case .battery = render, !countdown.text.isEmpty {
            button.image = Self.imageWithCountdownCell(countdown: countdown, batteryImage: base, color: color)
        } else {
            button.image = base
        }
        lastRenderedSignature = signature
        updateIconRendered += 1
    }

    /// What VoiceOver says for the menu bar icon: the numbers it draws, or why there are none. A named
    /// reason is spoken by the title its popover card has. The numbers round like the icon's digits.
    nonisolated static func spokenStatus(_ render: RenderState, pollError: UsagePollError?, consecutiveFailures: Int) -> String {
        func percentLeft(_ value: Double) -> String { "\(Int(value.rounded(.toNearestOrEven))) percent left" }
        var parts = ["Claude Battery"]
        switch render {
        case .unauthenticated:
            return "Claude Battery, signed out"
        case .battery(let usage):
            if usage.hasSessionLimit { parts.append("session \(percentLeft(usage.sessionDisplayRemaining))") }
            parts.append("weekly \(percentLeft(usage.weeklyRemaining))")
        case .statusNoReading:
            // Not "no limits": one model can still have a limit of its own.
            parts.append("no session or weekly limits reported")
        case .authFailed, .statusError, .statusStale, .statusLoading:
            if pollError == nil { parts.append(consecutiveFailures > 0 ? "unable to reach Claude" : "fetching usage") }
        }
        if let reason = pollError?.errorDescription { parts.append(reason) }
        return parts.joined(separator: ", ")
    }

    // internal for @testable access in IconStyleTests
    nonisolated static func makeImage(for render: RenderState, style: IconStyle, color: NSColor) -> NSImage {
        let renderer = style.renderer
        switch render {
        case .unauthenticated:
            return renderer.makeUnauthenticatedIcon(color: color)
        case .authFailed:
            return renderer.makeStatusIcon(text: "!", color: color, alpha: 0.5)
        case .battery(let usage):
            return renderer.makeBatteryIcon(usage: usage, color: color)
        case .statusNoReading:
            return renderer.makeStatusIcon(text: "--", color: color, alpha: 0.5)
        case .statusError:
            return renderer.makeStatusIcon(text: "!", color: color, alpha: 0.5)
        case .statusStale:
            return renderer.makeStatusIcon(text: "...", color: color, alpha: 0.5)
        case .statusLoading:
            return renderer.makeStatusIcon(text: "...", color: color, alpha: 1.0)
        }
    }

    // MARK: - Countdown Cell (composed into button.image; reverses the U7 title path)

    /// Pure mapping from usage + toggle to the countdown cell. With a 5-hour limit it is the 3-char
    /// `compactCountdown` for the session reset, drawn neutral, when enabled and a positive
    /// countdown exists. With no 5-hour limit it is the weekly run-out estimate (see
    /// `weeklyRunOutCell`). Otherwise `.none`. `nonisolated static` so it is reachable from tests
    /// and free of controller state, mirroring `renderState`.
    ///
    /// The cell ALWAYS clocks the 5h session, including while the weekly limit binds. Accepted
    /// consequence, decided deliberately: in that state the pill beside the cell shows
    /// `sessionDisplayRemaining`, i.e. the weekly quota, so the clock reaches zero and the number
    /// next to it does not move. Suppressing the cell there was tried and reverted - it removed
    /// the reset time in the state where users most want it. The popover still hides the dial's
    /// inner time arc for that same pairing (`suppressTimeArc:` in `UsagePopoverView.sessionCard`),
    /// so the two surfaces differ here on purpose; do not "restore parity" without re-deciding this.
    nonisolated static func countdownCell(usage: UsageData?, enabled: Bool, now: Date = Date(),
                                          paceGradedAt: Date? = nil) -> CountdownCell {
        guard enabled, let usage, usage.hasAnyReading else { return .none }
        guard usage.hasSessionLimit else {
            return weeklyRunOutCell(usage: usage, now: now, paceGradedAt: paceGradedAt ?? now)
        }
        guard let resetDate = usage.sessionResetDate,
              let text = CountdownFormat.compactCountdown(until: resetDate, now: now) else { return .none }
        return CountdownCell(text: text, tone: .neutral)
    }

    /// The run-out cell for an account with no 5-hour limit. It is exactly the run-out the
    /// popover's Weekly dial prints - same pace, same projection, same quantisation, dropped when it
    /// would not land before the reset - so the two surfaces can never disagree. No run-out line
    /// under the dial means no cell: on track, too early in the week to project, already empty, or
    /// no reset time. The tone follows the dial's pace word, red below the nearly-empty threshold
    /// whatever the pace, so a warning reads as a warning rather than as a reset timer.
    ///
    /// The pace is graded at `paceGradedAt`, the time of the last successful poll, because that is
    /// when the popover grades the Weekly dial's pace; only the durations follow the minute clock.
    /// Grading it on every tick instead lets the cell vanish or change colour up to a poll interval
    /// before the dial's pace word does, when the week sits right on a pace threshold.
    nonisolated static func weeklyRunOutCell(usage: UsageData, now: Date, paceGradedAt: Date) -> CountdownCell {
        let window = UsagePopoverView.weeklyWindow
        let pace = UsagePopoverView.paceStatus(remainingPercent: usage.weeklyRemaining,
                                               resetsAt: usage.weeklyResetDate, window: window, now: paceGradedAt)
        let lines = UsagePopoverView.dialLines(pace: pace, rawRemaining: usage.weeklyRemaining,
                                               resetsAt: usage.weeklyResetDate, window: window, now: now)
        guard let runOut = lines.runOutSeconds else { return .none }
        let tone: CountdownCell.Tone =
            usage.weeklyRemaining < UsageData.lowRemainingThreshold || pace == .danger ? .danger : .caution
        return CountdownCell(text: CountdownFormat.compactRunOut(seconds: runOut), tone: tone)
    }

    /// Title for the disabled first row of the right-click menu, "Claude Battery v1.70", or nil
    /// when there is no version to show (the row is then omitted). `nonisolated static` so it is
    /// reachable from tests like `countdownCell`.
    nonisolated static func versionMenuTitle(_ version: String?) -> String? {
        UsagePopoverView.versionLabel(version).map { "Claude Battery \($0)" }
    }

    /// Compose a leading rounded "tag cell" carrying the countdown onto the front of the
    /// battery image, matching the battery visual language: `[ 3h+ ] [75] [43]`. This renders
    /// INSIDE the icon image rather than as a floating `button.attributedTitle`, so the timer
    /// reads as part of the icon, adapts to light/dark with the rest of the render, and the
    /// IconSignature dedup (which now includes the countdown string) drives a single re-render
    /// per minute. The cell font is one weight lighter / a touch smaller than the heavy battery
    /// digits so the timer reads as secondary while staying in the same monospaced family.
    nonisolated static func imageWithCountdownCell(countdown cell: CountdownCell, batteryImage: NSImage,
                                                   color batteryColor: NSColor) -> NSImage {
        let countdown = cell.text
        // The cell takes its tone's colour; the battery beside it keeps the menu bar's own.
        let color: NSColor
        switch cell.tone {
        case .neutral: color = batteryColor
        case .caution: color = .systemOrange
        case .danger:  color = .systemRed
        }
        let font = NSFont.monospacedDigitSystemFont(ofSize: 9, weight: .semibold)
        // Canvas height derives from the battery image so a taller renderer (the 20x20
        // DualArcGaugeRenderer) is not clipped or pushed to a negative y in an 18-tall canvas.
        // Every cell/battery offset below already centers against iconHeight, so this one
        // constant keeps both aligned across all icon styles.
        let iconHeight = max(18, batteryImage.size.height)
        let cellHeight: CGFloat = 14
        let cornerRadius: CGFloat = 3
        let gap: CGFloat = 4
        let hPadding: CGFloat = 4

        let attrs: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: color]
        let text = countdown as NSString
        let textSize = text.size(withAttributes: attrs)
        let cellWidth = ceil(textSize.width) + hPadding * 2

        let batterySize = batteryImage.size
        let totalWidth = cellWidth + gap + batterySize.width

        let image = NSImage(size: NSSize(width: totalWidth, height: iconHeight), flipped: false) { _ in
            // Cell: rounded-rect outline matching the batteries (1.0pt stroke, cornerRadius 3,
            // height 14, vertically centered in the 18-tall canvas).
            let cellY = (iconHeight - cellHeight) / 2
            color.setStroke()
            let outline = NSBezierPath(
                roundedRect: NSRect(x: 0.5, y: cellY, width: cellWidth - 1, height: cellHeight),
                xRadius: cornerRadius,
                yRadius: cornerRadius
            )
            outline.lineWidth = 1.0
            outline.stroke()

            // Countdown text centered inside the cell.
            text.draw(
                at: NSPoint(x: (cellWidth - textSize.width) / 2, y: (iconHeight - textSize.height) / 2),
                withAttributes: attrs
            )

            // Battery image: [cell][gap][battery], full size, vertically aligned.
            batteryImage.draw(
                in: NSRect(x: cellWidth + gap, y: (iconHeight - batterySize.height) / 2,
                           width: batterySize.width, height: batterySize.height),
                from: .zero,
                operation: .sourceOver,
                fraction: 1.0
            )
            return true
        }
        image.isTemplate = false
        return image
    }

    /// Start the dedicated countdown timer when the toggle is on, invalidate it when off.
    /// Interval 60 with 30s tolerance (matching `stalenessTimer`) so the OS can coalesce
    /// wakes; added to `.common` mode so it fires while menus/tracking are active. The closure
    /// re-renders via `updateIcon` with a fresh countdown string. Issue #11 safety: the
    /// reassignment re-fires the effectiveAppearance KVO, but `shouldReactToAppearanceChange`
    /// drops same-brightness-bucket fires, and the IconSignature `countdown` field gates the
    /// render to exactly once per string change - so there is NO cascade, only ~1 render/min.
    private func syncCountdownTimer() {
        let enabled = UserDefaults.standard.bool(forKey: MenuBarDefaults.showSessionCountdownKey)
        if enabled {
            guard countdownTimer == nil else { return }
            let timer = Timer(timeInterval: 60, repeats: true) { [weak self] _ in
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.updateIcon(self.usageService.latestUsage, isAuthenticated: self.accountStore.isAuthenticated, pollError: self.usageService.pollError)
                }
            }
            timer.tolerance = 30
            countdownTimer = timer
            RunLoop.main.add(timer, forMode: .common)
        } else {
            countdownTimer?.invalidate()
            countdownTimer = nil
        }
    }
}

// MARK: - Popover minute clock (KD10, KTD10)

/// The one clock behind the popover's three text lines (each dial's pace word, run-out and reset
/// countdown, and the footer freshness line). `now` is the only thing it publishes; the leaf views
/// that draw those lines are its only observers, so a tick re-prints text and re-renders nothing
/// else. Owned by `MenuBarController`, which starts it when the popover is about to show and stops
/// it when the popover closes, so a closed popover has no timer at all. The same `Timer` pattern as
/// the controller's other clocks (weak self, main run loop, `.common` mode) with a tolerance of at
/// most 10 s so the OS can coalesce the wake.
@MainActor
final class PopoverClock: ObservableObject {
    @Published private(set) var now: Date
    private let interval: TimeInterval
    private var timer: Timer?

    var isRunning: Bool { timer != nil }

    init(interval: TimeInterval = 60, now: Date = Date()) {
        self.interval = interval
        self.now = now
    }

    /// Refreshes `now` at once (the popover must open on the current minute, not the minute it
    /// last closed on) and arms the timer if it is not already running. Idempotent.
    func start() {
        now = Date()
        guard timer == nil else { return }
        let timer = Timer(timeInterval: interval, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.now = Date()
            }
        }
        timer.tolerance = min(10, interval / 6)
        self.timer = timer
        RunLoop.main.add(timer, forMode: .common)
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    deinit {
        timer?.invalidate()
    }
}

// MARK: - Shared defaults keys

/// Single source of truth for menu-bar defaults keys, so the SwiftUI `@AppStorage` binding
/// (SettingsView) and the targeted-KVO `@objc dynamic` accessor below cannot drift.
enum MenuBarDefaults {
    static let showSessionCountdownKey = "showSessionCountdown"
}

// MARK: - UserDefaults KVO Support

extension UserDefaults {
    @objc dynamic var iconStyle: String? {
        string(forKey: "iconStyle")
    }

    @objc dynamic var showSessionCountdown: Bool {
        bool(forKey: MenuBarDefaults.showSessionCountdownKey)
    }
}

// MARK: - Render State & Signature

/// The rendered-output branch selected by updateIcon. The signature short-circuit
/// depends on this rather than raw inputs so that state changes which do not affect
/// the rendered NSImage (e.g. failure count churn while usage data is present)
/// do not trigger spurious re-renders.
enum RenderState: Equatable {
    case unauthenticated
    case authFailed        // "!" at alpha 0.5: a refusal only the user can clear
    case battery(UsageData)
    case statusNoReading   // "--" at alpha 0.5: Claude answered and reported no limits
    case statusError       // "!" at alpha 0.5
    case statusStale       // "..." at alpha 0.5
    case statusLoading     // "..." at alpha 1.0
}

/// Full cache key for the rendered menu-bar icon: render branch plus the two
/// rendering-context inputs (`style`, `isMenuBarDark`) that also determine the
/// visible output. When two `IconSignature` values compare equal, the produced
/// NSImage would be byte-identical and a re-render is wasted work.
struct IconSignature: Equatable {
    let style: IconStyle
    let isMenuBarDark: Bool
    let render: RenderState
    /// The composed countdown cell (empty text when off/none). Part of the signature so a
    /// per-minute countdown change re-renders the image exactly once - the dedup must observe
    /// the change, otherwise the new countdown would never paint. The tone is in here too: a
    /// run-out can go from Caution to Danger without its text changing.
    let countdown: CountdownCell
}

/// What the menu bar countdown cell shows: its text, empty when there is no cell, and the tone it is
/// drawn in. The session timer is always neutral; the weekly run-out on an account with no 5-hour
/// limit is tinted like the popover's pace word.
struct CountdownCell: Equatable {
    enum Tone: Equatable {
        case neutral
        case caution
        case danger
    }

    let text: String
    let tone: Tone

    static let none = CountdownCell(text: "", tone: .neutral)
}

extension MenuBarController {
    /// Pure mapping from updateIcon inputs to the render branch that will be drawn.
    /// Intentionally checks error (>=10 failures) before stale — 10+ failures is an
    /// error state regardless of staleness. This differs from the pre-refactor ordering
    /// where stale was checked first, but error-first is more correct semantically.
    nonisolated static func renderState(
        isAuthenticated: Bool,
        authFailed: Bool,
        usage: UsageData?,
        consecutiveFailures: Int,
        isStale: Bool
    ) -> RenderState {
        if !isAuthenticated { return .unauthenticated }
        if authFailed { return .authFailed }
        if let usage { return usage.hasAnyReading ? .battery(usage) : .statusNoReading }
        if consecutiveFailures >= 10 { return .statusError }
        if consecutiveFailures >= 3 && isStale { return .statusStale }
        return .statusLoading
    }

    /// The same mapping from the reason the last poll failed. Only a refusal that needs the user draws
    /// the mark of an expired session.
    nonisolated static func renderState(
        isAuthenticated: Bool,
        pollError: UsagePollError?,
        usage: UsageData?,
        consecutiveFailures: Int,
        isStale: Bool
    ) -> RenderState {
        renderState(isAuthenticated: isAuthenticated, authFailed: pollError?.needsUser ?? false, usage: usage,
                    consecutiveFailures: consecutiveFailures, isStale: isStale)
    }

    /// Decide whether an `effectiveAppearance` KVO fire represents a real light/dark
    /// transition worth re-rendering for. Collapses sub-variant `NSAppearance`
    /// instances (accessibility/high-contrast etc.) onto the two brightness
    /// buckets the icon cares about, and treats a nil `old` as an implicit change
    /// (the first fire during init has no prior value to compare against).
    /// Returns `false` when the fire should be dropped, `true` when the caller
    /// should proceed to render. Pure — safe to call from any thread, which is
    /// required because KVO observation closures on AppKit properties are not
    /// guaranteed to run on the main thread.
    nonisolated static func shouldReactToAppearanceChange(
        old: NSAppearance?,
        new: NSAppearance?
    ) -> Bool {
        guard let new else { return false }
        guard let old else { return true }
        let oldDark = old.bestMatch(from: menuBarAppearanceBuckets) == .darkAqua
        let newDark = new.bestMatch(from: menuBarAppearanceBuckets) == .darkAqua
        return oldDark != newDark
    }
}

// MARK: - NSMenuDelegate

extension MenuBarController: NSMenuDelegate {
    func menuDidClose(_ menu: NSMenu) {
        statusItem.menu = nil
    }
}

// MARK: - NSWindowDelegate

extension MenuBarController: NSWindowDelegate {
    func windowWillClose(_ notification: Notification) {
        settingsWindowController = nil
    }
}

// MARK: - NSPopoverDelegate (the minute clock's start and stop signals, KTD10)

extension MenuBarController: NSPopoverDelegate {
    func popoverWillShow(_ notification: Notification) {
        #if DEBUG
        // The trip-wire measures re-evaluations within one open, not the opens themselves.
        PopoverBodyCounters.reset()
        #endif
        popoverClock.start()
        usageService.retryIfFailing()
    }

    func popoverDidClose(_ notification: Notification) {
        popoverClock.stop()
    }
}
