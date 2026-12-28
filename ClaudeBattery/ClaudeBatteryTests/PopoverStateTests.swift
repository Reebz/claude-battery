import Combine
import SwiftUI
import WebKit
import XCTest
@testable import ClaudeBattery

/// Hosts the real popover over real stores and a mock network, and reads back what a person would find
/// on it through the accessibility tree. The view sits in a window that is never shown. This catches a
/// missing row or button, and misses spacing.
@MainActor
final class PopoverStateTests: XCTestCase {
    private let suiteName = "test.PopoverState.\(UUID().uuidString)"
    private var http: MockHTTPSession!
    private var store: AccountStore!
    private var auth: AuthManager!
    private var usage: UsageService!
    private var window: NSWindow!
    private var view: NSView!
    private var accountSwitches: AnyCancellable?
    private var signIns = 0
    /// What a sign-in button also does, for a test that has a sign-in window of its own.
    private var signIn: (() -> Void)?
    private var settingsOpened = 0
    /// Set while a request is held back, so a test can look at the popover meanwhile.
    private var heldRequest: CheckedContinuation<Void, Never>?

    override func setUp() {
        super.setUp()
        buildAccessibilityTree(true)
    }

    override func tearDown() {
        buildAccessibilityTree(false)
        usage?.stopPolling()
        accountSwitches = nil
        window?.close()
        window = nil
        ClaudeAPI.clearClaudeCookies()
        UserDefaults.standard.removePersistentDomain(forName: suiteName)
        super.tearDown()
    }

    // MARK: - Harness

    /// SwiftUI builds the tree only while something like VoiceOver says it is reading.
    private func buildAccessibilityTree(_ on: Bool) {
        NSApp.accessibilitySetValue(on, forAttribute: NSAccessibility.Attribute(rawValue: "AXEnhancedUserInterface"))
    }

    private static let threeAccounts = ["work@example.com", "home@example.com", "third@example.com"]

    /// A fresh open of the popover, with the first account active, on the app delegate's own wiring.
    private func openPopover(_ emails: [String] = threeAccounts, capabilities: [String] = ["claude_max", "chat"],
                             clock: PopoverClock? = nil) {
        // The Debug trip-wire counts evaluations within one open.
        PopoverBodyCounters.reset()
        let storage = StorageService(defaults: UserDefaults(suiteName: suiteName)!, prefix: "cb_")
        storage.saveAccounts(emails.enumerated().map { index, email in
            Account(email: email, sessionKey: "fake", organizationId: "org-\(index)", capabilities: capabilities)
        })
        http = MockHTTPSession()
        http.responseData = Self.reading
        http.urlOverrides["prepaid/credits"] = (Data(), 404)
        store = AccountStore(storage: storage)
        auth = AuthManager(storage: storage, accountStore: store, session: http)
        usage = UsageService(storage: storage, accountStore: store, session: http)
        usage.onAuthFailure = { [weak self] in self?.usage.stopPolling() }
        accountSwitches = store.$activeAccountId.dropFirst().receive(on: RunLoop.main)
            .sink { [weak self] activeId in
                if activeId != nil { self?.usage.switchAccount() } else { self?.usage.stopPolling() }
            }

        view = NSHostingView(rootView: UsagePopoverView(
            accountStore: store, authManager: auth, usageService: usage,
            updateChecker: UpdateChecker(session: http), clock: clock ?? PopoverClock(),
            onSignIn: { [weak self] in
                self?.signIns += 1
                self?.signIn?()
            },
            onOpenSettings: { [weak self] in self?.settingsOpened += 1 }))
        window = NSWindow(contentRect: NSRect(x: -6000, y: -6000, width: 300, height: 900),
                          styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = view
    }

    private static let reading: Data = {
        let format = ISO8601DateFormatter()
        let session = format.string(from: Date().addingTimeInterval(9_000))
        let weekly = format.string(from: Date().addingTimeInterval(300_000))
        return Data("""
        {"limits":[{"kind":"session","percent":40,"resets_at":"\(session)"},
                   {"kind":"weekly_all","percent":37,"resets_at":"\(weekly)"}]}
        """.utf8)
    }()

    private static let expired = Data(#"{"error":{"details":{"error_code":"account_session_invalid"}}}"#.utf8)

    private func answer(_ status: Int, _ body: Data = Data(), headers: [String: String]? = nil) {
        http.responseStatusCode = status
        http.responseData = body
        http.responseHeaders = headers
    }

    /// SwiftUI's nodes answer the accessibility messages without declaring the protocol, hence `AnyObject`.
    private func find(under node: AnyObject? = nil, _ matches: (AnyObject) -> Bool) -> AnyObject? {
        guard let node = node ?? view else { return nil }
        if matches(node) { return node }
        for child in (node.accessibilityChildren?() ?? nil) ?? [] {
            if let hit = find(under: child as AnyObject, matches) { return hit }
        }
        return nil
    }

    private func text(_ node: AnyObject) -> String {
        let label = (node.accessibilityLabel?() ?? nil) ?? ""
        let value: (() -> Any?)? = node.accessibilityValue
        return label.isEmpty ? value?() as? String ?? "" : label
    }

    /// Everything the popover says now, top to bottom.
    private var texts: [String] {
        var found: [String] = []
        _ = find { node in
            found.append(text(node))
            return false
        }
        return found.filter { !$0.isEmpty }
    }

    private func element(_ label: String) -> AnyObject? {
        find { text($0) == label }
    }

    /// SwiftUI draws a change on a later run-loop turn, so give it time to appear.
    private func eventually(_ condition: () -> Bool) async -> Bool {
        let deadline = Date().addingTimeInterval(5)
        while Date() < deadline {
            view.layoutSubtreeIfNeeded()
            if condition() { return true }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        return false
    }

    private func assertShows(_ label: String, _ context: String = "", line: UInt = #line) async {
        let shown = await eventually { texts.contains(label) }
        XCTAssertTrue(shown, "\(context) \"\(label)\" is missing: \(texts)", line: line)
    }

    /// For the two controls SwiftUI still draws with AppKit: a text field and a spinner.
    private func subview<V: NSView>(_ type: V.Type, in view: NSView) -> V? {
        view as? V ?? view.subviews.lazy.compactMap { self.subview(type, in: $0) }.first
    }

    private func press(_ label: String, line: UInt = #line) {
        XCTAssertTrue(element(label)?.accessibilityPerformPress?() ?? false, "cannot press \"\(label)\": \(texts)", line: line)
    }

    private var showsNumbers: Bool { texts.contains { $0.hasPrefix("Weekly 63 percent left") } }

    private func assertShowsNumbers(_ context: String = "", line: UInt = #line) async {
        let shown = await eventually { showsNumbers }
        XCTAssertTrue(shown, "\(context) the numbers are missing: \(texts)", line: line)
    }

    private func assertOffersEveryAccountAndSettings(_ context: String, line: UInt = #line) {
        XCTAssertEqual(texts.filter(Self.threeAccounts.contains), Self.threeAccounts, "\(context): \(texts)", line: line)
        XCTAssertTrue(texts.contains("Settings"), "\(context): \(texts)", line: line)
    }

    // MARK: - Which state wins

    func testContentState_aSignInComesFirst_thenAReading_thenAReason_thenTheFailureCount() throws {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        let numbers = UsageData(from: try decoder.decode(UsageResponse.self, from: Self.reading))
        func state(_ login: LoginState = .idle, signedIn: Bool = true, usage: UsageData? = nil,
                   error: UsagePollError? = nil, failures: Int = 0) -> UsagePopoverView.ContentState {
            UsagePopoverView.contentState(loginState: login, isAuthenticated: signedIn, usage: usage,
                                          pollError: error, consecutiveFailures: failures)
        }
        XCTAssertEqual(state(.signingIn, usage: numbers, error: .regionUnavailable, failures: 1), .signingIn)
        XCTAssertEqual(state(.error("no"), usage: numbers), .signInError("no"))
        XCTAssertEqual(state(.signingIn, signedIn: false), .signingIn, "a first sign-in")
        XCTAssertEqual(state(.error("no"), signedIn: false), .signInError("no"), "a first sign-in")
        XCTAssertEqual(state(signedIn: false, usage: numbers), .signedOut, "the removed account's numbers are still in memory")
        XCTAssertEqual(state(usage: numbers), .usage(numbers, refusal: nil))
        XCTAssertEqual(state(usage: numbers, error: .connectionBlocked, failures: 2), .usage(numbers, refusal: .connectionBlocked))
        XCTAssertEqual(state(error: .noPlanUsage, failures: 12), .refused(.noPlanUsage))
        XCTAssertEqual(state(failures: 1), .unreachable(failures: 1))
        XCTAssertEqual(state(), .loading)
    }

    // MARK: - The account list and Settings

    func testExpiredActiveAccount_offersTheOtherAccounts_andSwitchingShowsTheirNumbers() async {
        openPopover()
        http.urlOverrides["organizations/org-0/usage"] = (Self.expired, 401)
        await usage.pollUsage()
        await assertShows("Session expired")
        XCTAssertTrue(texts.contains("Sign In Again"), "\(texts)")
        assertOffersEveryAccountAndSettings("expired")

        press("home@example.com")
        await assertShowsNumbers("healthy account:")
        XCTAssertEqual(store.activeAccount?.email, "home@example.com")
        XCTAssertFalse(texts.contains("Session expired"), "\(texts)")

        press("work@example.com")
        await assertShows("Session expired", "back on the expired account:")
        assertOffersEveryAccountAndSettings("expired again")
    }

    func testAccountListAndSettings_showWithNumbersAndWithoutThem() async {
        openPopover()
        await assertShows("Fetching usage...")
        assertOffersEveryAccountAndSettings("loading")

        answer(500)
        await usage.pollUsage()
        await assertShows("Unable to reach Claude")
        assertOffersEveryAccountAndSettings("unreachable")

        answer(200, Self.reading)
        await usage.pollUsage()
        await assertShowsNumbers()
        assertOffersEveryAccountAndSettings("usage")
        press("Settings")
        XCTAssertEqual(settingsOpened, 1)
    }

    /// Switching rewrites the cookies the sign-in is using.
    func testAccountListAndSettings_hideDuringASignInAndOnItsError() async {
        openPopover()
        auth.loginState = .signingIn
        await assertShows("Signing in...")
        XCTAssertEqual(texts.filter { Self.threeAccounts.contains($0) || $0 == "Settings" }, [])

        auth.loginState = .error("Connection error. Please try again.")
        await assertShows("Connection error. Please try again.")
        XCTAssertEqual(texts.filter { Self.threeAccounts.contains($0) || $0 == "Settings" }, [])

        auth.loginState = .idle
        await assertShows("Fetching usage...")
        assertOffersEveryAccountAndSettings("after the sign-in")
    }

    func testSignInError_tryAgainLoadsTheSignInPageOnce() async {
        openPopover()
        let login = LoadRecordingWebView(frame: .zero, configuration: WKWebViewConfiguration())
        auth.loginWebView = login
        auth.loginWindowController = NSWindowController(window: nil)
        signIn = auth.presentLogin
        auth.loginState = .error("Connection error. Please try again.")
        await assertShows("Try Again")

        press("Try Again")

        XCTAssertEqual(signIns, 1)
        XCTAssertEqual(login.loads.map { $0.url?.absoluteString }, ["https://claude.ai/login"])
        await assertShows("Fetching usage...", "after the retry:")
    }

    func testSignedOut_offersSignInAndSettings() async {
        openPopover([])
        await assertShows("Sign In")
        press("Sign In")
        XCTAssertEqual(signIns, 1)
        press("Settings")
        XCTAssertEqual(settingsOpened, 1)
    }

    /// Removing the last account only stops polling, so its last reading's date is still in memory.
    func testRemovingTheOnlyAccount_dropsTheAgeOfItsNumbers() async {
        openPopover(["work@example.com"])
        await usage.pollUsage()
        await assertShowsNumbers()
        XCTAssertTrue(texts.contains { $0.hasPrefix("Usage updated") }, "\(texts)")

        store.removeAccount(store.accounts[0].id)
        await assertShows("Sign In")
        XCTAssertFalse(texts.contains { $0.hasPrefix("Usage updated") }, "\(texts)")
    }

    /// A lone account needs no list to switch in. The link to add a second one stays with the numbers.
    func testOneAccount_showsNoList_andTheAddLinkOnlyWithTheNumbers() async {
        openPopover(["work@example.com"])
        await usage.pollUsage()
        await assertShowsNumbers()
        XCTAssertTrue(texts.contains("Add another account"), "\(texts)")
        XCTAssertFalse(texts.contains("work@example.com"), "\(texts)")

        answer(401)
        await usage.pollUsage()
        await assertShows("Session expired")
        XCTAssertFalse(texts.contains("Add another account"), "\(texts)")
        XCTAssertFalse(texts.contains("work@example.com"), "\(texts)")
        XCTAssertTrue(texts.contains("Settings"), "\(texts)")
    }

    func testOpenRename_survivesThePollThatFindsTheSessionExpired() async throws {
        openPopover()
        await usage.pollUsage()
        await assertShowsNumbers()
        let rename = try XCTUnwrap(element("home@example.com")?.accessibilityCustomActions?()?.first)
        XCTAssertTrue(rename.handler?() ?? false)
        let opened = await eventually { subview(NSTextField.self, in: view) != nil }
        XCTAssertTrue(opened)

        answer(401)
        await usage.pollUsage()
        await assertShows("Session expired")
        XCTAssertEqual(subview(NSTextField.self, in: view)?.stringValue, "home@example.com", "the open rename field is gone")
    }

    // MARK: - The Debug trip-wire

    /// Runs `change` with its request held back, so the footer is drawn once without a date and once
    /// with the new one.
    private func changeAccount(line: UInt = #line, _ change: () -> Void) async {
        http.beforeAnswer = { [weak self] _ in await withCheckedContinuation { self?.heldRequest = $0 } }
        change()
        await assertShows("Fetching usage...", line: line)
        let sent = await eventually { heldRequest != nil }
        XCTAssertTrue(sent, line: line)
        http.beforeAnswer = nil
        heldRequest?.resume()
        heldRequest = nil
        await assertShowsNumbers(line: line)
    }

    /// The trip-wire ends the app, so these pass by finishing.
    func testTripWire_allowsAMinuteTickRightAfterASwitch() async {
        // Ahead of the real time, so the tick shows as a change in the footer.
        let clock = PopoverClock(now: Date().addingTimeInterval(600))
        openPopover(clock: clock)
        await usage.pollUsage()
        await assertShowsNumbers()

        await changeAccount { press("home@example.com") }
        XCTAssertFalse(texts.contains { $0.hasPrefix("Usage updated just now") }, "\(texts)")
        clock.start()
        clock.stop()
        let ticked = await eventually { texts.contains { $0.hasPrefix("Usage updated just now") } }
        XCTAssertTrue(ticked, "\(texts)")
    }

    func testTripWire_allowsTwoQuickRemovals() async {
        openPopover()
        await usage.pollUsage()
        await assertShowsNumbers()
        // The popover has been up for a while.
        PopoverBodyCounters.reset()

        await changeAccount { store.removeAccount(store.accounts[0].id) }
        await changeAccount { store.removeAccount(store.accounts[0].id) }
        XCTAssertEqual(store.activeAccount?.email, "third@example.com")
    }

    // MARK: - Refusals

    private struct Refusal {
        let status: Int
        var body = Data()
        var headers: [String: String]?
        var capabilities = ["claude_max", "chat"]
        let title: String
        let advice: String
        let buttons: [String]
        let keepsTheNumbers: Bool
    }

    private static let refusals = [
        Refusal(status: 401, title: "Session expired", advice: "Please sign in again to continue.",
                buttons: ["Sign In Again"], keepsTheNumbers: false),
        Refusal(status: 404, body: Data(#"{"error":{"type":"not_found_error"}}"#.utf8),
                title: "This sign-in can no longer see this organization",
                advice: "Sign in again if you still belong to it, or remove this account in Settings.",
                buttons: ["Sign In Again"], keepsTheNumbers: false),
        Refusal(status: 403, body: Data(#"{"error":{"details":{"error_code":"region_unavailable"}}}"#.utf8),
                title: "Claude isn't available in your region", advice: "Check your VPN. Retrying automatically.",
                buttons: ["Retry Now"], keepsTheNumbers: true),
        Refusal(status: 403, headers: ["cf-mitigated": "challenge"], title: "Claude is blocking this connection",
                advice: "This can happen on a VPN or shared network. Retrying automatically.",
                buttons: ["Retry Now", "Sign In Again"], keepsTheNumbers: true),
        Refusal(status: 403, capabilities: ["api"], title: "This organization has no plan usage",
                advice: "It is an API organization. Sign in with your Pro or Max account, or remove this one in Settings.",
                buttons: ["Sign In Again"], keepsTheNumbers: true),
    ]

    private func assertCard(_ refusal: Refusal, _ context: String, line: UInt = #line) async {
        await assertShows(refusal.title, context, line: line)
        XCTAssertTrue(texts.contains(refusal.advice), "\(context): \(texts)", line: line)
        XCTAssertEqual(texts.filter { ["Retry Now", "Sign In Again"].contains($0) }, refusal.buttons,
                       "\(context): \(texts)", line: line)
        assertOffersEveryAccountAndSettings(context, line: line)
    }

    func testEveryRefusal_withNoReading_showsItsCardAlone() async {
        for refusal in Self.refusals {
            openPopover(capabilities: refusal.capabilities)
            answer(refusal.status, refusal.body, headers: refusal.headers)
            await usage.pollUsage()
            await assertCard(refusal, "\(refusal.title), no reading")
            XCTAssertFalse(showsNumbers, "\(refusal.title): \(texts)")
        }
    }

    func testEveryRefusal_afterAReading_showsItsCardAboveTheNumbersThatAreKept() async throws {
        for refusal in Self.refusals {
            openPopover(capabilities: refusal.capabilities)
            await usage.pollUsage()
            await assertShowsNumbers(refusal.title)
            answer(refusal.status, refusal.body, headers: refusal.headers)
            await usage.pollUsage()
            await assertCard(refusal, "\(refusal.title), after a reading")
            XCTAssertEqual(showsNumbers, refusal.keepsTheNumbers, "\(refusal.title): \(texts)")
            if refusal.keepsTheNumbers {
                let card = try XCTUnwrap(texts.firstIndex(of: refusal.title))
                let numbers = try XCTUnwrap(texts.firstIndex { $0.hasPrefix("Session 60 percent left") })
                XCTAssertLessThan(card, numbers, "\(refusal.title): \(texts)")
            }
        }
    }

    // MARK: - An answer with no limits in it

    private static let noLimits = "Claude is not reporting usage limits for this account."

    func testNoLimitsReported_showsTheCardInsteadOfTheDials_andKeepsCreditsAccountsAndFooter() async {
        openPopover()
        answer(200, Data("""
        {"five_hour":null,"seven_day":null,"limits":null,
         "spend":{"enabled":true,"percent":40,"used":{"amount_minor":1200,"currency":"USD","exponent":2}}}
        """.utf8))
        await usage.pollUsage()
        await assertShows(Self.noLimits)
        XCTAssertEqual(texts.filter { $0.hasPrefix("Session") || $0.hasPrefix("Weekly") }, [], "a dial is still there")
        XCTAssertTrue(texts.contains("Credits"), "\(texts)")
        XCTAssertTrue(texts.contains { $0.hasSuffix("40% used") }, "\(texts)")
        XCTAssertTrue(texts.contains { $0.hasPrefix("Usage updated") }, "\(texts)")
        assertOffersEveryAccountAndSettings("no limits")

        answer(200, Self.reading)
        await usage.pollUsage()
        await assertShowsNumbers("limits are back:")
        XCTAssertFalse(texts.contains(Self.noLimits), "\(texts)")
    }

    /// The Models card starts with the weekly value, which here nobody reported.
    func testOnlyAModelLimitReported_showsItAlone() async {
        openPopover()
        answer(200, Data(#"{"limits":[{"kind":"weekly_scoped","percent":97,"scope":{"model":{"display_name":"Sonnet"}}}]}"#.utf8))
        await usage.pollUsage()
        await assertShows("Sonnet")
        XCTAssertFalse(texts.contains("All Models"), "an invented 100%: \(texts)")
        XCTAssertFalse(texts.contains(Self.noLimits), "one limit is reported: \(texts)")
        XCTAssertEqual(texts.filter { $0.hasPrefix("Session") || $0.hasPrefix("Weekly") }, [], "a dial is still there")
    }

    // MARK: - Height

    /// The popover opens on one state and changes to another. A state that settles for less height than
    /// it needs is drawn over the account list.
    func testEveryChangeFromLoading_growsThePopoverToFit() async {
        for (name, status, body) in [("unreachable", 500, Data()), ("expired", 401, Data()),
                                     ("not visible", 404, Self.refusals[1].body), ("region", 403, Self.refusals[2].body)] {
            openPopover()
            await assertShows("Fetching usage...", name)
            answer(status, body)
            await usage.pollUsage()
            let changed = await eventually { !texts.contains("Fetching usage...") }
            XCTAssertTrue(changed, name)
            let fits = await eventually { view.frame.height.rounded(.up) >= view.fittingSize.height.rounded(.down) }
            XCTAssertTrue(fits, "\(name): \(view.frame.height) high, needs \(view.fittingSize.height)")
        }
    }

    // MARK: - A first request that fails

    func testFirstFailedPoll_saysSo_andRetryNowBringsTheNumbers() async {
        openPopover()
        answer(500)
        await usage.pollUsage()
        await assertShows("Unable to reach Claude")
        XCTAssertTrue(texts.contains("Check your connection. Retrying automatically."), "\(texts)")
        XCTAssertFalse(texts.contains("Fetching usage..."), "nothing is being fetched between polls: \(texts)")

        answer(200, Self.reading)
        press("Retry Now")
        await assertShowsNumbers("after the retry:")
    }

    func testTenthFailedPoll_alsoMentionsAnAppUpdate() async {
        openPopover()
        http.responseError = URLError(.timedOut)
        for _ in 1...9 { await usage.pollUsage() }
        await assertShows("Check your connection. Retrying automatically.")
        await usage.pollUsage()
        await assertShows("Check your connection, or look for an app update. Retrying automatically.")
        XCTAssertTrue(texts.contains("Retry Now"), "\(texts)")
    }

    /// Offline a request takes up to a minute to fail, and a second press would start that wait again.
    func testRetryNow_isDisabledWithASpinnerWhileItsRequestRuns_onEveryCard() async throws {
        for (name, body, readingFirst) in [("unreachable", Data(), false),
                                           ("region, alone", Self.refusals[2].body, false),
                                           ("region, above the numbers", Self.refusals[2].body, true)] {
            openPopover()
            if readingFirst { await usage.pollUsage() }
            answer(body.isEmpty ? 500 : 403, body)
            await usage.pollUsage()
            await assertShows("Retry Now", name)
            XCTAssertEqual(retryIsEnabled, true, name)
            XCTAssertNil(subview(NSProgressIndicator.self, in: view), name)

            http.beforeAnswer = { [weak self] _ in await withCheckedContinuation { self?.heldRequest = $0 } }
            press("Retry Now")
            let disabled = await eventually { heldRequest != nil && retryIsEnabled == false }
            XCTAssertTrue(disabled, "\(name): Retry Now can be pressed while its request is out: \(texts)")
            XCTAssertNotNil(subview(NSProgressIndicator.self, in: view), name)
            let sent = http.capturedRequests.count
            _ = find { text($0).contains("Retry Now") }?.accessibilityPerformPress?()
            try await Task.sleep(nanoseconds: 50_000_000)
            XCTAssertEqual(http.capturedRequests.count, sent, "\(name): the second press started another request")

            http.beforeAnswer = nil
            heldRequest?.resume()
            heldRequest = nil
            let enabled = await eventually { retryIsEnabled == true }
            XCTAssertTrue(enabled, "\(name): the request failed again and Retry Now stayed disabled")
            usage.stopPolling()
        }
    }

    private var retryIsEnabled: Bool? {
        find { text($0).contains("Retry Now") }?.isAccessibilityEnabled?()
    }
}
