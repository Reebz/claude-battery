import Combine
import XCTest
import WebKit
@testable import ClaudeBattery

final class AuthManagerTests: XCTestCase {
    private var suiteName: String!
    private var defaults: UserDefaults!
    private var mockSession: MockHTTPSession!
    /// Temp directory of the injected `DiagnosticsLogger` (blocked-navigation record tests).
    private var diagDir: URL?
    /// What `makePolling` connected, kept for the length of the test.
    private var connections: [AnyCancellable] = []

    override func setUp() {
        super.setUp()
        suiteName = "test.AuthManager.\(UUID().uuidString)"
        defaults = UserDefaults(suiteName: suiteName)!
        mockSession = MockHTTPSession()
        // Manual-sign-in tests prime the process-wide shared cookie jar via activateCookies;
        // start every test from a clean jar so there is no cross-test order dependency.
        ClaudeAPI.clearClaudeCookies()
    }

    override func tearDown() {
        connections = []
        ClaudeAPI.clearClaudeCookies()
        UserDefaults.standard.removePersistentDomain(forName: suiteName)
        defaults = nil
        suiteName = nil
        mockSession = nil
        if let diagDir {
            try? FileManager.default.removeItem(at: diagDir)
            self.diagDir = nil
        }
        super.tearDown()
    }

    // MARK: - Helpers

    @MainActor
    private func makeAuthManager() -> AuthManager {
        let storage = StorageService(defaults: defaults, prefix: "cb_")
        let accountStore = AccountStore(storage: storage)
        let auth = AuthManager(storage: storage, accountStore: accountStore, session: mockSession)
        // Never the real browser. A test that expects a page there sets its own.
        auth.openInBrowser = { XCTFail("opened in the browser: \($0)") }
        return auth
    }

    /// Create an HTTPCookie with the given properties, defaulting to a valid session cookie.
    private func makeCookie(
        name: String = "sessionKey",
        value: String = "sk-test-value",
        domain: String = "claude.ai",
        path: String = "/",
        isSecure: Bool = true
    ) -> HTTPCookie {
        var properties: [HTTPCookiePropertyKey: Any] = [
            .name: name,
            .value: value,
            .domain: domain,
            .path: path,
        ]
        if isSecure {
            properties[.secure] = "TRUE"
        }
        return HTTPCookie(properties: properties)!
    }

    /// Poll `condition` on the main actor until it is true or `timeout` elapses. Returns whether
    /// the condition was met, so a timeout is a legible failure rather than a silent fall-through
    /// into a downstream assertion. Used for capture paths that hop through async store reads.
    @discardableResult
    @MainActor
    private func waitUntil(timeout: TimeInterval = 5, _ condition: () -> Bool) async -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition(), Date() < deadline {
            try? await Task.sleep(nanoseconds: 20_000_000)
        }
        return condition()
    }

    // MARK: - Session capture funnel (U1, #17)
    // Every capture trigger (poll, KVO, navigationResponse, webViewDidClose) routes through
    // captureSessionCookie(from:). These deterministic tests exercise that funnel directly;
    // the real WKWebView store-read on macOS 13.5 is covered by manual QA per the plan.

    @MainActor
    func testCaptureSessionCookie_capturesValidSession() {
        let auth = makeAuthManager()
        auth.captureSessionCookie(from: [makeCookie(value: "sk-funnel")])
        // handleCookieCaptured sets these synchronously before spawning org discovery.
        XCTAssertEqual(auth.pendingSessionKey, "sk-funnel")
        XCTAssertEqual(auth.loginState, .signingIn)
    }

    @MainActor
    func testCaptureSessionCookie_idempotentAcrossTriggers() {
        let auth = makeAuthManager()
        // First trigger captures; a second trigger (e.g. poll firing after webViewDidClose)
        // must not re-capture — critical pattern #3.
        auth.captureSessionCookie(from: [makeCookie(value: "first")])
        auth.captureSessionCookie(from: [makeCookie(value: "second")])
        XCTAssertEqual(auth.pendingSessionKey, "first", "Second capture must be ignored")
    }

    @MainActor
    func testCaptureSessionCookie_rejectsSpoofedDomain() {
        let auth = makeAuthManager()
        auth.captureSessionCookie(from: [makeCookie(domain: "evil-claude.ai")])
        XCTAssertNil(auth.pendingSessionKey, "Spoofed domain must never be captured — pattern #2")
        XCTAssertEqual(auth.loginState, .idle)
    }

    @MainActor
    func testCaptureSessionCookie_ignoresNonSessionCookies() {
        let auth = makeAuthManager()
        auth.captureSessionCookie(from: [
            makeCookie(name: "__cf_bm", value: "cf"),
            makeCookie(name: "anthropic-csrf-token", value: "csrf"),
        ])
        XCTAssertNil(auth.pendingSessionKey)
        XCTAssertEqual(auth.loginState, .idle)
    }

    // MARK: - navigationResponse Set-Cookie parsing seam (U1 additive path + session-fixation guard)
    // WKNavigationResponse has no public init, so the delegate routes header parsing through the
    // static sessionCookies(fromResponseHeaders:url:) seam — exercised directly here. The delegate
    // additionally gates on the RESPONSE host being claude.ai itself.

    @MainActor
    func testSessionCookies_parsesClaudeSessionKeyFromHeader() {
        let url = URL(string: "https://claude.ai/login")!
        let cookies = AuthManager.sessionCookies(
            fromResponseHeaders: ["Set-Cookie": "sessionKey=sk-from-header; Domain=.claude.ai; Path=/; Secure"],
            url: url
        )
        XCTAssertTrue(cookies.contains { AuthManager.isSessionCookie($0) && $0.value == "sk-from-header" })
    }

    @MainActor
    func testSessionCookies_rejectsCrossDomainInjection() {
        // Session-fixation guard (pattern #2): a response from an allowlisted third party
        // (accounts.google.com) carrying Set-Cookie: sessionKey; Domain=.claude.ai must NOT yield
        // a claude.ai cookie, because the declared Domain= does not belong to the response host.
        let url = URL(string: "https://accounts.google.com/o/oauth2/callback")!
        let cookies = AuthManager.sessionCookies(
            fromResponseHeaders: ["Set-Cookie": "sessionKey=sk-INJECTED; Domain=.claude.ai; Path=/; Secure"],
            url: url
        )
        XCTAssertFalse(cookies.contains { $0.name == "sessionKey" },
                       "A cross-domain Domain=.claude.ai injection must be pinned out")
    }

    @MainActor
    func testSessionCookies_injectionNeverReachesCapture() {
        let auth = makeAuthManager()
        let url = URL(string: "https://accounts.google.com/x")!
        let cookies = AuthManager.sessionCookies(
            fromResponseHeaders: ["Set-Cookie": "sessionKey=sk-INJECTED; Domain=.claude.ai; Path=/; Secure"],
            url: url
        )
        auth.captureSessionCookie(from: cookies)
        XCTAssertNil(auth.pendingSessionKey, "Injected cross-domain sessionKey must never be captured")
    }

    @MainActor
    func testCookieDomainMatchesHost_exactLabelOnly() {
        XCTAssertTrue(AuthManager.cookieDomainMatchesHost(".claude.ai", host: "claude.ai"))
        XCTAssertTrue(AuthManager.cookieDomainMatchesHost("claude.ai", host: "claude.ai"))
        XCTAssertTrue(AuthManager.cookieDomainMatchesHost(".claude.ai", host: "api.claude.ai"))
        XCTAssertFalse(AuthManager.cookieDomainMatchesHost(".claude.ai", host: "evil-claude.ai"),
                       "evil-claude.ai must not match .claude.ai — pattern #2")
        XCTAssertFalse(AuthManager.cookieDomainMatchesHost(".claude.ai", host: "claude.ai.attacker.com"))
    }

    // MARK: - webViewDidClose re-read (U1) — THE test that gates "fixes #17"
    // Seeds a real non-persistent cookie store with sessionKey, then drives webViewDidClose
    // and asserts the full capture → org-discovery → account chain completes.

    @MainActor
    func testWebViewDidClose_capturesSessionFromLoginStore() async {
        let auth = makeAuthManager()

        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let loginWebView = WKWebView(frame: .zero, configuration: config)
        await config.websiteDataStore.httpCookieStore.setCookie(makeCookie(value: "sk-popup-close"))
        auth.loginWebView = loginWebView

        // Single org so discovery completes deterministically to one account.
        mockSession.responseData = #"[{"uuid": "org-popup-close"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        // A non-popup webView triggers only the re-read branch, not popup teardown.
        let unrelated = WKWebView(frame: .zero, configuration: WKWebViewConfiguration())
        auth.webViewDidClose(unrelated)

        // Real WKWebView + async non-persistent store read; give it a CI-safe window and assert
        // the wait result so a timeout reports as a distinct failure, not a silent "0 accounts".
        let captured = await waitUntil(timeout: 20) { auth.accountStore.accounts.count == 1 }

        XCTAssertTrue(captured, "webViewDidClose did not capture within timeout (#17 integration path)")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-popup-close")
        XCTAssertEqual(auth.accountStore.accounts.first?.organizationId, "org-popup-close")
    }

    // MARK: - "Finishing sign-in…" overlay (U2)

    @MainActor
    private func makeLoginWebView() -> LoadRecordingWebView {
        LoadRecordingWebView(frame: NSRect(x: 0, y: 0, width: 480, height: 640), configuration: WKWebViewConfiguration())
    }

    @MainActor
    private func hasMountedOverlay(_ webView: WKWebView) -> Bool {
        webView.subviews.contains { $0.identifier == AuthManager.loginOverlayIdentifier }
    }

    /// Every view inside the mounted overlay, depth first, so a test can read the card's text and
    /// buttons.
    @MainActor
    private func overlayViews(_ webView: WKWebView) -> [NSView] {
        func flatten(_ view: NSView) -> [NSView] { [view] + view.subviews.flatMap(flatten) }
        return webView.subviews.filter { $0.identifier == AuthManager.loginOverlayIdentifier }.flatMap(flatten)
    }

    @MainActor
    func testOverlay_shownOnSigningIn() {
        let auth = makeAuthManager()
        let webView = makeLoginWebView()
        auth.loginWebView = webView

        auth.showSigningInOverlay()

        XCTAssertEqual(auth.loginOverlayKind, .signingIn)
        XCTAssertTrue(hasMountedOverlay(webView), "Overlay view should be mounted on the login WebView")
    }

    @MainActor
    func testOverlay_noOpWithoutLoginWebView() {
        let auth = makeAuthManager()
        // No loginWebView set — overlay has nowhere to mount and must stay absent.
        auth.showSigningInOverlay()
        XCTAssertEqual(auth.loginOverlayKind, .none)
    }

    @MainActor
    func testOverlay_drivenByLoginStateTransitions() {
        let auth = makeAuthManager()
        let webView = makeLoginWebView()
        auth.loginWebView = webView

        auth.loginState = .signingIn
        XCTAssertEqual(auth.loginOverlayKind, .signingIn, "didSet should show the overlay on .signingIn")

        auth.loginState = .error("boom")
        XCTAssertEqual(auth.loginOverlayKind, .error, "didSet should swap to the error overlay on .error")

        auth.loginState = .idle
        XCTAssertEqual(auth.loginOverlayKind, .none, "didSet should clear the overlay on .idle")
        XCTAssertFalse(hasMountedOverlay(webView))
    }

    @MainActor
    func testOverlay_errorStateOnOrgDiscovery401() async {
        let auth = makeAuthManager()
        let webView = makeLoginWebView()
        auth.loginWebView = webView
        auth.pendingSessionKey = "sk-expired"
        mockSession.responseData = Data()
        mockSession.responseStatusCode = 401

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.loginOverlayKind, .error,
                       "A 401 during org discovery should surface the recoverable error overlay")
    }

    @MainActor
    func testOverlay_tornDownWhenWindowClosesMidSigningIn() {
        let auth = makeAuthManager()
        let webView = makeLoginWebView()
        auth.loginWebView = webView
        auth.loginState = .signingIn
        XCTAssertEqual(auth.loginOverlayKind, .signingIn)

        // User closes the login window while capture is still finishing.
        auth.windowWillClose(Notification(name: NSWindow.willCloseNotification))

        XCTAssertEqual(auth.loginOverlayKind, .none, "Overlay must be torn down on window close")
        XCTAssertFalse(hasMountedOverlay(webView), "No overlay subview should be retained after teardown")
        XCTAssertEqual(auth.loginState, .idle, "State resets to idle so the user can retry")
    }

    /// The card lies inside the web view, and AppKit hands on what a view does not take.
    @MainActor
    func testOverlay_keepsClicksAndScrollingOffThePageUnderIt() throws {
        let scroll = try XCTUnwrap(CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 1, wheel1: 40, wheel2: 0, wheel3: 0)
            .flatMap(NSEvent.init(cgEvent:)))
        func click(_ type: NSEvent.EventType) throws -> NSEvent {
            try XCTUnwrap(NSEvent.mouseEvent(with: type, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: 0,
                                             context: nil, eventNumber: 0, clickCount: 1, pressure: 1))
        }
        for state in [LoginState.signingIn, .error("boom"), .error(AuthManager.ssoCardMessage)] {
            let auth = makeAuthManager()
            let login = makeLoginWebView()
            auth.loginWebView = login
            auth.loginState = state
            login.layoutSubtreeIfNeeded()
            let label = try XCTUnwrap(overlayViews(login).first { $0 is NSTextField })
            for (part, target) in [("blank part", login.hitTest(NSPoint(x: 5, y: 5))), ("text", label)] {
                let target = try XCTUnwrap(target)
                XCTAssertTrue(overlayViews(login).contains(target), "setup: \(state) \(part)")
                target.mouseDown(with: try click(.leftMouseDown))
                target.mouseDragged(with: try click(.leftMouseDragged))
                target.mouseUp(with: try click(.leftMouseUp))
                target.rightMouseDown(with: try click(.rightMouseDown))
                target.rightMouseDragged(with: try click(.rightMouseDragged))
                target.rightMouseUp(with: try click(.rightMouseUp))
                target.otherMouseDown(with: try click(.otherMouseDown))
                target.otherMouseDragged(with: try click(.otherMouseDragged))
                target.otherMouseUp(with: try click(.otherMouseUp))
                target.scrollWheel(with: scroll)
                XCTAssertEqual(login.mouseEvents, [], "\(state) \(part)")
            }
        }
    }

    @MainActor
    func testRetryLogin_resetsCaptureState() {
        let auth = makeAuthManager()
        let webView = makeLoginWebView()
        auth.loginWebView = webView
        auth.loginState = .signingIn
        auth.pendingSessionKey = "sk-stale"

        auth.retryLogin()

        XCTAssertNil(auth.pendingSessionKey, "Retry clears the stale pending key")
        XCTAssertEqual(auth.loginOverlayKind, .none)
        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(webView.loads.map { $0.url?.absoluteString }, ["https://claude.ai/login"])
        XCTAssertFalse(webView.isLoading, "a test must not open the real login page")
    }

    // MARK: - Whose address a new account gets

    @MainActor
    private func jarSessionKey() -> String? {
        HTTPCookieStorage.shared.cookies(for: URL(string: "https://claude.ai")!)?.first { $0.name == "sessionKey" }?.value
    }

    @MainActor
    func testPaste_switchingAccountMeanwhileStillSavesThePastedPersonsAddress() async {
        let store = AccountStore(storage: StorageService(defaults: defaults, prefix: "cb_"))
        let server = SessionKeyedServer(jarKey: { MainActor.assumeIsolated { self.jarSessionKey() } })
        let auth = AuthManager(storage: StorageService(defaults: defaults, prefix: "cb_"), accountStore: store, session: server)
        let c = Account(email: "c@test.com", sessionKey: "sk-C", organizationId: "org-C", allCookieHeader: "sessionKey=sk-C")
        let d = Account(email: "d@test.com", sessionKey: "sk-D", organizationId: "org-D", allCookieHeader: "sessionKey=sk-D")
        _ = store.addAccount(c)
        _ = store.addAccount(d)
        server.hold(path: "/api/organizations", key: "sk-A")

        let paste = Task { await auth.manualSignIn("sessionKey=sk-A; __cf_bm=cfA") }
        let parked = await waitUntil { server.parked == 1 }
        XCTAssertTrue(parked)
        store.switchTo(d.id)
        server.releaseAll()
        _ = await paste.value

        XCTAssertEqual(store.accounts.first { $0.organizationId == "org-A" }?.email, "a@test.com")
    }

    @MainActor
    func testPaste_twoOverlappingPastesEachSaveTheirOwnAddress() async {
        let store = AccountStore(storage: StorageService(defaults: defaults, prefix: "cb_"))
        let server = SessionKeyedServer(jarKey: { MainActor.assumeIsolated { self.jarSessionKey() } })
        let auth = AuthManager(storage: StorageService(defaults: defaults, prefix: "cb_"), accountStore: store, session: server)
        server.hold(path: "/api/organizations", key: "sk-A")

        let first = Task { await auth.manualSignIn("sessionKey=sk-A; __cf_bm=cfA") }
        let firstParked = await waitUntil { server.parked == 1 }
        XCTAssertTrue(firstParked)
        server.hold(path: "/api/account", key: "sk-B")
        let second = Task { await auth.manualSignIn("sessionKey=sk-B; __cf_bm=cfB") }
        let bothParked = await waitUntil { server.parked == 2 }
        XCTAssertTrue(bothParked)
        server.releaseAll()
        _ = await first.value
        _ = await second.value

        XCTAssertEqual(store.accounts.first { $0.organizationId == "org-A" }?.email, "a@test.com")
        XCTAssertEqual(store.accounts.first { $0.organizationId == "org-B" }?.email, "b@test.com")
    }

    // MARK: - Test host

    /// The tests run inside the app, under the app's own bundle id, so its launch path would open the
    /// developer's saved accounts and poll claude.ai with their session. Checks windows only: reading
    /// the stored account list here would be the very thing the guard prevents.
    @MainActor
    func testTestHost_doesNotRunTheAppLaunchPath() {
        XCTAssertFalse(NSApp.windows.contains { $0.title.hasPrefix("Sign in to Claude") },
                       "the test host opened the real sign-in window")
        XCTAssertFalse(NSApp.windows.contains { $0.className.contains("StatusBar") },
                       "the test host put an icon in the menu bar")
    }

    // MARK: - Forced email-code modal copy (U3)
    // The sheet presentation (z-order, deferred load, re-entrancy) needs a live window and is
    // covered by manual QA; the drift-prone copy is locked down here.

    @MainActor
    func testEmailCodeAlert_buttonTitleExact() {
        let alert = AuthManager.makeEmailCodeAlert()
        XCTAssertEqual(alert.buttons.count, 1, "Exactly one button, no click-away dismissal (KTD-1)")
        XCTAssertEqual(alert.buttons.first?.title, "Ok, I'll login with email code")
    }

    @MainActor
    func testEmailCodeAlert_copyGuidesToEmailAndManualFallback() {
        let copy = AuthManager.makeEmailCodeAlert().informativeText
        XCTAssertTrue(copy.contains("choose \"Continue with email\". Claude emails you a link or a code."),
                      "Copy must steer to the email path and say what arrives: \(copy)")
        XCTAssertTrue(copy.contains("If the link shows a code in your browser, enter it in this window under \"Enter verification code\"."),
                      "The link opens in the browser, so the copy must say where its code goes: \(copy)")
        XCTAssertTrue(copy.lowercased().contains("manually under settings"),
                      "Copy must point stuck users (Google/passkey accounts) to the paste floor (G1-B-safe)")
    }

    @MainActor
    func testEmailCodeAlert_copyHasNoEmDash() {
        let alert = AuthManager.makeEmailCodeAlert()
        XCTAssertFalse(alert.informativeText.contains("\u{2014}"), "No em dashes in user-facing copy")
        XCTAssertFalse(alert.messageText.contains("\u{2014}"))
    }

    // MARK: - WebAuthn credentials shim + One Tap suppression (U4)
    // JS runtime behavior is validated by G1 + manual QA; these assert the shim is wired into
    // the config and that its source honors the publicKey gate and the CPU-safe suppression.

    @MainActor
    func testLoginConfiguration_includesCredentialsShimUnconditionally() {
        let auth = makeAuthManager()
        let config = auth.makeLoginConfiguration()
        let sources = config.userContentController.userScripts.map(\.source)
        XCTAssertTrue(
            sources.contains { $0.contains("navigator.credentials") && $0.contains(".publicKey") },
            "Login config must include the WebAuthn shim (ships in release, unlike the netlog script)"
        )
    }

    @MainActor
    func testCredentialsShim_gatesRejectionOnPublicKey() {
        let src = AuthManager.credentialsShimSource
        XCTAssertTrue(src.contains("navigator.credentials.get"))
        XCTAssertTrue(src.contains("navigator.credentials.create"))
        XCTAssertTrue(src.contains("options.publicKey"), "Must gate on publicKey, not blanket-reject")
        XCTAssertTrue(src.contains("return origGet(options)"), "Non-publicKey get must pass through unchanged")
        XCTAssertTrue(src.contains("return origCreate(options)"), "Non-publicKey create must pass through unchanged")
    }

    @MainActor
    func testCredentialsShim_forcesPlatformAuthenticatorUnavailable() {
        let src = AuthManager.credentialsShimSource
        XCTAssertTrue(src.contains("isUserVerifyingPlatformAuthenticatorAvailable"))
        XCTAssertTrue(src.contains("Promise.resolve(false)"))
    }

    @MainActor
    func testCredentialsShim_suppressesOneTapWithCSSNotObserver() {
        let src = AuthManager.credentialsShimSource
        XCTAssertTrue(src.contains("accounts.google.com/gsi"), "Targets the Google One Tap iframe (#7)")
        XCTAssertTrue(src.contains("display: none"), "Hides One Tap via CSS")
        XCTAssertFalse(src.contains("MutationObserver"),
                       "Must not use a subtree MutationObserver — CPU hot-loop risk (issue #11)")
    }

    // MARK: - Manual paste sign-in (U5 — the universal floor)

    @MainActor
    func testParsePastedCredentials_fullHeader() {
        let parsed = AuthManager.parsePastedCredentials("sessionKey=sk-123; __cf_bm=cf-abc; other=x")
        XCTAssertEqual(parsed?.sessionKey, "sk-123")
        XCTAssertEqual(parsed?.cookieHeader, "sessionKey=sk-123; __cf_bm=cf-abc; other=x")
    }

    @MainActor
    func testParsePastedCredentials_bareKey() {
        let parsed = AuthManager.parsePastedCredentials("  sk-ant-sid01-bare  ")
        XCTAssertEqual(parsed?.sessionKey, "sk-ant-sid01-bare")
        XCTAssertNil(parsed?.cookieHeader, "A bare key carries no full header")
    }

    @MainActor
    func testParsePastedCredentials_garbageReturnsNil() {
        XCTAssertNil(AuthManager.parsePastedCredentials("hello there this is not a cookie"))
        XCTAssertNil(AuthManager.parsePastedCredentials(""))
        XCTAssertNil(AuthManager.parsePastedCredentials("sessionKey="), "Empty sessionKey value is unusable")
    }

    @MainActor
    func testParsePastedCredentials_headerNameAndLineBreaksComeOff_andEveryCookieStays() {
        for (pasted, header) in [
            ("Cookie: a=1; sessionKey=sk-good", "a=1; sessionKey=sk-good" as String?),
            ("Cookie: sessionKey=sk-good; __cf_bm=x\n", "sessionKey=sk-good; __cf_bm=x"),
            ("COOKIE:sessionKey=sk-good; a=1", "sessionKey=sk-good; a=1"),
            ("cookie: sessionKey=sk-good", nil),
            ("Cookie: sk-good", nil),
            ("a=1; b=2\nsessionKey=sk-good", "a=1; b=2; sessionKey=sk-good"),
            ("a=1; b=2;\r\n  sessionKey=sk-good", "a=1; b=2; sessionKey=sk-good"),
            ("Cookie:\na=1; sessionKey=sk-good", "a=1; sessionKey=sk-good"),
            ("cookie: a=1\n\ncookie: sessionKey=sk-good", "a=1; sessionKey=sk-good")
        ] {
            let parsed = AuthManager.parsePastedCredentials(pasted)
            XCTAssertEqual(parsed?.sessionKey, "sk-good", pasted.debugDescription)
            XCTAssertEqual(parsed?.cookieHeader, header, pasted.debugDescription)
        }
    }

    /// The account, the check of whose session it is, and the cookie jar must all mean the same one.
    @MainActor
    func testParsePastedCredentials_twoSessions_onlyTheOneTheJarKeepsIsUsed() {
        for (pasted, header) in [("sessionKey=sk-old; a=1; sessionKey=sk", "a=1; sessionKey=sk" as String?),
                                 ("sessionKey=sk-old; a=1\nsessionKey=sk; b=2", "a=1; sessionKey=sk; b=2"),
                                 ("sessionKey=sk-old; sessionKey=sk", nil),
                                 ("sessionKey=sk; a=1; sessionKey=sk", "sessionKey=sk; a=1; sessionKey=sk")] {
            let parsed = AuthManager.parsePastedCredentials(pasted)
            XCTAssertEqual(parsed?.sessionKey, "sk", pasted)
            XCTAssertEqual(parsed?.cookieHeader, header, pasted)
            ClaudeAPI.activateCookies(sessionKey: "sk", cookieHeader: pasted.replacingOccurrences(of: "\n", with: ";"))
            XCTAssertEqual(jarSessionKey(), "sk", "the jar's own choice: \(pasted)")
        }
    }

    /// Only the ends are trimmed, as before.
    @MainActor
    func testParsePastedCredentials_cleanHeaderComesBackByteForByte() {
        for header in ["a=1;b=2;sessionKey=sk-good", "a=1;  sessionKey=sk-good;", "sessionKey=sk-good; a=\"x y\"; b==\t=",
                       "sessionKey=sk-good; note=Cookie: x"] {
            let parsed = AuthManager.parsePastedCredentials(" \(header) ")
            XCTAssertEqual(parsed?.sessionKey, "sk-good", header)
            XCTAssertEqual(parsed?.cookieHeader, header)
        }
    }

    /// With the header's name left on, the first cookie goes out as "Cookie: __cf_bm" and Claude never
    /// sees it.
    @MainActor
    func testManualSignIn_wholeCookieLine_sendsAndStoresEveryCookie() async {
        let auth = makeAuthManager()
        mockSession.responseData = Data(#"[{"uuid": "org-line"}]"#.utf8)

        let result = await auth.manualSignIn("Cookie: __cf_bm=cf;\nsessionKey=sk-line")

        XCTAssertEqual(result, .success("Account 1", refreshedCount: 0))
        XCTAssertEqual(auth.accountStore.accounts.first?.allCookieHeader, "__cf_bm=cf; sessionKey=sk-line")
        let sent = HTTPCookieStorage.shared.cookies(for: URL(string: "https://claude.ai")!) ?? []
        XCTAssertEqual(sent.map { "\($0.name)=\($0.value)" }.sorted(), ["__cf_bm=cf", "sessionKey=sk-line"])
    }

    @MainActor
    func testManualSignIn_garbageDoesNotHitNetwork() async {
        let auth = makeAuthManager()
        let result = await auth.manualSignIn("not a cookie header")
        XCTAssertEqual(result, .invalidInput)
        XCTAssertEqual(mockSession.capturedRequests.count, 0, "Invalid input must short-circuit before any request")
        XCTAssertEqual(auth.accountStore.accounts.count, 0)
    }

    @MainActor
    func testManualSignIn_fullHeaderSingleOrgAddsAccountWithFullHeader() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid": "org-manual-1"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-manual; __cf_bm=cf-xyz")

        XCTAssertEqual(result, .success("Account 1", refreshedCount: 0),
                       "a first add repairs nothing, so the count is zero and the message stays plain (R6)")
        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-manual")
        XCTAssertEqual(auth.accountStore.accounts.first?.allCookieHeader,
                       "sessionKey=sk-manual; __cf_bm=cf-xyz",
                       "Full header must be persisted so HttpOnly __cf_bm survives")
    }

    @MainActor
    func testManualSignIn_bareKey403SuggestsFullHeader() async {
        let auth = makeAuthManager()
        mockSession.responseData = Data()
        mockSession.responseStatusCode = 403

        let result = await auth.manualSignIn("sk-ant-bare-key")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: true),
                       "Bare key + 403 is most likely a Cloudflare block; steer to the full header")
        XCTAssertEqual(auth.accountStore.accounts.count, 0)
    }

    @MainActor
    func testManualSignIn_fullHeader403DoesNotSuggestFullHeader() async {
        let auth = makeAuthManager()
        mockSession.responseData = Data()
        mockSession.responseStatusCode = 403

        let result = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: false),
                       "A full header already has __cf_bm; a 403 means stale credentials, not a missing cookie")
    }

    @MainActor
    func testManualSignIn_401AuthFailed() async {
        let auth = makeAuthManager()
        mockSession.responseData = Data()
        mockSession.responseStatusCode = 401
        let result = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")
        XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
    }

    @MainActor
    func testManualSignIn_emptyOrgs() async {
        let auth = makeAuthManager()
        mockSession.responseData = "[]".data(using: .utf8)!
        mockSession.responseStatusCode = 200
        let result = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")
        XCTAssertEqual(result, .noOrganizations)
        XCTAssertEqual(auth.accountStore.accounts.count, 0)
    }

    // MARK: - An address in the organizations answer is never used

    @MainActor
    func testManualSignIn_addressInTheOrgBodyIsNotTheirs() async {
        // The address decides whose entry this is, and a billing address is shared by everyone in the
        // organization. Only `/api/account` says who is signing in.
        for body in [#"[{"uuid":"org1","email_address":"model@example.com"}]"#,
                     #"[{"uuid":"org1","billing_email":"billing@example.com"}]"#,
                     #"[{"uuid":"org1","billing":{"email":"nested@example.com"}}]"#] {
            for status in [403, 500] {
                let auth = appStoring()
                mockSession.responseData = Data(body.utf8)
                stubAccountEndpoint(email: nil, statusCode: status)
                _ = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")
                XCTAssertEqual(auth.accountStore.accounts.map(\.email), ["Account 1"], "\(body) \(status)")
            }
        }
    }

    @MainActor
    func testManualSignIn_noEmailFallsBackToAccountLabel() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org1"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        _ = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")
        XCTAssertEqual(auth.accountStore.accounts.first?.email, "Account 1",
                       "no email in org body must fall back to the positional account label")
    }

    // MARK: - Org-picker continuation funnel (P2 fix: resume-once / no leak on teardown)

    @MainActor
    func testOrgPickerContinuation_stopLoginWindowResumesSuspendedPickerWithNil() async {
        let auth = makeAuthManager()
        // showOrgPicker needs a real window/sheet (unavailable headless), so drive the funnel it uses
        // directly: a child task suspends on a continuation stored in orgPickerContinuation.
        let picked = Task { @MainActor () -> Organization? in
            await withCheckedContinuation { (cont: CheckedContinuation<Organization?, Never>) in
                auth.orgPickerContinuation = cont
            }
        }
        let stored = await waitUntil { auth.orgPickerContinuation != nil }
        XCTAssertTrue(stored, "continuation should be stored before teardown")

        // Teardown MUST resume the suspended picker with nil (no leaked task) and clear it.
        // Reverting the `resumeOrgPicker(with: nil)` line in stopLoginWindow hangs this test.
        auth.stopLoginWindow()
        let result = await picked.value
        XCTAssertNil(result, "stopLoginWindow must resume the suspended picker with nil")
        XCTAssertNil(auth.orgPickerContinuation, "continuation must be nil after resume")
    }

    @MainActor
    func testOrgPickerContinuation_doubleResumeIsNoOpNotTrap() async {
        let auth = makeAuthManager()
        let picked = Task { @MainActor () -> Organization? in
            await withCheckedContinuation { (cont: CheckedContinuation<Organization?, Never>) in
                auth.orgPickerContinuation = cont
            }
        }
        _ = await waitUntil { auth.orgPickerContinuation != nil }

        auth.resumeOrgPicker(with: nil)
        let result = await picked.value
        XCTAssertNil(result)
        XCTAssertNil(auth.orgPickerContinuation)
        // A SECOND resume (e.g. a late sheet handler after teardown already resumed) must be a
        // harmless no-op, not a CheckedContinuation double-resume trap. Reverting the nil-guard in
        // resumeOrgPicker turns this into a fatalError.
        auth.resumeOrgPicker(with: nil)
        XCTAssertNil(auth.orgPickerContinuation, "double-resume must remain a no-op")
    }

    // MARK: - Capture funnel gated on error state (P2 fix: cancelled login must not auto-recapture)

    @MainActor
    func testCaptureSessionCookie_blockedWhileInErrorState() {
        let auth = makeAuthManager()
        auth.loginState = .error("Sign-in cancelled.")
        // A live session cookie is still in hand after a Cancel; the funnel must NOT re-capture it.
        auth.captureSessionCookie(from: [makeCookie()])
        XCTAssertEqual(auth.loginState, .error("Sign-in cancelled."),
                       "capture must stay blocked in .error (no flip to .signingIn) so Cancel is not undone")
    }

    @MainActor
    func testCaptureSessionCookie_proceedsInNonErrorState() {
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org1"}]"#.data(using: .utf8)!
        auth.loginState = .idle
        auth.captureSessionCookie(from: [makeCookie()])
        XCTAssertEqual(auth.loginState, .signingIn,
                       "in the normal (non-error) state the funnel proceeds and drives .signingIn")
    }

    @MainActor
    func testManualSignIn_multiOrgRequiresPickerNotOrgsZero() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid": "org-a"}, {"uuid": "org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-multi; __cf_bm=cf")

        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("Expected needsOrgChoice, got \(result)")
        }
        XCTAssertEqual(orgs.count, 2)
        XCTAssertEqual(auth.accountStore.accounts.count, 0, "Must NOT auto-add orgs[0] for multi-org (pattern #6)")

        // User picks the second org from the SwiftUI picker.
        let completed = auth.completeManualSignIn(org: orgs[1])
        XCTAssertEqual(completed, .success("Account 1", refreshedCount: 0),
                       "org-b was never stored, so this pick added it and repaired nothing (R6)")
        XCTAssertEqual(auth.accountStore.accounts.first?.organizationId, "org-b")
    }

    @MainActor
    func testCompleteManualSignIn_withoutPendingContextIsInvalid() {
        let auth = makeAuthManager()
        let org = Organization(uuid: "org-x", name: nil, billingType: nil)
        XCTAssertEqual(auth.completeManualSignIn(org: org), .invalidInput,
                       "Completing with no stashed context is a programming error, surfaced as invalid")
    }

    @MainActor
    func testManualSignIn_failureRestoresActiveAccountJar() async {
        let auth = makeAuthManager()
        // A healthy active account X whose cookies are primed into the shared jar.
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        _ = auth.accountStore.addAccount(x)
        auth.accountStore.switchTo(x.id)
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        XCTAssertEqual(jarSessionKey(), "sk-X", "Precondition: jar holds the active account")

        // A failed paste for a DIFFERENT account Y (401) must not leave Y's cookies in the jar.
        mockSession.responseData = Data()
        mockSession.responseStatusCode = 401
        let result = await auth.manualSignIn("sessionKey=sk-Y; __cf_bm=cf-Y")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
        XCTAssertEqual(jarSessionKey(), "sk-X",
                       "A failed manual sign-in must restore the working account's cookie jar (P1)")
    }

    @MainActor
    func testManualSignIn_multiOrgRestoresActiveJarWhilePickerShown() async {
        let auth = makeAuthManager()
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        _ = auth.accountStore.addAccount(x)
        auth.accountStore.switchTo(x.id)
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        mockSession.responseData = #"[{"uuid": "org-a"}, {"uuid": "org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-Y; __cf_bm=cf-Y")

        guard case .needsOrgChoice = result else { return XCTFail("Expected needsOrgChoice, got \(result)") }
        XCTAssertEqual(jarSessionKey(), "sk-X",
                       "While the org picker is shown, the active account's jar must be restored (P1 multi-org path)")

        // Completing the pick re-primes the jar to the chosen account.
        _ = auth.completeManualSignIn(org: Organization(uuid: "org-b", name: nil, billingType: nil))
        XCTAssertEqual(jarSessionKey(), "sk-Y", "After choosing an org, the jar holds the new account")
    }

    // MARK: - Issue #41 (R10): the jar restore reads the account active AT restore time
    // Account is a struct, so the old pre-network snapshot was a frozen copy. These three drive the
    // store while the organizations request is in flight, via InFlightHookSession at the bottom of
    // this file, then fail the request so the restore runs.

    @MainActor
    func testManualSignIn_switchDuringFlight_restoresTheAccountActiveNow() async {
        // AE9. Switching accounts mid-paste used to end with the OLD account's cookies written over
        // the new one - the same healthy-account breakage the restore exists to prevent.
        let storage = StorageService(defaults: defaults, prefix: "cb_")
        let accountStore = AccountStore(storage: storage)
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        let z = Account(email: "z@test.com", sessionKey: "sk-Z", organizationId: "org-Z",
                        allCookieHeader: "sessionKey=sk-Z; __cf_bm=cf-Z")
        _ = accountStore.addAccount(x)
        _ = accountStore.addAccount(z)
        accountStore.switchTo(x.id)
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        XCTAssertEqual(jarSessionKey(), "sk-X", "precondition: X is active and primed into the jar")

        // The user switches to Z while the paste is still waiting on the organizations response.
        let session = InFlightHookSession(data: Data(), statusCode: 401) {
            await MainActor.run { accountStore.switchTo(z.id) }
        }
        let auth = AuthManager(storage: storage, accountStore: accountStore, session: session)

        let result = await auth.manualSignIn("sessionKey=sk-Y; __cf_bm=cf-Y")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
        XCTAssertEqual(jarSessionKey(), "sk-Z",
                       "the restore serves the account active NOW, not the one active when the paste began")
    }

    @MainActor
    func testManualSignIn_removeActiveDuringFlight_doesNotRestoreDeletedAccount() async {
        // The entry that was active when the paste began is gone by the time it fails. Restoring the
        // pre-network copy would prime a deleted account's cookies over the entry that inherited
        // active status, leaving the jar serving credentials for an account the app no longer has.
        let storage = StorageService(defaults: defaults, prefix: "cb_")
        let accountStore = AccountStore(storage: storage)
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        let z = Account(email: "z@test.com", sessionKey: "sk-Z", organizationId: "org-Z",
                        allCookieHeader: "sessionKey=sk-Z; __cf_bm=cf-Z")
        _ = accountStore.addAccount(x)
        _ = accountStore.addAccount(z)
        accountStore.switchTo(x.id)
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        XCTAssertEqual(jarSessionKey(), "sk-X", "precondition: X is active and primed into the jar")

        let removedId = x.id
        let session = InFlightHookSession(data: Data(), statusCode: 401) {
            await MainActor.run { accountStore.removeAccount(removedId) }
        }
        let auth = AuthManager(storage: storage, accountStore: accountStore, session: session)

        let result = await auth.manualSignIn("sessionKey=sk-Y; __cf_bm=cf-Y")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
        XCTAssertFalse(accountStore.accounts.contains { $0.id == removedId }, "X really was removed")
        XCTAssertEqual(jarSessionKey(), "sk-Z",
                       "the restore must not re-inject the deleted account's cookies")
    }

    @MainActor
    func testManualSignIn_noChangeDuringFlight_restoreBehavesAsBefore() async {
        // The base case, re-run through the same in-flight seam so the seam itself is not what makes
        // the two above pass: with nothing moved, the live read gives exactly the answer the old
        // snapshot gave, which is what testManualSignIn_failureRestoresActiveAccountJar asserts.
        let storage = StorageService(defaults: defaults, prefix: "cb_")
        let accountStore = AccountStore(storage: storage)
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        _ = accountStore.addAccount(x)
        accountStore.switchTo(x.id)
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }

        let session = InFlightHookSession(data: Data(), statusCode: 401, duringRequest: {})
        let auth = AuthManager(storage: storage, accountStore: accountStore, session: session)

        let result = await auth.manualSignIn("sessionKey=sk-Y; __cf_bm=cf-Y")

        XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
        XCTAssertEqual(jarSessionKey(), "sk-X",
                       "no switch, no removal: the working account's cookies are still what the jar serves")
    }

    @MainActor
    func testCapture_rejectedWhenLoginTornDownMidStoreRead() async {
        // The post-await liveness guard's reject branch: a store read that resolves AFTER the
        // login is torn down must not capture or sign in (the whole point of the concurrency fix).
        let auth = makeAuthManager()
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let webView = WKWebView(frame: .zero, configuration: config)
        await config.websiteDataStore.httpCookieStore.setCookie(makeCookie(value: "sk-late"))
        auth.loginWebView = webView
        mockSession.responseData = #"[{"uuid": "org-late"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        // Trigger a re-read, then tear down (nil loginWebView) synchronously before yielding, so
        // the spawned Task's post-await guard observes the torn-down state.
        auth.webViewDidClose(WKWebView(frame: .zero, configuration: WKWebViewConfiguration()))
        auth.loginWebView = nil

        let captured = await waitUntil(timeout: 2) { auth.accountStore.accounts.count == 1 || auth.pendingSessionKey != nil }
        XCTAssertFalse(captured, "A store read resolving after teardown must not capture or sign in")
        XCTAssertEqual(auth.accountStore.accounts.count, 0)
    }

    // MARK: - Domain allowlist + OAuth popup gate (pattern #2 / #7)

    @MainActor
    func testIsAllowedDomain_tableDriven() {
        let auth = makeAuthManager()
        for host in ["claude.ai", "api.claude.ai", "accounts.google.com", "foo.gstatic.com", "x.challenges.cloudflare.com"] {
            XCTAssertTrue(auth.isAllowedDomain(host), "\(host) should be allowed")
        }
        for host in ["evil-claude.ai", "claude.ai.attacker.com", "notgoogle.com", "google.com.evil.com"] {
            XCTAssertFalse(auth.isAllowedDomain(host), "\(host) must be rejected (pattern #2)")
        }
    }

    @MainActor
    func testIsAllowedDomain_localizedGoogleOAuthCCTLDs() {
        let auth = makeAuthManager()
        // Localized Google OAuth hosts 302 back to accounts.google.com; blocking them
        // dead-ends sign-in on a blank screen in those regions (#17, #25; PR #24).
        for host in ["accounts.google.com.tr", "accounts.google.co.uk",
                     "accounts.google.de", "accounts.google.com.br",
                     "foo.accounts.google.com.tr"] {
            XCTAssertTrue(auth.isAllowedDomain(host), "\(host) should be allowed")
        }
        // Exact/leading-dot matching must still reject spoofs, ccTLDs Google does not
        // serve, and trailing-domain injection. The earlier `labels.last?.count == 2`
        // wildcard would have wrongly accepted accounts.google.io and accounts.google.zz.
        // Fail-closed: case variants and trailing-dot FQDN forms are rejected (WKWebView
        // lowercases the host and strips the trailing dot before this is reached).
        for host in ["evilaccounts.google.com.tr", "accounts.google.io",
                     "accounts.google.zz", "accounts.google.com.tr.evil.com",
                     "ACCOUNTS.GOOGLE.COM.TR", "accounts.google.com.tr."] {
            XCTAssertFalse(auth.isAllowedDomain(host), "\(host) must be rejected (pattern #2)")
        }
    }

    @MainActor
    func testIsAllowedDomain_hCaptchaChallengeHosts() {
        let auth = makeAuthManager()
        // The claude.ai login page loads its captcha challenge from hCaptcha in a subframe, and
        // blocking it means a visible challenge cannot draw and the window looks stuck (#52).
        // hCaptcha's CSP guidance covers the apex plus every subdomain and warns that the
        // individual subdomains change, so the whole family is allowed rather than the one host
        // the diagnostics export happened to name.
        for host in ["hcaptcha.com", "newassets.hcaptcha.com", "api.hcaptcha.com",
                     "imgs.hcaptcha.com", "js.hcaptcha.com"] {
            XCTAssertTrue(auth.isAllowedDomain(host), "\(host) should be allowed")
        }
        // Exact/leading-dot matching still rejects an attacker-injected prefix, a trailing
        // domain glued onto an allowed host, and a lookalike TLD.
        for host in ["evilhcaptcha.com", "hcaptcha.com.evil.com",
                     "newassets.hcaptcha.com.attacker.net", "hcaptcha.co"] {
            XCTAssertFalse(auth.isAllowedDomain(host), "\(host) must be rejected (pattern #2)")
        }
    }

    /// Cloudflare's "verify you are human" box draws in a frame on exactly this host.
    @MainActor
    func testDecidePolicy_cloudflareVerificationBoxLoads_andLookalikesStayBlocked() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        XCTAssertEqual(decide(auth, login, makeSubframeAction("https://challenges.cloudflare.com/cdn-cgi/challenge-platform/h/g/turnstile/if/ov2")), .allow)
        for host in ["evilchallenges.cloudflare.com", "challenges.cloudflare.com.evil.com", "cloudflare.com",
                     "dash.cloudflare.com", "challenges-cloudflare.com", "challenges.cloudflare.com@evil.com"] {
            XCTAssertEqual(decide(auth, login, makeSubframeAction("https://\(host)/turnstile")), .cancel, "\(host) must be rejected")
        }
    }

    @MainActor
    func testIsSSONavigationHost_exactWorkOSAndMicrosoftHostsOnly() {
        // Issue #49: claude.ai's SSO hands off to WorkOS, then to Microsoft Entra. Exact hosts
        // only, so a subdomain, a lookalike, or another company's login page stays blocked.
        for host in ["api.workos.com", "auth.workos.com", "login.microsoftonline.com",
                     "login.microsoft.com", "login.windows.net", "passwordreset.microsoftonline.com",
                     "mysignins.microsoft.com", "account.activedirectory.windowsazure.com"] {
            XCTAssertTrue(AuthManager.isSSONavigationHost(host), "\(host) should be allowed")
        }
        for host in ["api.workos.com.evil.com", "evilworkos.com", "workos.com", "x.api.workos.com",
                     "x.auth.workos.com", "x.login.microsoftonline.com", "x.mysignins.microsoft.com",
                     "microsoftonline.com", "forms.microsoft.com", "acme.okta.com", "x.authkit.app",
                     "login.live.com"] {
            XCTAssertFalse(AuthManager.isSSONavigationHost(host), "\(host) must be rejected")
        }
    }

    @MainActor
    func testIsClaudeHost_apexAndSubdomainsOnly() {
        for host in ["claude.ai", "www.claude.ai", "a.b.claude.ai"] {
            XCTAssertTrue(AuthManager.isClaudeHost(host), "\(host) should match")
        }
        for host in ["evil-claude.ai", "claude.ai.evil.com", "notclaude.ai", "claude.aix"] {
            XCTAssertFalse(AuthManager.isClaudeHost(host), "\(host) must not match")
        }
    }

    @MainActor
    func testDecidePolicy_ssoHosts_allowedInWindowButNeverAsNewWindows() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login

        XCTAssertEqual(decide(auth, login, makeMainFrameAction("https://api.workos.com/sso/authorize")), .allow)
        XCTAssertEqual(decide(auth, login, makeSubframeAction("https://login.microsoftonline.com/t/saml2")), .allow)
        let samlPost = WebKitFakes.action(url: "https://auth.workos.com/sso/saml/acs", targetFrame: WebKitFakes.frame(isMainFrame: true),
                                          navigationType: .formSubmitted)
        XCTAssertEqual(decide(auth, login, samlPost), .allow, "Microsoft's answer posted back to WorkOS goes through")
        XCTAssertEqual(decide(auth, login, makeNilTargetAction("https://login.microsoftonline.com/t", navigationType: .other)), .cancel,
                       "A new window to an SSO host is still refused")
        XCTAssertFalse(auth.allowsOAuthPopup(for: URL(string: "https://login.microsoftonline.com/t")!),
                       "Popups keep the original list")

        let popup = WKWebView(frame: .zero, configuration: WKWebViewConfiguration())
        login.addSubview(popup)
        auth.popupWebView = popup
        auth.resetLoginAttemptState()
        XCTAssertFalse(auth.ssoSignInActive, "A fresh attempt starts outside SSO")
        XCTAssertEqual(decide(auth, popup, makeMainFrameAction("https://login.microsoftonline.com/t")), .cancel,
                       "An open popup cannot load an SSO host either")
        XCTAssertFalse(auth.ssoSignInActive)
    }

    @MainActor
    func testDecidePolicy_ssoSignInActive_setByWorkOS_keptThroughGoogle_clearedByClaude() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        XCTAssertFalse(auth.ssoSignInActive)

        decide(auth, login, makeMainFrameAction("https://api.workos.com/sso/authorize"))
        XCTAssertTrue(auth.ssoSignInActive)
        decide(auth, login, makeMainFrameAction("https://accounts.google.com/o/saml2"))
        XCTAssertTrue(auth.ssoSignInActive, "A WorkOS-to-Google hop keeps the SSO signal")
        decide(auth, login, makeMainFrameAction("https://claude.ai/sso-callback"))
        XCTAssertFalse(auth.ssoSignInActive)
    }

    @MainActor
    func testAllowsOAuthPopup_schemeBeforeHost() {
        let auth = makeAuthManager()
        // about: bootstraps have no host and must be allowed BEFORE any host check (pattern #7).
        XCTAssertTrue(auth.allowsOAuthPopup(for: URL(string: "about:blank")!))
        XCTAssertTrue(auth.allowsOAuthPopup(for: URL(string: "about:srcdoc")!))
        XCTAssertTrue(auth.allowsOAuthPopup(for: URL(string: "https://accounts.google.com/o/oauth2")!))
        XCTAssertTrue(auth.allowsOAuthPopup(for: URL(string: "https://newassets.hcaptcha.com/captcha/v1/api.js")!))
        XCTAssertFalse(auth.allowsOAuthPopup(for: URL(string: "https://evil.com")!))
        XCTAssertFalse(auth.allowsOAuthPopup(for: URL(string: "https://evil-claude.ai")!))
    }

    // MARK: - webViewDidClose popup teardown (U1)

    @MainActor
    func testWebViewDidClose_tearsDownMatchingPopup() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let popup = WKWebView(frame: .zero, configuration: WKWebViewConfiguration())
        login.addSubview(popup)
        auth.popupWebView = popup

        auth.webViewDidClose(popup)

        XCTAssertNil(auth.popupWebView, "Matching popup should be cleared")
        XCTAssertNil(popup.superview, "Popup should be removed from its superview")
    }

    @MainActor
    func testWebViewDidClose_afterCaptureDoesNotRecapture() {
        let auth = makeAuthManager()
        auth.loginWebView = makeLoginWebView()
        auth.captureSessionCookie(from: [makeCookie(value: "sk-first")])
        XCTAssertEqual(auth.pendingSessionKey, "sk-first")

        // A later popup close must not start a second capture (the !hasCapturedSession guard).
        auth.webViewDidClose(WKWebView(frame: .zero, configuration: WKWebViewConfiguration()))
        XCTAssertEqual(auth.pendingSessionKey, "sk-first", "No re-capture after hasCapturedSession")
    }

    // MARK: - Error overlay affordances (U2 + U5 integration)

    @MainActor
    func testOverlayManualTapped_firesHookAndTearsDown() {
        let auth = makeAuthManager()
        auth.loginWebView = makeLoginWebView()
        auth.loginState = .error("boom")
        var manualRequested: ManualSignInReason?
        auth.onManualSignInRequested = { manualRequested = $0 }

        auth.overlayManualTapped()

        XCTAssertEqual(manualRequested, .general, "\"Sign in manually\" must invoke the hook that opens Settings")
        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(auth.loginOverlayKind, .none, "Overlay torn down")
    }

    @MainActor
    func testOverlayRetryTapped_clearsPendingState() {
        let auth = makeAuthManager()
        auth.loginWebView = makeLoginWebView()
        auth.loginState = .error("boom")
        auth.pendingSessionKey = "sk-stale"

        auth.overlayRetryTapped()

        XCTAssertNil(auth.pendingSessionKey, "Retry clears the stale pending key")
        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(auth.loginOverlayKind, .none)
    }

    // MARK: - isSessionCookie: Happy Path — valid sessionKey on claude.ai

    @MainActor
    func testIsSessionCookie_validCookie() {
        let cookie = makeCookie(name: "sessionKey", domain: "claude.ai")
        XCTAssertTrue(AuthManager.isSessionCookie(cookie))
    }

    // MARK: - isSessionCookie: Happy Path — domain with leading dot (.claude.ai)

    @MainActor
    func testIsSessionCookie_dotDomain() {
        let cookie = makeCookie(name: "sessionKey", domain: ".claude.ai")
        XCTAssertTrue(AuthManager.isSessionCookie(cookie))
    }

    // MARK: - isSessionCookie: Error Path — wrong domain (Round 1 regression)

    @MainActor
    func testIsSessionCookie_evilDomainReturnsFalse() {
        let cookie = makeCookie(name: "sessionKey", domain: "evil-claude.ai")
        XCTAssertFalse(AuthManager.isSessionCookie(cookie))
    }

    // MARK: - isSessionCookie: Error Path — wrong cookie name

    @MainActor
    func testIsSessionCookie_wrongNameReturnsFalse() {
        let cookie = makeCookie(name: "otherCookie", domain: "claude.ai")
        XCTAssertFalse(AuthManager.isSessionCookie(cookie))
    }

    // MARK: - isSessionCookie: Error Path — subdomain of claude.ai

    @MainActor
    func testIsSessionCookie_subdomainReturnsFalse() {
        let cookie = makeCookie(name: "sessionKey", domain: "api.claude.ai")
        XCTAssertFalse(AuthManager.isSessionCookie(cookie))
    }

    // MARK: - handleCookieCaptured rejects non-secure cookie
    // handleCookieCaptured checks isSecure and path after isSessionCookie passes.
    // We test this indirectly: a non-secure cookie should not trigger org discovery.

    @MainActor
    func testHandleCookieCaptured_nonSecureCookieDoesNotTriggerOrgDiscovery() {
        let auth = makeAuthManager()

        // Craft a cookie that passes isSessionCookie but fails the secure check
        let cookie = makeCookie(name: "sessionKey", domain: "claude.ai", isSecure: false)

        // handleCookieCaptured is internal via @testable
        auth.handleCookieCaptured(cookie)

        // loginState should remain .idle (no org discovery triggered)
        XCTAssertEqual(auth.loginState, .idle)
    }

    // MARK: - handleCookieCaptured rejects wrong path

    @MainActor
    func testHandleCookieCaptured_wrongPathDoesNotTriggerOrgDiscovery() {
        let auth = makeAuthManager()

        let cookie = makeCookie(name: "sessionKey", domain: "claude.ai", path: "/api")

        auth.handleCookieCaptured(cookie)

        XCTAssertEqual(auth.loginState, .idle)
    }

    // MARK: - selectOrg (pure org-selection rule shared by both sign-in paths, MAINT-3)

    func testSelectOrg_singleOrg_takesIt() {
        let a = Organization(uuid: "org-a", name: nil, billingType: nil)
        guard case .single(let org) = AuthManager.selectOrg(orgs: [a], accounts: []) else {
            return XCTFail("a single org should be selected directly")
        }
        XCTAssertEqual(org.uuid, "org-a")
    }

    func testSelectOrg_multiOrg_oneAlreadyStored_requiresChoice() {
        // Issue #32: the silent auto-match is gone. When one org of a multi-org account is already
        // stored, selectOrg must return .needsChoice (not reuse the stored org) so the picker can
        // offer the second, un-added org.
        let a = Organization(uuid: "org-a", name: nil, billingType: nil)
        let b = Organization(uuid: "org-b", name: nil, billingType: nil)
        let acct = Account(email: "x@test.com", sessionKey: "sk", organizationId: "org-b", allCookieHeader: nil)
        guard case .needsChoice(let choices) = AuthManager.selectOrg(orgs: [a, b], accounts: [acct]) else {
            return XCTFail("one-of-two orgs stored must still require a choice, not silently auto-match")
        }
        XCTAssertEqual(choices.map(\.uuid), ["org-a", "org-b"])
    }

    func testSelectOrg_multiOrg_allAlreadyStored_reportsAllAdded() {
        let a = Organization(uuid: "org-a", name: nil, billingType: nil)
        let b = Organization(uuid: "org-b", name: nil, billingType: nil)
        let acctA = Account(email: "x@test.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        let acctB = Account(email: "x@test.com", sessionKey: "sk", organizationId: "org-b", allCookieHeader: nil)
        guard case .allAlreadyAdded(let orgs) = AuthManager.selectOrg(orgs: [a, b], accounts: [acctA, acctB]) else {
            return XCTFail("every org already stored must report .allAlreadyAdded, not a picker")
        }
        XCTAssertEqual(orgs.map(\.uuid), ["org-a", "org-b"])
    }

    func testSelectOrg_multiOrg_noExistingMatch_requiresChoice_neverOrgsZero() {
        let a = Organization(uuid: "org-a", name: nil, billingType: nil)
        let b = Organization(uuid: "org-b", name: nil, billingType: nil)
        let unrelated = Account(email: "x@test.com", sessionKey: "sk", organizationId: "org-z", allCookieHeader: nil)
        guard case .needsChoice(let choices) = AuthManager.selectOrg(orgs: [a, b], accounts: [unrelated]) else {
            return XCTFail("multi-org with no existing match must require a choice, never blindly orgs[0]")
        }
        XCTAssertEqual(choices.map(\.uuid), ["org-a", "org-b"])
    }

    func testSelectOrg_leavesOutAPIOnlyOrganizations() {
        func org(_ id: String, _ capabilities: [String]?) -> Organization {
            Organization(uuid: id, name: nil, billingType: nil, capabilities: capabilities)
        }
        let api = org("org-api", ["api"]), max = org("org-max", ["claude_max", "chat"]), team = org("org-team", ["chat", "api"])
        guard case .single(let only) = AuthManager.selectOrg(orgs: [api, max], accounts: []) else {
            return XCTFail("one organization has a plan, so there is nothing to choose")
        }
        XCTAssertEqual(only.uuid, "org-max")
        guard case .needsChoice(let choices) = AuthManager.selectOrg(orgs: [api, max, team, org("org-old", nil)], accounts: []) else {
            return XCTFail("several organizations with a plan are still a choice")
        }
        XCTAssertEqual(choices.map(\.uuid), ["org-max", "org-team", "org-old"])
        let stored = ["org-api", "org-max", "org-team"].map { Account(email: "me@x.com", sessionKey: "sk", organizationId: $0) }
        guard case .allAlreadyAdded(let added) = AuthManager.selectOrg(orgs: [api, max, team], accounts: stored) else {
            return XCTFail("every organization is stored")
        }
        XCTAssertEqual(added.map(\.uuid), ["org-max", "org-team"])
    }

    // MARK: - matchedAccounts (the set one sign-in repairs, R1/KTD1, issue #41)
    // The plural sibling of `matchedAccount`: that one picks the single entry the WebView path
    // switches to, this one names every stored entry the fresh credentials are good for. Pure, so
    // the refresh rule is provable without a network round trip.

    func testMatchedAccounts_returnsOnlyStoredOrgs_inStoredOrder() {
        // Three orgs come back, two are stored. Stored order wins over response order, because the
        // callers write in this order and the active-entry gate reads the ids out of it.
        let orgs = [
            Organization(uuid: "org-a", name: nil, billingType: nil),
            Organization(uuid: "org-b", name: nil, billingType: nil),
            Organization(uuid: "org-c", name: nil, billingType: nil)
        ]
        let acctC = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-c", allCookieHeader: nil)
        let acctA = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        let matched = AuthManager.matchedAccounts(orgs: orgs, accounts: [acctC, acctA])
        XCTAssertEqual(matched.map(\.organizationId), ["org-c", "org-a"],
                       "exactly the two stored orgs, in the order they are stored")
    }

    func testMatchedAccounts_noStoredOrgMatches_returnsEmpty() {
        let orgs = [
            Organization(uuid: "org-a", name: nil, billingType: nil),
            Organization(uuid: "org-b", name: nil, billingType: nil)
        ]
        let unrelated = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-z", allCookieHeader: nil)
        XCTAssertTrue(AuthManager.matchedAccounts(orgs: orgs, accounts: [unrelated]).isEmpty,
                      "credentials that list no stored org repair nothing")
    }

    func testMatchedAccounts_excludesStoredOrgAbsentFromList() {
        // R4: an entry the credentials do not list can never be written to, so it can never be
        // added, removed or reordered by a refresh.
        let orgs = [Organization(uuid: "org-a", name: nil, billingType: nil)]
        let acctA = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        let acctB = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-b", allCookieHeader: nil)
        let matched = AuthManager.matchedAccounts(orgs: orgs, accounts: [acctA, acctB])
        XCTAssertEqual(matched.map(\.organizationId), ["org-a"],
                       "org-b is stored but unlisted, so it stays untouched")
    }

    func testMatchedAccounts_excludesOtherEmailsUnlistedOrg() {
        // AE4: a second claude.ai login's entry is out of the set, so its stored credentials
        // survive a refresh of this login's orgs.
        let orgs = [
            Organization(uuid: "org-a", name: nil, billingType: nil),
            Organization(uuid: "org-b", name: nil, billingType: nil)
        ]
        let mine = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        let theirs = Account(email: "other@y.com", sessionKey: "sk-other", organizationId: "org-other", allCookieHeader: nil)
        let matched = AuthManager.matchedAccounts(orgs: orgs, accounts: [mine, theirs])
        XCTAssertEqual(matched.map(\.organizationId), ["org-a"],
                       "the other email's unlisted org is never in the refreshed set")
    }

    func testMatchedAccounts_duplicateOrgUuidInResponse_yieldsOneEntry() {
        // A repeated uuid in the response must not make the caller write the same entry twice, or
        // the reported count (R6) would overstate what was repaired.
        let orgs = [
            Organization(uuid: "org-a", name: nil, billingType: nil),
            Organization(uuid: "org-a", name: "Acme again", billingType: nil)
        ]
        let acctA = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        XCTAssertEqual(AuthManager.matchedAccounts(orgs: orgs, accounts: [acctA]).count, 1,
                       "one stored entry, one write, however many times the response names its org")
    }

    func testMatchedAccounts_emptyOrgList_returnsEmpty() {
        // The failure mode this guards: an empty list read as "matches everything" would repoint
        // every stored entry at one set of credentials.
        let acctA = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-a", allCookieHeader: nil)
        let acctB = Account(email: "me@x.com", sessionKey: "sk", organizationId: "org-b", allCookieHeader: nil)
        XCTAssertTrue(AuthManager.matchedAccounts(orgs: [], accounts: [acctA, acctB]).isEmpty,
                      "no orgs listed means nothing to repair, not everything")
    }

    // MARK: - Issue #32: reach a second org of the same account; jar discipline when all stored

    @MainActor
    func testManualSignIn_addsSecondOrgOfSameAccount() async {
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-A",
            organizationId: "org-a", organizationName: "Acme", allCookieHeader: "sessionKey=sk-A"))

        mockSession.responseData = #"[{"uuid":"org-a","name":"Acme","email_address":"me@x.com"},{"uuid":"org-b","name":"Beta","email_address":"me@x.com"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("one org stored, one addable must show the picker, got \(result)")
        }
        XCTAssertEqual(orgs.map(\.uuid), ["org-a", "org-b"])

        let completed = auth.completeManualSignIn(org: orgs[1])
        guard case .success(_, let refreshedCount) = completed else {
            return XCTFail("adding org-b should succeed, got \(completed)")
        }
        XCTAssertEqual(auth.accountStore.accounts.count, 2, "both orgs of the account persist as separate accounts")
        XCTAssertTrue(auth.accountStore.accounts.contains { $0.organizationId == "org-a" })
        XCTAssertTrue(auth.accountStore.accounts.contains { $0.organizationId == "org-b" })
        // The manual picker's ADD branch also repairs the siblings it enumerated (R2, issue #41).
        // This route ran unasserted: the pick was checked for success and the two entries for
        // presence, so dropping the sibling loop from the add branch left everything green while a
        // user who added their second org kept a dead session on the first (review finding).
        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-a" }?.sessionKey, "sk-fresh",
                       "the stored sibling gets the pasted credentials in the same action")
        XCTAssertEqual(refreshedCount, 1,
                       "one entry repaired: org-b was added, and an add is not a repair")
    }

    @MainActor
    func testManualSignIn_pickingStoredOrgReactivatesNoDuplicate() async {
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-old",
            organizationId: "org-a", allCookieHeader: "sessionKey=sk-old"))

        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-new; __cf_bm=cf")
        guard case .needsOrgChoice(let orgs) = result else { return XCTFail("expected picker, got \(result)") }
        // Re-pick org-a (already stored) to refresh it.
        let completed = auth.completeManualSignIn(org: orgs[0])
        guard case .success = completed else { return XCTFail("reactivating org-a should succeed") }
        XCTAssertEqual(auth.accountStore.accounts.count, 1, "reactivate, not duplicate")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-new", "session refreshed")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_activeMatched_refreshesJarBranchA() async {
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        // Both orgs of the account are stored; the org-a account is active with STALE cookies.
        let a = Account(email: "me@x.com", sessionKey: "sk-stale", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-stale; __cf_bm=cf-stale")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b",
                        organizationId: "org-b", allCookieHeader: "sessionKey=sk-b")
        _ = auth.accountStore.addAccount(b)
        auth.accountStore.switchTo(a.id)
        XCTAssertEqual(jarSessionKey(), "sk-stale", "precondition: jar holds the active account's stale cookies")
        var authSuccessCount = 0
        auth.onAuthSuccess = { authSuccessCount += 1 }

        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 2, activeAccountRefreshed: true))
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id, "active account unchanged, no switch")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "the active account's stored session is refreshed to the pasted value")
        // Issue #41: the sibling is repaired by the SAME paste. It used to keep sk-b and need a
        // second paste after switching org in Settings.
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh",
                       "the non-active sibling is refreshed by the same paste")
        XCTAssertEqual(jarSessionKey(), "sk-fresh",
                       "Branch A: the shared jar serves the FRESH cookies, not the stale snapshot (no restore)")
        XCTAssertEqual(authSuccessCount, 1,
                       "the active entry was refreshed, so polling is restarted exactly once (KTD2)")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_activeNotInList_restoresJarBranchB() async {
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        // Active account C is unrelated to the pasted account (orgs a, b), both already stored.
        let c = Account(email: "c@other.com", sessionKey: "sk-C", organizationId: "org-c",
                        allCookieHeader: "sessionKey=sk-C; __cf_bm=cf-C")
        _ = auth.accountStore.addAccount(c)
        let a = Account(email: "me@x.com", sessionKey: "sk-a", organizationId: "org-a", allCookieHeader: "sessionKey=sk-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b", organizationId: "org-b", allCookieHeader: "sessionKey=sk-b")
        _ = auth.accountStore.addAccount(b)
        auth.accountStore.switchTo(c.id)
        XCTAssertEqual(jarSessionKey(), "sk-C", "precondition: jar holds active account C")
        var authSuccessCount = 0
        auth.onAuthSuccess = { authSuccessCount += 1 }

        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 2, activeAccountRefreshed: false))
        XCTAssertEqual(auth.accountStore.activeAccountId, c.id, "active account C is unchanged, no silent switch")
        // Issue #41: BOTH background entries are repaired now, not only the first match.
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "background org-a is refreshed")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh",
                       "background org-b is refreshed by the same paste")
        XCTAssertEqual(jarSessionKey(), "sk-C",
                       "Branch B: the real active account C keeps serving its own cookies (jar restored)")
        XCTAssertEqual(authSuccessCount, 0,
                       "the viewed account was not among those repaired, so nothing restarts its polling")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_threeOrgs_refreshesEveryStoredEntry() async {
        // AE1/R1: one paste repairs every stored org those credentials enumerate. Before issue #41
        // only the matched entry was written and the other two kept their dead keys, so the user
        // had to switch org in Settings and paste the same credentials a second time.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-old"))
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 3, activeAccountRefreshed: true))
        for uuid in ["org-a", "org-b", "org-c"] {
            let acct = auth.accountStore.accounts.first { $0.organizationId == uuid }
            XCTAssertEqual(acct?.sessionKey, "sk-fresh", "\(uuid) must hold the pasted key, not its own stale one")
            XCTAssertEqual(acct?.allCookieHeader, "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                           "\(uuid) takes the fresh cookie header too, not only the key")
        }
    }

    @MainActor
    func testManualSignIn_allOrgsStored_activeOrderedLast_sameOutcome() async {
        // The fixtures elsewhere make the FIRST added entry active, which hides any dependence on
        // stored order. Here the active entry is written last by the loop; the outcome must be
        // identical, because the gate reads the refreshed id set and not the first write (KTD1).
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        var ids: [String: UUID] = [:]
        for uuid in ["org-a", "org-b", "org-c"] {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old")
            _ = auth.accountStore.addAccount(acct)
            ids[uuid] = acct.id
        }
        auth.accountStore.switchTo(ids["org-c"]!)
        var authSuccessCount = 0
        auth.onAuthSuccess = { authSuccessCount += 1 }

        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 3, activeAccountRefreshed: true))
        XCTAssertEqual(auth.accountStore.activeAccountId, ids["org-c"], "still no switch on the manual path")
        XCTAssertEqual(jarSessionKey(), "sk-fresh",
                       "the last-written entry is the active one, so the jar keeps the fresh cookies")
        XCTAssertEqual(authSuccessCount, 1, "the active entry was refreshed, wherever it sits in the array")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_unrelatedEmailEntryUntouched() async {
        // AE4: a second claude.ai login's entry is not in the returned org list, so the refresh
        // cannot reach it and its stored credentials survive byte for byte.
        let auth = makeAuthManager()
        let mine = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                           allCookieHeader: "sessionKey=sk-a-old")
        _ = auth.accountStore.addAccount(mine)
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-b-old",
            organizationId: "org-b", allCookieHeader: "sessionKey=sk-b-old"))
        let theirs = Account(email: "other@y.com", sessionKey: "sk-other", organizationId: "org-other",
                             allCookieHeader: "sessionKey=sk-other; __cf_bm=cf-other")
        _ = auth.accountStore.addAccount(theirs)
        auth.accountStore.switchTo(mine.id)

        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 2, activeAccountRefreshed: true),
                       "only the two listed orgs are repaired; the other login's entry is not counted")
        let after = auth.accountStore.accounts.first { $0.id == theirs.id }
        XCTAssertEqual(after?.sessionKey, "sk-other", "the other login's key is untouched")
        XCTAssertEqual(after?.allCookieHeader, "sessionKey=sk-other; __cf_bm=cf-other",
                       "and so is its cookie header")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_leavesStoredOrgSetUnchanged() async {
        // R4: repair only. The refresh adds no org, removes none, and reorders none.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        let before = auth.accountStore.accounts.map(\.organizationId)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.count, 3, "no entry added or removed by a refresh")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), before,
                       "the stored orgs are the same, in the same order")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_firesSuccessCallbackOncePerPaste() async {
        // KTD2: onAuthSuccess is wired to the polling service's account switch, which clears the
        // cached usage and chains a restart. Three matching entries must still fire it once, or the
        // popover blanks three times and three restarts race.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        var authSuccessCount = 0
        auth.onAuthSuccess = { authSuccessCount += 1 }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(authSuccessCount, 1, "one paste, one success callback, however many entries it repaired")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_threeOrgs_confirmationNamesTheCount() async {
        // AE2 (R6). This branch is taken at any N >= 2, as it always was, but the result no longer
        // stops at "which branch": it carries the number the user is shown. Before #41 the message
        // was "Refreshed the session" while two of the three entries still held dead keys.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)"))
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf")

        guard case .alreadySignedInAllOrgs(let count, let activeRefreshed) = result else {
            return XCTFail("expected the all-already-stored branch, got \(result)")
        }
        XCTAssertEqual(count, 3, "all three stored entries were repaired by the one paste")
        XCTAssertTrue(activeRefreshed, "the first added entry is active and its org is in the list")
        // Settings builds its status line from exactly these two values, so the message the user
        // reads is asserted here (there are no view-body tests in this project, KTD9).
        XCTAssertEqual(AuthManager.repairConfirmation(refreshedCount: count,
                                                      viewedAccountRepaired: activeRefreshed),
                       "Refreshed 3 organizations.")
    }

    @MainActor
    func testManualSignIn_atEntryLimit_allOrgsStored_repairsRatherThanReportingTheLimit() async {
        // F5 (R7/R9): a full store is the case where the paste box used to be hidden, so this route
        // was unreachable exactly when it was needed most. A refresh consumes no slot, so being at
        // the limit is irrelevant here: every stored entry is repaired and none is added.
        let auth = makeAuthManager()
        var stored: [Account] = []
        for i in 0..<AccountStore.maxAccounts {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(i)-old", organizationId: "org-\(i)",
                               allCookieHeader: "sessionKey=sk-\(i)-old; __cf_bm=cf-\(i)")
            XCTAssertTrue(auth.accountStore.addAccount(acct), "fixture must fill the store to the limit")
            stored.append(acct)
        }
        let listed = stored.map { #"{"uuid":"\#($0.organizationId)"}"# }
        mockSession.responseData = "[\(listed.joined(separator: ","))]".data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: AccountStore.maxAccounts,
                                                       activeAccountRefreshed: true),
                       "a full store still refreshes; it must not report the add limit")
        XCTAssertEqual(auth.accountStore.accounts.count, AccountStore.maxAccounts, "nothing added")
        for acct in stored {
            XCTAssertEqual(auth.accountStore.accounts.first { $0.id == acct.id }?.sessionKey, "sk-fresh",
                           "\(acct.organizationId) is repaired even with every slot taken")
        }
    }

    // MARK: - Issue #41 U3: the manual PICKER route repairs the picked org's stored siblings
    // The picker appears when at least one org is addable (issue #32). Picking a stored org used
    // to repair only that one, so a user with two stored orgs and a third visible had to pick,
    // paste, switch org in Settings and paste again. The sibling loop runs behind the success
    // check and after switchTo (KTD3), reading the org list carried on the pending context (KTD5).

    @MainActor
    func testCompleteManualSignIn_pickingStoredOrg_refreshesStoredSiblings() async {
        // AE3: two orgs stored, a third visible but never added. Picking a stored org repairs its
        // stored sibling in the same action, and does NOT add the unstored org (R4, D1).
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("one addable org must still show the picker, got \(result)")
        }

        let completed = auth.completeManualSignIn(org: orgs[0])
        guard case .success = completed else {
            return XCTFail("picking the stored org-a should succeed, got \(completed)")
        }
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "the picked entry is refreshed, as it always was")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh",
                       "and its stored sibling is repaired by the same pick (R2, issue #41)")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.allCookieHeader,
                       "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                       "the sibling takes the fresh cookie header too, not only the key")
        XCTAssertEqual(auth.accountStore.accounts.count, 2, "a repair adds no entry")
        XCTAssertFalse(auth.accountStore.accounts.contains { $0.organizationId == "org-c" },
                       "org-c was visible but never stored, and a pick must not add it")
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id,
                       "the pick route switches to the picked org, which is pre-existing behaviour (R3)")
    }

    @MainActor
    func testCompleteManualSignIn_pickingStoredOrg_jarServesPickedAccountNotSibling() async {
        // KTD3 as the jar sees it. A bare-key paste keeps each entry's own non-session cookies
        // (updateSessionKey substitutes the key inside the stored header), so the two entries end
        // up with DIFFERENT __cf_bm values and the jar can say which one primed it. switchTo of the
        // picked account must stay the last jar-touching step; the sibling writes that follow are
        // non-active and therefore jar-neutral.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sk-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("expected the picker, got \(result)")
        }
        _ = auth.completeManualSignIn(org: orgs[0])

        XCTAssertEqual(jarCookie("sessionKey"), "sk-fresh", "the jar serves the freshly pasted key")
        XCTAssertEqual(jarCookie("__cf_bm"), "cf-a",
                       "the jar holds the PICKED account's cookies; a sibling write must not clobber them")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.allCookieHeader,
                       "sessionKey=sk-fresh; __cf_bm=cf-b",
                       "the sibling keeps its own Cloudflare cookies and takes only the fresh key")
    }

    @MainActor
    func testCompleteManualSignIn_atLimitPickingUnstoredOrg_leavesStoredCredentialsUnchanged() async {
        // AE10 / KTD3: the sibling loop sits BEHIND the success check. Picking an org that is not
        // stored while every slot is taken fails, and that failure must leave storage exactly as it
        // was, rather than reporting a limit error having already rewritten several entries.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        var stored: [Account] = []
        for i in 0..<AccountStore.maxAccounts {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(i)-old", organizationId: "org-\(i)",
                               allCookieHeader: "sessionKey=sk-\(i)-old; __cf_bm=cf-\(i)")
            XCTAssertTrue(auth.accountStore.addAccount(acct), "fixture must fill the store to the limit")
            stored.append(acct)
        }
        // Every stored org plus one that is not stored, so the picker appears rather than the
        // all-already-stored refresh.
        let listed = stored.map { #"{"uuid":"\#($0.organizationId)"}"# } + [#"{"uuid":"org-new"}"#]
        mockSession.responseData = "[\(listed.joined(separator: ","))]".data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("an addable org means the picker, got \(result)")
        }
        guard let unstored = orgs.first(where: { $0.uuid == "org-new" }) else {
            return XCTFail("the unstored org must be offered in the picker")
        }

        let completed = auth.completeManualSignIn(org: unstored)

        XCTAssertEqual(completed, .accountLimitReached, "no free slot, so the add fails")
        XCTAssertEqual(auth.accountStore.accounts.count, AccountStore.maxAccounts, "nothing added")
        for acct in stored {
            let after = auth.accountStore.accounts.first { $0.id == acct.id }
            XCTAssertEqual(after?.sessionKey, acct.sessionKey,
                           "\(acct.organizationId) keeps its own key after a failed pick")
            XCTAssertEqual(after?.allCookieHeader, acct.allCookieHeader,
                           "\(acct.organizationId) keeps its own cookie header after a failed pick")
        }
        XCTAssertEqual(jarSessionKey(), stored[0].sessionKey,
                       "and the active account's jar is left alone by the failure")
    }

    @MainActor
    func testCompleteManualSignIn_pickingLoneStoredOrg_behavesAsBefore() async {
        // The no-sibling case must be exactly what it was before the loop existed: one write, one
        // switch, no new entry. This is the shape most users hit, so it is asserted, not assumed.
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("expected the picker, got \(result)")
        }

        let completed = auth.completeManualSignIn(org: orgs[0])

        guard case .success = completed else { return XCTFail("re-picking org-a should succeed, got \(completed)") }
        XCTAssertEqual(auth.accountStore.accounts.count, 1, "reactivate, not duplicate, and org-b is not added")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh", "the picked entry is refreshed")
        XCTAssertEqual(auth.accountStore.accounts.first?.allCookieHeader, "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                       "and takes the pasted header")
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id, "still switches to the picked org")
    }

    @MainActor
    func testCompleteManualSignIn_pickingStoredOrg_leavesStoredOrgSetUnchanged() async {
        // R4: repair only. Picking a stored org while a fourth is visible adds nothing, removes
        // nothing, and reorders nothing.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        let before = auth.accountStore.accounts.map(\.organizationId)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"},{"uuid":"org-d"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("expected the picker, got \(result)")
        }
        guard let orgB = orgs.first(where: { $0.uuid == "org-b" }) else {
            return XCTFail("org-b must be offered in the picker")
        }

        _ = auth.completeManualSignIn(org: orgB)

        XCTAssertEqual(auth.accountStore.accounts.count, 3, "no entry added or removed by a pick that repairs")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), before,
                       "the stored orgs are the same, in the same order")
        XCTAssertFalse(auth.accountStore.accounts.contains { $0.organizationId == "org-d" },
                       "the visible-but-unstored org stays unstored")
    }

    @MainActor
    func testCompleteManualSignIn_secondCallAfterAPickIsInvalidAndWritesNothing() async {
        // The pending context now carries the org list the sibling loop reads (KTD5), so a stale
        // context must never be reusable: the first pick clears it and a second call is invalid
        // input that repairs nothing. The no-context-at-all case is covered by
        // testCompleteManualSignIn_withoutPendingContextIsInvalid.
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-a-old",
            organizationId: "org-a", allCookieHeader: "sessionKey=sk-a-old"))
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-b-old",
            organizationId: "org-b", allCookieHeader: "sessionKey=sk-b-old"))
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("expected the picker, got \(result)")
        }
        _ = auth.completeManualSignIn(org: orgs[0])
        let afterFirstPick = auth.accountStore.accounts

        let second = auth.completeManualSignIn(org: orgs[1])

        XCTAssertEqual(second, .invalidInput, "the context is consumed by the first pick")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), afterFirstPick.map(\.organizationId),
                       "a second completion adds nothing")
        XCTAssertEqual(auth.accountStore.accounts.map(\.sessionKey), afterFirstPick.map(\.sessionKey),
                       "and rewrites nothing")
    }

    @MainActor
    func testFetchOrganizationId_partialStored_showsPickerNotAutoMatch() async {
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-a",
            organizationId: "org-a", allCookieHeader: "sessionKey=sk-a"))
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        // A captured header is now required to reach the org-selection switch at all (KTD4, #41),
        // so supply one: this test is about which branch the switch takes, not the guard.
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        // No login window in tests, so .needsChoice -> picker returns nil -> graceful failure. The
        // point: it routed to .needsChoice, NOT the removed .autoMatched (which would have silently
        // reactivated org-a and overwritten its sessionKey with sk-fresh — the #32 bug).
        XCTAssertEqual(auth.accountStore.accounts.count, 1, "no account added or removed")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-a",
                       "org-a must NOT be silently reactivated")
    }

    @MainActor
    func testFetchOrganizationId_allStored_refreshesMatchedAndSwitches() async {
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a", allCookieHeader: "sessionKey=sk-a-old")
        _ = auth.accountStore.addAccount(a)
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-b", organizationId: "org-b", allCookieHeader: "sessionKey=sk-b"))
        auth.accountStore.switchTo(a.id)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-a-fresh"
        // Required since KTD4 (#41): a nil captured header now refuses the write outright.
        auth.pendingCookieHeader = "sessionKey=sk-a-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 2, "all-stored: no new account")
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id)
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-a-fresh",
                       "WebView all-stored refreshes the matched account's session")
        XCTAssertEqual(auth.loginState, .idle, "window closes via the success path")
    }

    // MARK: - fetchOrganizationId: Happy Path — single org creates account

    @MainActor
    func testFetchOrganizationId_singleOrgCreatesAccount() async {
        let auth = makeAuthManager()

        let json = """
        [{"uuid": "org-happy-path-123"}]
        """.data(using: .utf8)!

        mockSession.responseData = json
        mockSession.responseStatusCode = 200

        // Set the pending session key (normally set by handleCookieCaptured) and the captured
        // cookie header (normally enumerated from the login WebView's store), which KTD4 (#41)
        // now requires before any credential write.
        auth.pendingSessionKey = "sk-test-fetch-org"
        auth.pendingCookieHeader = "sessionKey=sk-test-fetch-org; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        let store = auth.accountStore
        XCTAssertEqual(store.accounts.count, 1, "Should have created one account")
        XCTAssertEqual(store.accounts.first?.organizationId, "org-happy-path-123")
        XCTAssertEqual(store.accounts.first?.sessionKey, "sk-test-fetch-org")
        XCTAssertEqual(auth.loginState, .idle, "Should return to idle after success")
    }

    // MARK: - fetchOrganizationId: multiple orgs require a window for the picker

    @MainActor
    func testFetchOrganizationId_multipleOrgsWithNoWindowFailsGracefully() async {
        let auth = makeAuthManager()

        let json = """
        [{"uuid": "org-first-111"}, {"uuid": "org-second-222"}]
        """.data(using: .utf8)!

        mockSession.responseData = json
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-multi-org"
        // A header is supplied so the flow reaches the picker; the nil-header refusal (KTD4, #41)
        // is covered separately and would otherwise stop this test short of what it asserts.
        auth.pendingCookieHeader = "sessionKey=sk-multi-org; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        // With multiple orgs and no login window (test context), the org picker
        // returns nil because loginWindowController is nil. This triggers
        // handleOrgDiscoveryFailure, so no account is created.
        let store = auth.accountStore
        XCTAssertEqual(store.accounts.count, 0,
                       "No account created when org picker has no window")
    }

    // MARK: - fetchOrganizationId: Error Path — 401 sets error state

    @MainActor
    func testFetchOrganizationId_401SetsErrorState() async {
        let auth = makeAuthManager()

        mockSession.responseData = Data()
        mockSession.responseStatusCode = 401
        auth.pendingSessionKey = "sk-expired"

        await auth.fetchOrganizationId()

        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Sign-in failed"),
                          "Expected sign-in failure message, got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }

        // pendingSessionKey should be cleared
        XCTAssertNil(auth.pendingSessionKey)
    }

    // MARK: - fetchOrganizationId: Error Path — 403 sets error state

    @MainActor
    func testFetchOrganizationId_403SetsErrorState() async {
        let auth = makeAuthManager()

        mockSession.responseData = Data()
        mockSession.responseStatusCode = 403
        auth.pendingSessionKey = "sk-forbidden"

        await auth.fetchOrganizationId()

        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Sign-in failed"),
                          "Expected sign-in failure message, got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }
    }

    // MARK: - fetchOrganizationId: Error Path — empty orgs array

    @MainActor
    func testFetchOrganizationId_emptyOrgsArraySetsError() async {
        let auth = makeAuthManager()

        let json = "[]".data(using: .utf8)!
        mockSession.responseData = json
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-no-orgs"

        await auth.fetchOrganizationId()

        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("No Claude organizations were found"),
                          "Expected the no-organizations message, got: \(message)")
            XCTAssertTrue(message.contains("Pro or Max"),
                          "Expected the subscription hint folded into the overlay copy, got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }

        XCTAssertNil(auth.pendingSessionKey)
    }

    // MARK: - fetchOrganizationId: Error Path — nil pendingSessionKey

    @MainActor
    func testFetchOrganizationId_nilSessionKeyReturnsToIdle() async {
        let auth = makeAuthManager()

        // Do not set pendingSessionKey
        auth.pendingSessionKey = nil

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(mockSession.capturedRequests.count, 0,
                       "Should not make any network request without a session key")
    }

    // MARK: - fetchOrganizationId: Error Path — network error sets error state

    @MainActor
    func testFetchOrganizationId_networkErrorSetsErrorState() async {
        let auth = makeAuthManager()

        mockSession.responseError = URLError(.notConnectedToInternet)
        auth.pendingSessionKey = "sk-offline"

        await auth.fetchOrganizationId()

        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Connection error"),
                          "Expected connection error message, got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }

        XCTAssertNil(auth.pendingSessionKey)
    }

    // MARK: - fetchOrganizationId: Re-auth updates existing account

    @MainActor
    func testFetchOrganizationId_reAuthUpdatesExistingAccount() async {
        let auth = makeAuthManager()
        let store = auth.accountStore

        // Pre-populate an account with the same org ID
        let existing = Account(
            email: "existing@test.com",
            sessionKey: "sk-old-key",
            organizationId: "org-reauth-456"
        )
        _ = store.addAccount(existing)
        XCTAssertEqual(store.accounts.count, 1)

        // Now simulate re-auth returning the same org
        let json = """
        [{"uuid": "org-reauth-456"}]
        """.data(using: .utf8)!

        mockSession.responseData = json
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-refreshed-key"
        // Required since KTD4 (#41): no captured header means no credential write.
        auth.pendingCookieHeader = "sessionKey=sk-refreshed-key; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        // Should still have one account, not two
        XCTAssertEqual(store.accounts.count, 1)
        XCTAssertEqual(store.accounts.first?.sessionKey, "sk-refreshed-key",
                       "Session key should be updated on re-auth")
        XCTAssertEqual(auth.loginState, .idle)
    }

    // MARK: - Browser sign-in refresh-all + the nil-header guard (U4, R1/R2/R3/R4/R5, issue #41)
    // The WebView path carries its own copy of the repair logic, so it gets its own coverage. Its
    // picker needs a real NSAlert sheet (unavailable headless), which is why the two pick-route
    // scenarios drive `addOrReactivateWebViewAccount` - the tail both the picker and the single-org
    // route fall into - rather than `fetchOrganizationId`.

    @MainActor
    func testFetchOrganizationId_allStored_threeOrgs_refreshesEveryStoredEntry() async {
        // AE11's repair half: one browser sign-in repairs all three stored orgs, not just the one
        // being viewed, and still switches to the matched account as it always did.
        let auth = makeAuthManager()
        var stored: [Account] = []
        for uuid in ["org-a", "org-b", "org-c"] {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
            stored.append(acct)
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        for acct in stored {
            let after = auth.accountStore.accounts.first { $0.id == acct.id }
            XCTAssertEqual(after?.sessionKey, "sk-fresh",
                           "\(acct.organizationId) must be repaired by the one sign-in (R1)")
            XCTAssertEqual(after?.allCookieHeader, "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                           "\(acct.organizationId) takes the captured header, not only the key")
        }
        XCTAssertEqual(auth.accountStore.accounts.count, 3, "a repair adds and removes nothing")
        XCTAssertEqual(auth.accountStore.activeAccountId, stored[0].id,
                       "the matched account is still switched to, which is pre-existing behaviour (R3)")
        XCTAssertEqual(auth.loginState, .idle, "the window closes through the success path")
    }

    @MainActor
    func testFetchOrganizationId_allStored_switchTargetFollowsActivePreferenceNotStoredOrder() async {
        // KTD1: the loop writes in stored order, so if the switch target were taken from the loop
        // the app would switch to org-a here. It must stay `matchedAccount`, which prefers the
        // ACTIVE account whenever its org is in the response (the rule issue #32 made mandatory).
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        auth.accountStore.switchTo(b.id)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.activeAccountId, b.id,
                       "the active account stays active; the switch target is not the loop's first write")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "the non-active sibling is repaired all the same")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh")
    }

    @MainActor
    func testFetchOrganizationId_allStored_unrelatedEmailEntryUntouched() async {
        // AE4 on the browser path: an entry whose org the credentials do not list is not written to,
        // and the jar ends up holding the account this sign-in switched to.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        let z = Account(email: "other@y.com", sessionKey: "sk-z", organizationId: "org-z",
                        allCookieHeader: "sessionKey=sk-z; __cf_bm=cf-z")
        _ = auth.accountStore.addAccount(z)
        auth.accountStore.switchTo(z.id)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        let afterZ = auth.accountStore.accounts.first { $0.id == z.id }
        XCTAssertEqual(afterZ?.sessionKey, "sk-z", "the other email's entry keeps its own key")
        XCTAssertEqual(afterZ?.allCookieHeader, "sessionKey=sk-z; __cf_bm=cf-z",
                       "and its stored header is byte-identical afterwards")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh")
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id,
                       "org-z is not in the response, so the switch target falls back to the first stored match")
        XCTAssertEqual(jarCookie("__cf_bm"), "cf-fresh",
                       "the jar holds the account this sign-in switched to; no restore fights the switch")
    }

    // MARK: - fetchOrganizationId: the failed browser sign-in puts the active account's jar back

    @MainActor
    func testFetchOrganizationId_403RestoresActiveAccountJar() async {
        // The P1 this restore exists for. `ClaudeAPI.makeRequest` primes the SHARED jar with the
        // login window's cookies before the response arrives, so a browser sign-in that then fails
        // used to leave a healthy account polling on a half-signed-in stranger's cookies: 403,
        // authFailed, polling stopped, and no success callback on this route to start it again.
        //
        // Every pre-existing browser failure test left `pendingCookieHeader` nil, which is exactly
        // the case where `makeRequest` does NOT prime, so the suite could not see the bug. This one
        // sets a header, which is what production always has by this point.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        let a = Account(email: "me@x.com", sessionKey: "sk-A", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-A; __cf_bm=cf-A")
        _ = auth.accountStore.addAccount(a)
        auth.accountStore.switchTo(a.id)
        XCTAssertEqual(jarCookie("sessionKey"), "sk-A", "precondition: the jar holds the active account")

        mockSession.responseData = Data()
        mockSession.responseStatusCode = 403
        auth.pendingSessionKey = "sk-stranger"
        auth.pendingCookieHeader = "sessionKey=sk-stranger; __cf_bm=cf-stranger"

        await auth.fetchOrganizationId()

        XCTAssertEqual(jarCookie("sessionKey"), "sk-A",
                       "the abandoned sign-in's cookies must not outlive it in the jar polling reads")
        XCTAssertEqual(jarCookie("__cf_bm"), "cf-A",
                       "the whole stored header goes back, not just the session key")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-A",
                       "and the stored entry itself was never written to")
    }

    @MainActor
    func testFetchOrganizationId_cancelledPickerRestoresActiveAccountJar() async {
        // The same restore reached through the picker door. With no login window the picker resolves
        // nil, which is the same exit a user pressing Cancel takes. That route is the worst case for
        // the jar: the sheet waits on a person, so without the restore the wrong cookies stay live
        // for as long as the user thinks about it, and then stay live after they give up.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        let a = Account(email: "me@x.com", sessionKey: "sk-A", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-A; __cf_bm=cf-A")
        _ = auth.accountStore.addAccount(a)
        auth.accountStore.switchTo(a.id)

        // org-new is unstored, so selectOrg returns .needsChoice and the flow reaches the picker.
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-new"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-stranger"
        auth.pendingCookieHeader = "sessionKey=sk-stranger; __cf_bm=cf-stranger"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 1, "a cancelled pick adds nothing")
        XCTAssertEqual(jarCookie("sessionKey"), "sk-A",
                       "a cancelled pick leaves the active account serving its own cookies")
        XCTAssertEqual(jarCookie("__cf_bm"), "cf-A")
    }

    @MainActor
    func testFetchOrganizationId_allStored_leavesStoredOrgSetUnchanged() async {
        // R4 on the browser all-stored route: repair only, nothing added, removed, or reordered.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        let before = auth.accountStore.accounts.map(\.organizationId)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), before,
                       "the same orgs, in the same order")
        XCTAssertEqual(auth.accountStore.accounts.count, 3)
    }

    @MainActor
    func testFetchOrganizationId_nilCookieHeader_allStoredRouteWritesNothing() async {
        // KTD4: with no captured header the organizations request is authenticated by whatever is
        // in the shared jar, so the response can describe the PREVIOUSLY ACTIVE account. Writing on
        // it would repoint that whole account's entries at a key that is not theirs.
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = nil

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-a-old",
                       "no captured header means no write, on any route")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-b-old")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.allCookieHeader,
                       "sessionKey=sk-a-old; __cf_bm=cf-a", "and stored headers are left alone too")
        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Sign-in could not be completed"),
                          "the refusal must surface as a retryable failure, got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }
    }

    @MainActor
    func testFetchOrganizationId_nilCookieHeader_singleOrgRouteAddsNothing() async {
        // The guard sits before the org-selection switch precisely so it also covers the route that
        // adds a first account, not only the repair routes.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-only"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = nil

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 0, "the single-org add route is guarded too")
        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Sign-in could not be completed"), "got: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }
    }

    @MainActor
    func testFetchOrganizationId_nilCookieHeader_pickRouteRefusesBeforeThePicker() async {
        // The third route the one guard covers. The distinct message is what proves the refusal
        // happened before the picker rather than the picker returning nil for want of a window.
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = nil

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 1, "nothing added")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-a-old", "nothing rewritten")
        if case .error(let message) = auth.loginState {
            XCTAssertTrue(message.contains("Sign-in could not be completed"),
                          "the guard, not the missing picker window, must be what stopped this: \(message)")
        } else {
            XCTFail("Expected .error state, got \(auth.loginState)")
        }
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_pickingStoredOrg_refreshesStoredSiblings() async {
        // Two stored orgs plus one the app has never stored. Picking a stored org in the browser
        // picker repairs its stored sibling in the same action and still does not add org-c (R4, D1).
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        let orgs = ["org-a", "org-b", "org-c"].map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote, "picking a stored org re-authenticates it")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "the picked entry is refreshed, as it always was")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.sessionKey, "sk-fresh",
                       "and its stored sibling is repaired by the same pick (R2, issue #41)")
        XCTAssertEqual(auth.accountStore.accounts.count, 2, "a repair adds no entry")
        XCTAssertFalse(auth.accountStore.accounts.contains { $0.organizationId == "org-c" },
                       "org-c was offered but never stored, and a pick must not add it")
        XCTAssertEqual(auth.accountStore.activeAccountId, a.id,
                       "the browser pick route switches to the picked org (R3)")
        XCTAssertEqual(jarCookie("sessionKey"), "sk-fresh",
                       "the jar ends on the fresh credentials rather than the stale ones it started with")
        // It cannot say WHICH entry primed it, unlike the manual twin below: a browser sign-in
        // carries one captured header, so the picked org and its sibling are written byte-identical
        // and the jar reads the same either way. The pick-vs-sibling ordering is covered by the
        // active-account assertion above (review finding: this message used to claim otherwise).
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_atLimitPickingUnstoredOrg_leavesStoredCredentialsUnchanged() async {
        // KTD3 on the browser path: the sibling loop sits BEHIND the success check. Picking an org
        // that is not stored while every slot is taken fails, and that failure must leave storage
        // exactly as it was rather than reporting a limit error having rewritten several entries.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        var stored: [Account] = []
        for i in 0..<AccountStore.maxAccounts {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(i)-old", organizationId: "org-\(i)",
                               allCookieHeader: "sessionKey=sk-\(i)-old; __cf_bm=cf-\(i)")
            XCTAssertTrue(auth.accountStore.addAccount(acct), "fixture must fill the store to the limit")
            stored.append(acct)
        }
        let orgs = (stored.map(\.organizationId) + ["org-new"]).map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }
        guard let unstored = orgs.first(where: { $0.uuid == "org-new" }) else {
            return XCTFail("fixture must offer the unstored org")
        }

        let wrote = auth.addOrReactivateWebViewAccount(org: unstored, orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertFalse(wrote, "no free slot, so the add fails and the caller reports the limit")
        XCTAssertEqual(auth.accountStore.accounts.count, AccountStore.maxAccounts, "nothing added")
        for acct in stored {
            let after = auth.accountStore.accounts.first { $0.id == acct.id }
            XCTAssertEqual(after?.sessionKey, acct.sessionKey,
                           "\(acct.organizationId) keeps its own key after a failed pick")
            XCTAssertEqual(after?.allCookieHeader, acct.allCookieHeader,
                           "\(acct.organizationId) keeps its own cookie header after a failed pick")
        }
        XCTAssertEqual(jarSessionKey(), stored[0].sessionKey,
                       "and the active account's jar is left alone by the failure")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_pickingStoredOrg_leavesStoredOrgSetUnchanged() async {
        // R4 on the browser pick route: a pick that repairs adds nothing, removes nothing, and
        // reorders nothing, even with a visible org the app has never stored.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        let before = auth.accountStore.accounts.map(\.organizationId)
        let orgs = ["org-a", "org-b", "org-c", "org-d"].map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }

        _ = auth.addOrReactivateWebViewAccount(org: orgs[1], orgs: orgs, sessionKey: "sk-fresh",
                                               cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                               email: "me@x.com")

        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), before,
                       "the stored orgs are the same, in the same order")
        XCTAssertEqual(auth.accountStore.accounts.count, 3, "no entry added or removed")
        XCTAssertFalse(auth.accountStore.accounts.contains { $0.organizationId == "org-d" },
                       "the visible-but-unstored org stays unstored")
    }

    // MARK: - R8 (#41): a bare session-key paste leaves the FRESH key serving requests

    @MainActor
    func testManualSignIn_bareKeyRefreshServesFreshKeyNotStaleHeader() async {
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarCookie(_ name: String) -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == name }?.value
        }
        // One stored org whose captured cookie header has gone stale.
        let a = Account(email: "me@x.com", sessionKey: "sk-stale", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-stale; __cf_bm=cf-1")
        _ = auth.accountStore.addAccount(a)
        XCTAssertEqual(jarCookie("sessionKey"), "sk-stale", "precondition: the jar holds the stale key")

        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        // A bare key parses to a nil cookieHeader, which is what used to leave the stale pair in
        // place: the app reported success and the next poll failed on the dead key.
        let result = await auth.manualSignIn("sk-fresh")

        guard case .success = result else { return XCTFail("expected success, got \(result)") }
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh")
        XCTAssertEqual(jarCookie("sessionKey"), "sk-fresh",
                       "a bare-key paste must not confirm success while the jar still serves the dead key (AE7)")
        XCTAssertEqual(jarCookie("__cf_bm"), "cf-1",
                       "the captured Cloudflare cookie survives the bare-key refresh")
        XCTAssertEqual(auth.accountStore.accounts.count, 1, "refresh only, no org added or removed")
    }

    // MARK: - R6/D6 (#41): a truthful confirmation with a count, on every repair route
    // The three repair routes each carry the count out of the auth layer differently - the manual
    // branches through ManualSignInResult, the WebView path through onSignInConfirmation - but they
    // all render it through the one `repairConfirmation` builder, so the wording cannot drift.
    // AE2 is covered above by testManualSignIn_allOrgsStored_threeOrgs_confirmationNamesTheCount.

    func testRepairConfirmation_oneEntryReadsSingular() {
        // "1 organizations" is the exact defect. The singular is reachable in the product: a
        // response that repeats one org uuid takes the all-already-stored branch with a single
        // matching entry, and the picker route hits it whenever the picked org has no stored sibling.
        XCTAssertEqual(AuthManager.repairConfirmation(refreshedCount: 1, viewedAccountRepaired: true),
                       "Refreshed 1 organization.")
        XCTAssertFalse(AuthManager.repairConfirmation(refreshedCount: 1, viewedAccountRepaired: true)
            .contains("1 organizations"))
        XCTAssertEqual(AuthManager.repairConfirmation(refreshedCount: 2, viewedAccountRepaired: true),
                       "Refreshed 2 organizations.", "and two is still plural")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_duplicateOrgUuid_reportsOneNotTwo() async {
        // The count is the number of ENTRIES repaired, not the length of the response. A repeated
        // uuid must not inflate it into a claim the user can see is wrong.
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-a-old",
            organizationId: "org-a", allCookieHeader: "sessionKey=sk-a-old"))
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 1, activeAccountRefreshed: true),
                       "one stored entry was repaired, however many times its org was listed")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_activeNotRefreshed_messageSaysSoAndNamesTheNextStep() async {
        // AE5's message half (D6). The paste repaired two background entries and deliberately left
        // the account being viewed alone, so a bare count would be a false claim printed while the
        // menu bar still shows that account's failure marker.
        let auth = makeAuthManager()
        let c = Account(email: "c@other.com", sessionKey: "sk-C", organizationId: "org-c",
                        allCookieHeader: "sessionKey=sk-C; __cf_bm=cf-C")
        _ = auth.accountStore.addAccount(c)
        for uuid in ["org-a", "org-b"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        auth.accountStore.switchTo(c.id)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        guard case .alreadySignedInAllOrgs(let count, let activeRefreshed) = result else {
            return XCTFail("expected the all-already-stored branch, got \(result)")
        }
        XCTAssertEqual(count, 2)
        XCTAssertFalse(activeRefreshed, "account C's org is not in the response, so C was not repaired")
        let message = AuthManager.repairConfirmation(refreshedCount: count, viewedAccountRepaired: activeRefreshed)
        XCTAssertNotEqual(message, "Refreshed 2 organizations.",
                          "the count alone would claim the viewed account was repaired when it was not")
        XCTAssertTrue(message.contains("not the one you're viewing"),
                      "the message must say the viewed account was left alone, got: \(message)")
        XCTAssertTrue(message.contains("switch to a refreshed one") && message.contains("cookie header"),
                      "and it must name what to do next, not leave the user at a failure marker: \(message)")
    }

    @MainActor
    func testCompleteManualSignIn_pickRouteReportsACountNotABareSuccess() async {
        // AE3's message half. Picking a stored org repairs its stored sibling too, so the pick must
        // report two. Before the count travelled with .success this route confirmed "Signed in as X"
        // and said nothing at all about the sibling it had just rescued.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        let discovered = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = discovered else {
            return XCTFail("one addable org means the picker, got \(discovered)")
        }

        let completed = auth.completeManualSignIn(org: orgs[0])

        guard case .success(let name, let count) = completed else {
            return XCTFail("picking the stored org-a should succeed, got \(completed)")
        }
        XCTAssertEqual(count, 2, "the picked entry and its stored sibling both got fresh credentials")
        // The sentence Settings prints, built by the function Settings calls. It used to be
        // concatenated here instead, so it proved only that the name came back - deleting the repair
        // half of the status line left this green while the picker route went back to confirming
        // "Signed in as X" over silently rescued siblings (review finding).
        XCTAssertEqual(AuthManager.signInConfirmation(name: name, refreshedCount: count),
                       "Signed in as me@x.com. Refreshed 2 organizations.")
    }

    @MainActor
    func testCompleteManualSignIn_pickingAnUnstoredOrg_reportsNothingRepaired() async {
        // The other half of the same rule: adding an org the app never stored repairs nothing, so
        // the count is zero and Settings keeps the plain "Signed in as X" it always showed.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        let discovered = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = discovered else {
            return XCTFail("expected the picker, got \(discovered)")
        }

        let completed = auth.completeManualSignIn(org: orgs[0])

        guard case .success(let name, let count) = completed else {
            return XCTFail("adding org-a should succeed, got \(completed)")
        }
        XCTAssertEqual(count, 0, "a brand-new entry is an add, not a repair")
        XCTAssertEqual(AuthManager.signInConfirmation(name: name, refreshedCount: count),
                       "Signed in as \(name).",
                       "nothing was repaired, so the status line stays the plain one the paste box always showed")
    }

    @MainActor
    func testFetchOrganizationId_allStored_threeOrgs_reportsTheCount() async {
        // AE11's message half. The WebView path returns no result to Settings and closes its window
        // on success, so the count leaves through onSignInConfirmation instead. The app wires that
        // to a one-line alert; the test asserts the message rather than presenting it.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b", "org-c"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(confirmations, ["Refreshed 3 organizations."],
                       "one browser sign-in, one confirmation, naming every entry it repaired")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_pickingStoredOrg_reportsPickedPlusSiblings() async {
        // The browser picker route reports too, not only the all-already-stored route. The picked
        // org was stored, so it counts alongside the sibling the same sign-in rescued.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        let orgs = ["org-a", "org-b", "org-c"].map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }

        _ = auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-fresh",
                                               cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                               email: "me@x.com")

        XCTAssertEqual(confirmations, ["Refreshed 2 organizations."],
                       "the picked entry plus the sibling repaired behind it")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_singleOrgReAuth_staysSilent() async {
        // The WebView confirmation is a modal, so it fires only when the sign-in repaired more than
        // the org the user signed in to. An ordinary single-org re-auth has no news in it and must
        // not start charging a click for one. The manual path states the count even at one, because
        // it writes to a status line it was already writing to.
        let auth = makeAuthManager()
        _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-a-old",
            organizationId: "org-a", allCookieHeader: "sessionKey=sk-a-old"))
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        let orgs = [Organization(uuid: "org-a", name: nil, billingType: nil)]

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote, "the re-auth still happens")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh")
        XCTAssertEqual(confirmations, [], "nothing beyond the org signed in to was repaired")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_addingAnOrgThatRepairsOneSibling_reportsIt() async {
        // The add branch counts differently from the re-auth branch: the org signed in to is newly
        // stored, so one repaired sibling is a total of one. A single threshold read against both
        // counts silenced exactly this case, so a browser sign-in fixed the user's other org and told
        // them nothing while the paste box reported the same event (R6, review finding).
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        let orgs = ["org-a", "org-b"].map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[1], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote, "org-b is unstored and there is a free slot, so it is added")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.sessionKey, "sk-fresh",
                       "the stored sibling really was rewritten - that is the news being reported")
        XCTAssertEqual(confirmations, ["Refreshed 1 organization."],
                       "one stored entry rewritten, stated singular, on the same terms as the paste box")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_addingAnOrg_doesNotCountItselfAmongTheRepaired() async {
        // The count is stored entries actually rewritten, so adding an org alongside two repaired
        // siblings reads two, not three. Counting the added org would claim the app repaired an entry
        // it had never stored.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
        }
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        let orgs = ["org-a", "org-b", "org-c"].map {
            Organization(uuid: $0, name: nil, billingType: nil)
        }

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[2], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote, "org-c is added")
        XCTAssertEqual(auth.accountStore.accounts.count, 3, "the two siblings plus the org just added")
        for uuid in ["org-a", "org-b"] {
            XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == uuid }?.sessionKey, "sk-fresh",
                           "\(uuid) was rewritten, so the number reported must include it")
        }
        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-c" }?.sessionKey, "sk-fresh",
                       "the added org holds the same credentials, it was just never stored before")
        XCTAssertEqual(auth.accountStore.activeAccountId,
                       auth.accountStore.accounts.first { $0.organizationId == "org-c" }?.id,
                       "the browser pick route ends on the org the user chose (R3), not on the sibling the loop wrote last")
        XCTAssertEqual(confirmations, ["Refreshed 2 organizations."],
                       "two stored entries were rewritten; the third was added, not repaired")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_firstAddWithNoSiblings_staysSilent() async {
        // The lower edge of the add branch. A first sign-in stores one org and repairs nothing, so
        // there is no news and the modal must not fire - the same rule the single-org re-auth test
        // pins on the other branch, which is where the threshold lives now.
        let auth = makeAuthManager()
        var confirmations: [String] = []
        auth.onSignInConfirmation = { confirmations.append($0) }
        let orgs = [Organization(uuid: "org-a", name: nil, billingType: nil)]

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote, "the account is stored")
        XCTAssertEqual(confirmations, [], "nothing was repaired, so there is nothing to report")
    }

    // MARK: - Issue #41 (R11): polling pauses across the network windows of a sign-in
    // The failure this prevents is a race, so a test that calls these functions in order proves
    // nothing about it. What is testable here is the invariant - every exit of both functions
    // resumes - and the ordering the invariant rests on, that the suspend precedes the first jar
    // write. The mechanism itself, an in-flight poll not being answered with the pasted
    // credentials, is exercised in UsageServiceTests where the poll lives.

    /// Build an AuthManager on its OWN storage prefix, so the cases inside one test do not inherit
    /// each other's stored accounts, record the pause callbacks in order, run `body`, and hand the
    /// recorded sequence back. The sequence and not a pair of counters, because "the pause is not
    /// held across the picker" is an ordering claim.
    @MainActor
    private func pauseEvents(prefix: String, _ body: (AuthManager) async -> Void) async -> [String] {
        let storage = StorageService(defaults: defaults, prefix: prefix)
        let accountStore = AccountStore(storage: storage)
        let auth = AuthManager(storage: storage, accountStore: accountStore, session: mockSession)
        var events: [String] = []
        auth.onSuspendPolling = { events.append("suspend") }
        auth.onResumePolling = { events.append("resume") }
        await body(auth)
        return events
    }

    @MainActor
    func testManualSignIn_everyExitResumesPolling() async {
        // A missed resume leaves polling dead until the app is restarted, which is worse than the
        // race the pause fixes, so the assertion is the invariant walked over every exit this
        // function can actually reach.
        let paste = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        // Invalid input: manualSignIn returns before discovery, so nothing is ever suspended.
        let invalid = await pauseEvents(prefix: "u9a_") { auth in
            let result = await auth.manualSignIn("   ")
            XCTAssertEqual(result, .invalidInput)
        }
        XCTAssertEqual(invalid, [], "the parse failure returns before the jar is touched, so there is no pause to undo")

        let authFailed = await pauseEvents(prefix: "u9b_") { auth in
            mockSession.responseData = Data()
            mockSession.responseStatusCode = 401
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .authFailed(suggestFullHeader: false))
        }
        XCTAssertEqual(authFailed, ["suspend", "resume"], "a rejected paste must not leave polling stopped")

        let noOrgs = await pauseEvents(prefix: "u9c_") { auth in
            mockSession.responseData = "[]".data(using: .utf8)!
            mockSession.responseStatusCode = 200
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .noOrganizations)
        }
        XCTAssertEqual(noOrgs, ["suspend", "resume"])

        let pickerShown = await pauseEvents(prefix: "u9d_") { auth in
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            guard case .needsOrgChoice = await auth.manualSignIn(paste) else {
                return XCTFail("expected the picker route")
            }
        }
        XCTAssertEqual(pickerShown, ["suspend", "resume"],
                       "handing off to the picker resumes: a picker waits on a person and can sit open indefinitely (KTD8)")

        let branchA = await pauseEvents(prefix: "u9e_") { auth in
            for uuid in ["org-a", "org-b"] {
                _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                    organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
            }
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 2, activeAccountRefreshed: true))
        }
        XCTAssertEqual(branchA, ["suspend", "resume"])

        let branchB = await pauseEvents(prefix: "u9f_") { auth in
            // Active account C is unrelated to the pasted account, so it is deliberately left
            // unrepaired - and this is the route that fires no success callback, so the resume is
            // the ONLY thing that starts polling again.
            _ = auth.accountStore.addAccount(Account(email: "c@other.com", sessionKey: "sk-C",
                organizationId: "org-c", allCookieHeader: "sessionKey=sk-C"))
            for uuid in ["org-a", "org-b"] {
                _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                    organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
            }
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .alreadySignedInAllOrgs(refreshedCount: 2, activeAccountRefreshed: false))
        }
        XCTAssertEqual(branchB, ["suspend", "resume"])

        let added = await pauseEvents(prefix: "u9g_") { auth in
            mockSession.responseData = #"[{"uuid":"org-solo"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            guard case .success = await auth.manualSignIn(paste) else {
                return XCTFail("expected the single-org add to succeed")
            }
        }
        XCTAssertEqual(added, ["suspend", "resume"])

        let connectionError = await pauseEvents(prefix: "u9h_") { auth in
            // 200 with a body that is not an org array: the decode throws into the catch.
            mockSession.responseData = "not json".data(using: .utf8)!
            mockSession.responseStatusCode = 200
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .connectionError)
        }
        XCTAssertEqual(connectionError, ["suspend", "resume"])

        let atLimit = await pauseEvents(prefix: "u9i_") { auth in
            for i in 0..<AccountStore.maxAccounts {
                _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(i)",
                    organizationId: "org-\(i)", allCookieHeader: "sessionKey=sk-\(i)"))
            }
            mockSession.responseData = #"[{"uuid":"org-new"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            let result = await auth.manualSignIn(paste)
            XCTAssertEqual(result, .accountLimitReached)
        }
        XCTAssertEqual(atLimit, ["suspend", "resume"])
    }

    @MainActor
    func testCompleteManualSignIn_everyExitResumesPolling() async {
        // The second network window of the manual flow. A pause taken in the discovery function and
        // resumed only there would leave these writes unprotected, so this function suspends for
        // itself - and therefore has to resume on all three of its exits.
        let paste = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        let picked = await pauseEvents(prefix: "u9j_") { auth in
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            guard case .needsOrgChoice(let orgs) = await auth.manualSignIn(paste) else {
                return XCTFail("expected the picker route")
            }
            guard case .success = auth.completeManualSignIn(org: orgs[0]) else {
                return XCTFail("expected the pick to add the org")
            }
        }
        XCTAssertEqual(picked, ["suspend", "resume", "suspend", "resume"],
                       "two separate pauses, one per network window, with the picker sitting BETWEEN them unpaused (KTD8)")

        let limitReached = await pauseEvents(prefix: "u9k_") { auth in
            // At the entry limit, with one un-stored org in the list so the picker appears and the
            // pick then fails on the limit.
            for i in 0..<AccountStore.maxAccounts {
                _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(i)",
                    organizationId: "org-\(i)", allCookieHeader: "sessionKey=sk-\(i)"))
            }
            mockSession.responseData = #"[{"uuid":"org-0"},{"uuid":"org-new"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            guard case .needsOrgChoice(let orgs) = await auth.manualSignIn(paste) else {
                return XCTFail("expected the picker route")
            }
            XCTAssertEqual(auth.completeManualSignIn(org: orgs[1]), .accountLimitReached)
        }
        XCTAssertEqual(limitReached, ["suspend", "resume", "suspend", "resume"],
                       "the limit failure is still an exit, and it still resumes")

        let noContext = await pauseEvents(prefix: "u9l_") { auth in
            let org = Organization(uuid: "org-x", name: nil, billingType: nil)
            XCTAssertEqual(auth.completeManualSignIn(org: org), .invalidInput)
        }
        XCTAssertEqual(noContext, ["suspend", "resume"],
                       "the pair sits above the pending-context guard, so even the programming-error exit resumes")
    }

    @MainActor
    func testManualSignIn_thrownRequestStillResumesPolling() async {
        // The catch exit. `defer` is what makes this hold: a resume written at the end of the do
        // block is skipped by exactly this path, and polling would stay dead after a sign-in
        // attempt that failed on connectivity.
        mockSession.responseError = URLError(.notConnectedToInternet)
        let events = await pauseEvents(prefix: "u9m_") { auth in
            let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
            XCTAssertEqual(result, .connectionError)
        }
        XCTAssertEqual(events, ["suspend", "resume"])
    }

    @MainActor
    func testManualSignIn_suspendsBeforeTheJarIsPrimed() async {
        // The ordering IS the property R11 rests on: a suspend taken after the jar has been
        // re-primed leaves open exactly the window the pause exists to close. Recorded by reading,
        // from inside the suspend callback, the jar the pause is racing - if the suspend ran first,
        // the jar still serves the account that was active when the paste began.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        _ = auth.accountStore.addAccount(x)
        auth.accountStore.switchTo(x.id)
        XCTAssertEqual(jarSessionKey(), "sk-X", "precondition: the jar holds the active account")

        var jarAtSuspend: [String?] = []
        auth.onSuspendPolling = { jarAtSuspend.append(jarSessionKey()) }
        mockSession.responseData = #"[{"uuid":"org-X"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        guard case .success = result else { return XCTFail("expected the re-auth to land, got \(result)") }
        XCTAssertEqual(jarAtSuspend, ["sk-X"],
                       "polling was suspended while the jar still held the old cookies, so the suspend came FIRST")
        XCTAssertEqual(jarSessionKey(), "sk-fresh",
                       "and the prime really did happen afterwards, so the assertion above is not vacuous")
    }

    @MainActor
    func testFetchOrganizationId_everyExitResumesPolling() async {
        // The browser path is the normal way in (D3), and it primes the same shared jar the manual
        // path does, so R11 covers it too. Same invariant as the manual tests: every exit resumes,
        // because a missed resume leaves polling dead until the app restarts.
        let header = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        let authFailed = await pauseEvents(prefix: "u9n_") { auth in
            mockSession.responseData = Data()
            mockSession.responseStatusCode = 401
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = header
            await auth.fetchOrganizationId()
            XCTAssertEqual(auth.loginState, .error("Sign-in failed. Please try again."))
        }
        XCTAssertEqual(authFailed, ["suspend", "resume"], "a rejected sign-in must not leave polling stopped")

        let noOrgs = await pauseEvents(prefix: "u9o_") { auth in
            mockSession.responseData = "[]".data(using: .utf8)!
            mockSession.responseStatusCode = 200
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = header
            await auth.fetchOrganizationId()
        }
        XCTAssertEqual(noOrgs, ["suspend", "resume"])

        let refusedNilHeader = await pauseEvents(prefix: "u9p_") { auth in
            // The KTD4 refusal: no captured header, so nothing is written - but the suspend was
            // already taken, and it still has to be undone.
            mockSession.responseData = #"[{"uuid":"org-solo"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = nil
            await auth.fetchOrganizationId()
            XCTAssertEqual(auth.accountStore.accounts.count, 0)
        }
        XCTAssertEqual(refusedNilHeader, ["suspend", "resume"])

        let added = await pauseEvents(prefix: "u9q_") { auth in
            mockSession.responseData = #"[{"uuid":"org-solo"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = header
            await auth.fetchOrganizationId()
            XCTAssertEqual(auth.accountStore.accounts.count, 1, "expected the single-org add to land")
        }
        XCTAssertEqual(added, ["suspend", "resume"])

        let allStored = await pauseEvents(prefix: "u9r_") { auth in
            for uuid in ["org-a", "org-b"] {
                _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old",
                    organizationId: uuid, allCookieHeader: "sessionKey=sk-\(uuid)-old"))
            }
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = header
            await auth.fetchOrganizationId()
            XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh", "expected the repair route")
        }
        XCTAssertEqual(allStored, ["suspend", "resume"],
                       "the success route fires onAuthSuccess before this resume, which restarts polling itself - the resume is then a no-op, not a second poll")

        let picker = await pauseEvents(prefix: "u9s_") { auth in
            // One stored org and one unstored, so the flow hands off to the picker. Headless there
            // is no login window, so the picker resolves nil - the cancel exit.
            _ = auth.accountStore.addAccount(Account(email: "me@x.com", sessionKey: "sk-a-old",
                organizationId: "org-a", allCookieHeader: "sessionKey=sk-a-old"))
            mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-new"}]"#.data(using: .utf8)!
            mockSession.responseStatusCode = 200
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = header
            await auth.fetchOrganizationId()
        }
        XCTAssertEqual(picker, ["suspend", "resume", "suspend", "resume"],
                       "two pauses, one per network window, with the NSAlert sheet sitting BETWEEN them unpaused: it waits on a person and can sit open until the login timeout (KTD8)")
    }

    @MainActor
    func testFetchOrganizationId_thrownRequestStillResumesPolling() async {
        // The catch exit on the browser path. Kept separate because `responseError` on the shared
        // mock would leak into the cases above.
        mockSession.responseError = URLError(.notConnectedToInternet)
        let events = await pauseEvents(prefix: "u9t_") { auth in
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"
            await auth.fetchOrganizationId()
            XCTAssertEqual(auth.loginState, .error("Connection error. Please try again."))
        }
        XCTAssertEqual(events, ["suspend", "resume"])
    }

    @MainActor
    func testFetchOrganizationId_suspendsBeforeTheJarIsPrimed() async {
        // Browser-path twin of testManualSignIn_suspendsBeforeTheJarIsPrimed. The ordering is the
        // property R11 rests on: a suspend taken after the jar has been re-primed leaves open
        // exactly the window the pause exists to close. Read from inside the suspend callback,
        // because the jar is the thing being raced.
        let auth = makeAuthManager()
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        let x = Account(email: "x@test.com", sessionKey: "sk-X", organizationId: "org-X",
                        allCookieHeader: "sessionKey=sk-X; __cf_bm=cf-X")
        _ = auth.accountStore.addAccount(x)
        auth.accountStore.switchTo(x.id)
        XCTAssertEqual(jarSessionKey(), "sk-X", "precondition: the jar holds the active account")

        var jarAtSuspend: [String?] = []
        auth.onSuspendPolling = { jarAtSuspend.append(jarSessionKey()) }
        mockSession.responseData = #"[{"uuid":"org-X"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(jarAtSuspend, ["sk-X"],
                       "polling was suspended while the jar still held the old cookies, so the suspend came FIRST")
        XCTAssertEqual(jarSessionKey(), "sk-fresh",
                       "and the prime really did happen afterwards, so the assertion above is not vacuous")
    }

    // MARK: - A refusal that is not about the credentials, and API organizations

    private static let regionRefusal = (status: 403, body: Data(#"{"type":"error","error":{"type":"permission_error","message":"Claude isn't available in your region.","details":{"error_code":"region_unavailable"}}}"#.utf8),
                                        headers: [String: String]?.none, message: "Claude isn't available in your region. Check your VPN, then try again.")
    private static let cloudflareRefusal = (status: 403, body: Data("<!DOCTYPE html><title>Just a moment...</title>".utf8),
                                            headers: Optional(["cf-mitigated": "challenge", "Content-Type": "text/html; charset=UTF-8"]),
                                            message: "Claude is blocking this connection. This can happen on a VPN or shared network. Please try again.")

    @MainActor
    func testSignIn_regionBlockOrCloudflareCheck_isNamedAndLeavesTheActiveAccountsCookies() async {
        for refusal in [Self.regionRefusal, Self.cloudflareRefusal] {
            mockSession.responseStatusCode = refusal.status
            mockSession.responseData = refusal.body
            mockSession.responseHeaders = refusal.headers
            for route in Route.allCases {
                let auth = appStoring(("me@x.com", "org-old", "sk-old"))

                let outcome = await signIn(auth, key: "sk-new", by: route)

                XCTAssertEqual(outcome, .stopped(refusal.message), "\(route)")
                XCTAssertEqual(jarSessionKey(), "sk-old", "\(route)")
                XCTAssertEqual(rows(auth), ["me@x.com org-old sk-old"], "\(route)")
            }
        }
    }

    @MainActor
    func testWindowSignIn_tryAgainAfterARegionBlockOrCloudflareCheck_reusesTheCapturedSession() async {
        answer("sk-new", account: .email("me@x.com"))
        for refusal in [Self.regionRefusal, Self.cloudflareRefusal] {
            let auth = appStoring()
            let config = WKWebViewConfiguration()
            config.websiteDataStore = .nonPersistent()
            let webView = LoadRecordingWebView(frame: .zero, configuration: config)
            let cookies = config.websiteDataStore.httpCookieStore
            await cookies.setCookie(makeCookie(value: "sk-new"))
            auth.loginWebView = webView
            mockSession.responseStatusCode = refusal.status
            mockSession.responseData = refusal.body
            mockSession.responseHeaders = refusal.headers
            auth.captureSessionCookie(from: await cookies.allCookies())
            await waitUntil { auth.loginState.isError }
            XCTAssertEqual(auth.loginState, .error(refusal.message))

            // The VPN is back. After Try Again the cookie timer reads the window's cookies again.
            mockSession.responseStatusCode = 200
            mockSession.responseData = orgList("org-new")
            mockSession.responseHeaders = nil
            auth.retryLogin()
            auth.captureSessionCookie(from: await cookies.allCookies())

            let finished = await waitUntil { !auth.accountStore.accounts.isEmpty }
            XCTAssertTrue(finished, refusal.message)
            XCTAssertEqual(rows(auth), ["me@x.com org-new sk-new"])
        }
    }

    // MARK: - Try again in the sign-in window

    /// An open sign-in window with its own cookies: the ones claude.ai leaves behind for session `key`.
    @MainActor
    private func openLoginWindow(_ auth: AuthManager, holding key: String) async -> (page: LoadRecordingWebView, cookies: WKHTTPCookieStore) {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let page = LoadRecordingWebView(frame: .zero, configuration: config)
        let cookies = config.websiteDataStore.httpCookieStore
        await cookies.setCookie(makeCookie(value: key))
        await cookies.setCookie(makeCookie(name: "sessionKeyV3", value: "\(key)-v3", domain: ".claude.ai"))
        await cookies.setCookie(makeCookie(name: "__cf_bm", value: "cf"))
        auth.loginWebView = page
        return (page, cookies)
    }

    @MainActor
    func testTryAgain_afterARefusedSession_reloadsOnceWithoutItAndKeepsTheOtherCookies() async {
        for (name, status, body) in [
            ("401", 401, ""),
            ("403", 403, #"{"error":{"details":{"error_code":"account_session_invalid"}}}"#),
            ("no organizations", 200, "[]"),
            ("only an API organization", 200, #"[{"uuid":"org-api","capabilities":["api"]}]"#)
        ] {
            mockSession = MockHTTPSession()
            mockSession.responseStatusCode = status
            mockSession.responseData = Data(body.utf8)
            let auth = appStoring()
            let window = await openLoginWindow(auth, holding: "sk-refused")
            let refused = await window.cookies.allCookies()
            auth.captureSessionCookie(from: refused)
            let failed = await waitUntil { auth.loginState.isError }
            XCTAssertTrue(failed, name)

            auth.overlayRetryTapped()
            auth.overlayRetryTapped()
            // The cookie timer can fire before the refused cookies are gone.
            auth.captureSessionCookie(from: refused)
            await waitUntil { !window.page.loads.isEmpty }
            let left = await window.cookies.allCookies()
            auth.captureSessionCookie(from: left)
            // Time for the second press to do whatever it is going to do.
            try? await Task.sleep(nanoseconds: 100_000_000)

            XCTAssertEqual(left.map(\.name), ["__cf_bm"], name)
            XCTAssertEqual(window.page.loads.map { $0.url?.absoluteString }, ["https://claude.ai/login"], name)
            XCTAssertEqual(auth.loginState, .idle, "\(name): the user is left on the sign-in form")
            XCTAssertEqual(mockSession.capturedRequests.count, 1, "\(name): the refused session was sent again")
        }
    }

    /// A new window loads the page itself, once its first sheet is closed.
    @MainActor
    func testTryAgain_afterARefusedSession_doesNothingToAWindowOpenedMeanwhile() async {
        mockSession.responseStatusCode = 401
        let auth = appStoring()
        let first = await openLoginWindow(auth, holding: "sk-refused")
        auth.captureSessionCookie(from: await first.cookies.allCookies())
        await waitUntil { auth.loginState.isError }

        auth.overlayRetryTapped()
        auth.windowWillClose(Notification(name: NSWindow.willCloseNotification))
        let second = await openLoginWindow(auth, holding: "sk-next")
        try? await Task.sleep(nanoseconds: 100_000_000)

        let removed = await first.cookies.allCookies().map(\.name)
        XCTAssertEqual(removed, ["__cf_bm"], "setup: the removal has finished")
        XCTAssertEqual(first.page.loads.count + second.page.loads.count, 0)
        let kept = await second.cookies.allCookies().map(\.name).sorted()
        XCTAssertEqual(kept, ["__cf_bm", "sessionKey", "sessionKeyV3"])
    }

    /// The region block and the Cloudflare check have their own test above.
    @MainActor
    func testTryAgain_afterAFailureThatIsNotAboutTheSession_finishesWithTheCapturedOne() async {
        func store(_ email: String, _ org: String, in auth: AuthManager) {
            _ = auth.accountStore.addAccount(Account(email: email, sessionKey: "sk-old", organizationId: org))
        }
        typealias Step = @MainActor (AuthManager) -> Void
        let connectionError = "Connection error. Please try again."
        let failures: [(name: String, message: String, cause: Step, cure: Step)] = [
            ("offline", connectionError,
             { _ in self.mockSession.responseError = URLError(.notConnectedToInternet) },
             { _ in self.mockSession.responseError = nil }),
            ("server error", connectionError,
             { _ in self.mockSession.responseStatusCode = 500; self.mockSession.responseData = Data("oops".utf8) },
             { _ in self.mockSession.responseStatusCode = 200; self.mockSession.responseData = self.orgList("org-new") }),
            ("nobody could say who is signing in", connectionError,
             { store("me@x.com", "org-new", in: $0); self.answer("sk-new", account: .failure(.timedOut)) },
             { _ in self.answer("sk-new", account: .email("me@x.com")) }),
            ("an entry could not be checked", AuthManager.entryNotCheckedMessage(name: "Account 1"),
             { store("Account 1", "org-new", in: $0)
               self.answer("sk-old", account: .failure(.timedOut), organizations: .failure(.timedOut)) },
             { $0.accountStore.removeAccount($0.accountStore.accounts[0].id) }),
            ("entry limit", AuthManager.accountLimitMessage,
             { auth in (0..<AccountStore.maxAccounts).forEach { store("other@x.com", "org-\($0)", in: auth) } },
             { $0.accountStore.removeAccount($0.accountStore.accounts[0].id) }),
            ("cancelled picker", "Sign-in cancelled.",
             { self.mockSession.responseData = self.orgList("org-other", "org-new"); $0.orgPickerStandIn = { _, _ in nil } },
             { $0.orgPickerStandIn = { orgs, _ in orgs.last } })
        ]
        for (name, message, cause, cure) in failures {
            mockSession = MockHTTPSession()
            mockSession.responseData = orgList("org-new")
            answer("sk-new", account: .email("me@x.com"))
            let auth = appStoring()
            let window = await openLoginWindow(auth, holding: "sk-new")
            cause(auth)
            auth.captureSessionCookie(from: await window.cookies.allCookies())
            await waitUntil { auth.loginState.isError }
            XCTAssertEqual(auth.loginState, .error(message), name)

            cure(auth)
            auth.overlayRetryTapped()
            XCTAssertEqual(window.page.loads.count, 1, name)
            auth.captureSessionCookie(from: await window.cookies.allCookies())

            let finished = await waitUntil { self.rows(auth).contains("me@x.com org-new sk-new") }
            XCTAssertTrue(finished, "\(name): \(auth.loginState) \(rows(auth))")
        }
    }

    /// The window read no cookies to send, so Claude never judged this session.
    @MainActor
    func testTryAgain_afterTheCookiesCouldNotBeRead_finishesWithTheSession() async {
        mockSession.responseData = orgList("org-new")
        answer("sk-new", account: .email("me@x.com"))
        let auth = appStoring()
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        auth.loginWebView = LoadRecordingWebView(frame: .zero, configuration: config)
        auth.captureSessionCookie(from: [makeCookie(value: "sk-new")])
        await waitUntil { auth.loginState.isError }
        XCTAssertEqual(auth.loginState, .error("Sign-in could not be completed. Please try again."))

        let cookies = config.websiteDataStore.httpCookieStore
        await cookies.setCookie(makeCookie(value: "sk-new"))
        auth.overlayRetryTapped()
        auth.captureSessionCookie(from: await cookies.allCookies())

        let finished = await waitUntil { self.rows(auth) == ["me@x.com org-new sk-new"] }
        XCTAssertTrue(finished, "\(auth.loginState) \(rows(auth))")
    }

    // MARK: - A sign-in page that cannot load

    private static let pageNotReached = LoginState.error("The sign-in page couldn't be reached. Check your internet connection or VPN, then try again.")

    @MainActor
    private func failLoad(_ auth: AuthManager, _ webView: WKWebView, _ code: Int, domain: String = NSURLErrorDomain) {
        auth.webView(webView, didFailProvisionalNavigation: nil, withError: NSError(domain: domain, code: code))
    }

    @MainActor
    func testPageThatCannotLoad_showsTheCard_andEachTryAgainLoadsItOnce() {
        for code in [NSURLErrorNotConnectedToInternet, NSURLErrorCannotFindHost, NSURLErrorTimedOut,
                     NSURLErrorCannotConnectToHost, NSURLErrorSecureConnectionFailed] {
            let auth = makeAuthManager()
            let login = makeLoginWebView()
            auth.loginWebView = login
            auth.loginWindowController = NSWindowController(window: nil)

            failLoad(auth, login, code)
            XCTAssertEqual(auth.loginState, Self.pageNotReached, "\(code)")
            XCTAssertTrue(hasMountedOverlay(login), "\(code)")

            auth.overlayRetryTapped()
            XCTAssertEqual(login.loads.count, 1, "\(code)")
            XCTAssertFalse(hasMountedOverlay(login), "\(code)")

            failLoad(auth, login, code)
            XCTAssertEqual(auth.loginState, Self.pageNotReached, "\(code): still offline")

            // Where the popover's Try Again and Settings' Add Account end up.
            auth.presentLogin()
            XCTAssertEqual(login.loads.map { $0.url?.absoluteString }, ["https://claude.ai/login", "https://claude.ai/login"], "\(code)")
            XCTAssertEqual(auth.loginState, .idle, "\(code)")

            auth.presentLogin()
            XCTAssertEqual(login.loads.count, 2, "\(code): a window without an error keeps its page")
        }
    }

    /// The open window can be behind others when the popover's Try Again is pressed.
    @MainActor
    func testPresentLogin_withAnErrorShowing_bringsTheOpenWindowForward() {
        let auth = makeAuthManager()
        let window = NSWindow(contentRect: NSRect(x: -6000, y: -6000, width: 40, height: 40),
                              styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        defer { window.orderOut(nil) }
        auth.loginWindowController = NSWindowController(window: window)
        auth.loginState = Self.pageNotReached

        auth.presentLogin()

        XCTAssertTrue(window.isVisible)
    }

    @MainActor
    func testPageThatCannotLoad_blockedReplacedOrTooLateToMatter_leavesTheStateAlone() {
        let auth = makeAuthManager()
        failLoad(auth, makeLoginWebView(), NSURLErrorNotConnectedToInternet)
        XCTAssertEqual(auth.loginState, .idle, "the window is closed")

        let login = makeLoginWebView()
        auth.loginWebView = login
        failLoad(auth, login, 102, domain: "WebKitErrorDomain")
        XCTAssertEqual(auth.loginState, .idle, "blocked")
        failLoad(auth, login, NSURLErrorCancelled)
        XCTAssertEqual(auth.loginState, .idle, "replaced or cancelled")

        auth.loginState = .error("Sign-in cancelled.")
        failLoad(auth, login, NSURLErrorNotConnectedToInternet)
        XCTAssertEqual(auth.loginState, .error("Sign-in cancelled."), "another card is already up")

        auth.loginState = .idle
        auth.captureSessionCookie(from: [makeCookie()])
        failLoad(auth, login, NSURLErrorNotConnectedToInternet)
        XCTAssertEqual(auth.loginState, .signingIn, "finishing sign-in")
        auth.loginState = .idle
        failLoad(auth, login, NSURLErrorNotConnectedToInternet)
        XCTAssertEqual(auth.loginState, .idle, "a captured session alone keeps the card away")
    }

    /// Once the first bytes are in, WebKit reports a lost connection through its other failure callback.
    @MainActor
    func testPageThatFailsPartway_showsTheCard_unlessItWasReplaced() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let webKit: WKNavigationDelegate = auth

        webKit.webView?(login, didFail: nil, withError: NSError(domain: NSURLErrorDomain, code: NSURLErrorCancelled))
        XCTAssertEqual(auth.loginState, .idle, "replaced or cancelled")

        webKit.webView?(login, didFail: nil, withError: NSError(domain: NSURLErrorDomain, code: NSURLErrorNetworkConnectionLost))
        XCTAssertEqual(auth.loginState, Self.pageNotReached)
        XCTAssertTrue(hasMountedOverlay(login))
    }

    /// The popup covers the sign-in page, so Try again would reload under a blank pane.
    @MainActor
    func testPopupThatCannotLoad_isTakenDownAndShowsTheCard() throws {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let popup = try XCTUnwrap(auth.webView(login, createWebViewWith: WKWebViewConfiguration(),
                                               for: makeNilTargetAction("about:blank", navigationType: .other),
                                               windowFeatures: WKWindowFeatures()))

        failLoad(auth, popup, NSURLErrorNotConnectedToInternet)

        XCTAssertEqual(auth.loginState, Self.pageNotReached)
        XCTAssertNil(popup.superview)
        XCTAssertNil(auth.popupWebView)
    }

    @MainActor
    func testManualSignIn_bareKeyRefused_isToldTheRegionButStillAskedForTheFullHeaderByACloudflareCheck() async {
        let auth = makeAuthManager()
        mockSession.responseStatusCode = 403
        mockSession.responseHeaders = Self.cloudflareRefusal.headers
        mockSession.responseData = Self.cloudflareRefusal.body
        let blocked = await auth.manualSignIn("sk-ant-bare-key")
        XCTAssertEqual(blocked, .authFailed(suggestFullHeader: true), "the missing cookies are what Cloudflare stopped it for")

        mockSession.responseHeaders = nil
        mockSession.responseData = Self.regionRefusal.body
        let region = await auth.manualSignIn("sk-ant-bare-key")
        XCTAssertEqual(region, .regionUnavailable, "the full header would be refused in the same way")
    }

    @MainActor
    func testSignIn_organizationsListAnswers404_isAConnectionError() async {
        // "Not found" only means a lost organization where one organization was asked for.
        mockSession.responseStatusCode = 404
        mockSession.responseData = Data(#"{"type":"error","error":{"type":"not_found_error","message":"Not found"}}"#.utf8)
        for route in Route.allCases {
            let outcome = await signIn(appStoring(), key: "sk-new", by: route)
            XCTAssertEqual(outcome, Self.connectionError, "\(route)")
        }
    }

    @MainActor
    func testSignIn_onlyAPIOnlyOrganizations_saysSoAndStoresNothing() async {
        mockSession.responseData = Data(#"[{"uuid":"org-api","capabilities":["api"]},{"uuid":"org-api-2","capabilities":["api","api_individual"]}]"#.utf8)
        for route in Route.allCases {
            let auth = appStoring()
            let outcome = await signIn(auth, key: "sk-new", by: route)
            XCTAssertEqual(outcome, .stopped("No Claude organizations were found for this account. A Pro or Max plan may be required."), "\(route)")
            XCTAssertEqual(rows(auth), [], "\(route)")
        }
    }

    @MainActor
    func testSignIn_planOrganizationBesideAnAPIOnlyOne_storesThePlanOneWithoutAPicker() async {
        mockSession.responseData = Data(#"[{"uuid":"org-api","capabilities":["api"]},{"uuid":"org-max","capabilities":["claude_max","chat"]}]"#.utf8)
        answer("sk-new", account: .email("me@x.com"))
        for route in Route.allCases {
            let auth = appStoring()
            let outcome = await signIn(auth, key: "sk-new", by: route)
            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me@x.com org-max sk-new"], "\(route)")
        }
    }

    @MainActor
    func testWindowSignIn_activeEntryIsAPIOnly_endsOnAPlanOrganization() async {
        mockSession.responseData = Data(#"[{"uuid":"org-api","capabilities":["api"]},{"uuid":"org-max","capabilities":["claude_max","chat"]},{"uuid":"org-pro","capabilities":["claude_pro","chat"]}]"#.utf8)
        answer("sk-new", account: .email("me@x.com"))
        let auth = appStoring(("me@x.com", "org-api", "sk-old"), ("me@x.com", "org-max", "sk-old"), ("me@x.com", "org-pro", "sk-old"))

        let outcome = await signIn(auth, key: "sk-new", by: .window)

        XCTAssertEqual(outcome, .done)
        XCTAssertEqual(auth.accountStore.activeAccount?.organizationId, "org-max")
        XCTAssertEqual(jarSessionKey(), "sk-new")
        XCTAssertEqual(rows(auth), ["me@x.com org-api sk-new", "me@x.com org-max sk-new", "me@x.com org-pro sk-new"],
                       "one sign-in repairs every entry this person has, the API one included")
        XCTAssertEqual(auth.accountStore.accounts.first?.capabilities, ["api"], "so the next poll of that entry can say why it has no numbers")
    }

    @MainActor
    func testSignIn_onePlanOrganizationBesideAStoredAPIOnlyOne_repairsBothEntries() async {
        mockSession.responseData = Data(#"[{"uuid":"org-api","capabilities":["api"]},{"uuid":"org-max","capabilities":["claude_max","chat"]}]"#.utf8)
        answer("sk-new", account: .email("me@x.com"))
        for route in Route.allCases {
            let auth = appStoring(("me@x.com", "org-api", "sk-old"), ("me@x.com", "org-max", "sk-old"))
            let outcome = await signIn(auth, key: "sk-new", by: route)
            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me@x.com org-api sk-new", "me@x.com org-max sk-new"], "\(route)")
            XCTAssertEqual(auth.accountStore.accounts.first?.capabilities, ["api"], "\(route)")
            XCTAssertEqual(auth.accountStore.activeAccount?.organizationId, "org-max", "\(route)")
            XCTAssertEqual(jarSessionKey(), "sk-new", "\(route)")
        }

        let auth = appStoring(("me@x.com", "org-api", "sk-old"), ("me@x.com", "org-max", "sk-old"))
        guard case .success(_, let refreshed) = await auth.manualSignIn("sessionKey=sk-new; __cf_bm=cf-new") else {
            return XCTFail("one organization has a plan, so there is nothing to choose")
        }
        XCTAssertEqual(refreshed, 2, "the paste box counts both")
    }

    // MARK: - Polling and account removal cannot disturb a sign-in in progress

    /// A polling service on `auth`'s accounts, connected to it by the app's own code.
    @MainActor
    private func makePolling(for auth: AuthManager) -> UsageService {
        let usage = UsageService(storage: StorageService(defaults: defaults, prefix: "cb_"),
                                 accountStore: auth.accountStore, session: mockSession)
        connections += AppDelegate.connect(auth.accountStore, auth, usage)
        return usage
    }

    private func requestCount(_ pathSuffix: String) -> Int {
        mockSession.capturedRequests.filter { $0.url?.path.hasSuffix(pathSuffix) ?? false }.count
    }

    @MainActor
    func testPollFindsTheSessionExpired_whileThePickerIsOpen_startsNoSecondSignIn() async {
        let auth = appStoring(("me@x.com", "org-old", "sk-old"))
        let usage = makePolling(for: auth)
        defer { usage.stopPolling() }
        mockSession.urlOverrides["/usage"] = (Data(#"{"five_hour":{"utilization":10},"seven_day":{"utilization":20}}"#.utf8), 200)
        mockSession.responseData = orgList("org-old", "org-new")
        answer("sk-new", account: .email("me@x.com"))
        usage.startPolling()
        let polled = await waitUntil { usage.latestUsage != nil && !usage.isPolling }
        XCTAssertTrue(polled, "precondition: the stored session still worked when the sign-in began")
        let askedByThePoll = requestCount("/api/organizations")  // for the stored account's plan
        mockSession.urlOverrides["/usage"] = (Data("{}".utf8), 403)
        var pollKeys: [String?] = []
        mockSession.beforeAnswer = { request in
            if request.url?.path.hasSuffix("/usage") ?? false { pollKeys.append(self.jarSessionKey()) }
        }

        var pickers = 0
        var stateAtThePicker: LoginState?
        auth.orgPickerStandIn = { orgs, _ in
            pickers += 1
            // Polling runs again while the picker waits for the user, and that poll is refused.
            let expired = await self.waitUntil { usage.pollError == .sessionExpired }
            XCTAssertTrue(expired)
            XCTAssertEqual(pollKeys, ["sk-old"], "the shared jar holds the stored account's cookies again by now")
            stateAtThePicker = stateAtThePicker ?? auth.loginState
            auth.captureSessionCookie(from: [self.makeCookie(value: "sk-new")])  // the next cookie timer tick
            await self.waitUntil(timeout: 0.5) { pickers > 1 }
            return orgs.first { $0.uuid == "org-new" }
        }
        auth.pendingCookieHeader = "sessionKey=sk-new; __cf_bm=cf-new"
        auth.captureSessionCookie(from: [makeCookie(value: "sk-new")])

        let finished = await waitUntil { auth.accountStore.activeAccount?.organizationId == "org-new" }
        XCTAssertTrue(finished, "the pick still finishes the sign-in")
        XCTAssertEqual(stateAtThePicker, .signingIn, "the refused poll was about the stored account, not this sign-in")
        XCTAssertEqual(pickers, 1)
        XCTAssertEqual(requestCount("/api/organizations"), askedByThePoll + 1)
    }

    @MainActor
    func testSignOutOfAnotherAccount_duringASignIn_leavesTheSignInAlone() async {
        let auth = appStoring(("c@x.com", "org-c", "sk-c"), ("d@x.com", "org-d", "sk-d"))
        let other = auth.accountStore.accounts[1].id
        mockSession.responseData = orgList("org-new")
        answer("sk-new", account: .email("me@x.com"))
        var stateAfterRemoval: LoginState?
        mockSession.beforeAnswer = { request in
            guard request.url?.path == "/api/organizations", stateAfterRemoval == nil else { return }
            auth.signOut(accountId: other)
            stateAfterRemoval = auth.loginState
            auth.captureSessionCookie(from: [self.makeCookie(value: "sk-new")])  // the next cookie timer tick
        }
        auth.pendingCookieHeader = "sessionKey=sk-new; __cf_bm=cf-new"
        auth.captureSessionCookie(from: [makeCookie(value: "sk-new")])

        let finished = await waitUntil { auth.accountStore.activeAccount?.organizationId == "org-new" }
        XCTAssertTrue(finished)
        XCTAssertEqual(stateAfterRemoval, .signingIn, "removing one account says nothing about the sign-in for another")
        await waitUntil(timeout: 0.3) { requestCount("/api/organizations") > 1 }
        XCTAssertEqual(requestCount("/api/organizations"), 1, "one sign-in, one organization request")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationId), ["org-c", "org-new"])
        XCTAssertEqual(auth.loginState, .idle)
    }

    @MainActor
    func testPopoverAndWake_whileTheOrganizationRequestIsOut_neverPollWithTheSignInsCookies() async {
        let url = URL(string: "https://claude.ai")!
        func jarSessionKey() -> String? {
            ClaudeAPI.session.configuration.httpCookieStorage?.cookies(for: url)?.first { $0.name == "sessionKey" }?.value
        }
        for route in Route.allCases {
            let auth = appStoring(("me@x.com", "org-old", "sk-old"))
            let usage = makePolling(for: auth)
            defer { usage.stopPolling() }
            mockSession.urlOverrides["/usage"] = (Data(), 500)
            mockSession.responseData = orgList("org-old", "org-new")
            answer("sk-new", account: .email("me@x.com"))
            await usage.pollUsage()
            XCTAssertEqual(usage.consecutiveFailures, 1, "the popover only retries failing polls")

            var pollKeys: [String?] = []
            var pollsDuringTheRequest = -1
            mockSession.beforeAnswer = { request in
                // The cookies a request goes out with are whatever the shared jar holds at that moment.
                if request.url?.path.hasSuffix("/usage") ?? false { pollKeys.append(jarSessionKey()) }
                guard request.url?.path == "/api/organizations", pollsDuringTheRequest < 0 else { return }
                XCTAssertEqual(jarSessionKey(), "sk-new", "precondition: the jar is the sign-in's by now")
                usage.retryIfFailing()
                NSWorkspace.shared.notificationCenter.post(name: NSWorkspace.didWakeNotification, object: nil)
                await self.waitUntil(timeout: 0.3) { !pollKeys.isEmpty }
                pollsDuringTheRequest = pollKeys.count
            }

            let outcome = await signIn(auth, key: "sk-new", by: route)

            XCTAssertEqual(outcome, .picker, "\(route)")
            XCTAssertEqual(pollsDuringTheRequest, 0, "\(route)")
            // Its answer and not its request, so it is over before the next route posts another wake.
            let resumed = await waitUntil { usage.consecutiveFailures == 2 }
            XCTAssertTrue(resumed, "\(route): the retry runs once the sign-in's request is answered")
            XCTAssertEqual(Set(pollKeys), ["sk-old"], "\(route)")
            mockSession.beforeAnswer = nil
        }
    }

    // MARK: - Plan tier: decoding the organizations response (S1, R4)
    // `rate_limit_tier` is the only field on this response that names a plan, and the decoder that
    // reads it is a plain JSONDecoder with no snake-case strategy, so these tests are what stands
    // between a hand-written CodingKey and a field that silently decodes as nil forever.

    func testOrganization_decodesPlanTierAndCapabilities() throws {
        let json = #"""
        {"uuid":"org-1","rate_limit_tier":"default_claude_max_20x","capabilities":["claude_max","chat"]}
        """#.data(using: .utf8)!

        let org = try JSONDecoder().decode(Organization.self, from: json)

        XCTAssertEqual(org.rateLimitTier, "default_claude_max_20x",
                       "the wire key is snake_case and this decoder does not convert it, so it must be mapped by hand")
        XCTAssertEqual(org.capabilities, ["claude_max", "chat"])
    }

    func testOrganization_decodesPrepaidApiOrgShape() throws {
        // The second shape seen live: an API org pays per-use and has no chat plan at all.
        let json = #"""
        {"uuid":"org-2","rate_limit_tier":"auto_prepaid_tier_3","capabilities":["api"],"billing_type":"prepaid"}
        """#.data(using: .utf8)!

        let org = try JSONDecoder().decode(Organization.self, from: json)

        XCTAssertEqual(org.rateLimitTier, "auto_prepaid_tier_3")
        XCTAssertEqual(org.capabilities, ["api"])
        XCTAssertEqual(org.billingType, "prepaid",
                       "billing_type still decodes; it is the payment method, which is why it cannot name the plan")
    }

    func testOrganization_missingPlanFieldsDecodeAsNilNotAThrow() throws {
        // A Free org carries neither claude_pro nor claude_max, and every existing test fixture in
        // this file omits both fields entirely. Neither may be treated as required.
        let json = #"{"uuid":"org-3"}"#.data(using: .utf8)!

        let org = try JSONDecoder().decode(Organization.self, from: json)

        XCTAssertNil(org.rateLimitTier, "an absent tier is a plan we cannot see, not a decode failure")
        XCTAssertNil(org.capabilities)
    }

    // MARK: - Plan tier: both sign-in routes persist it (S1, R4)

    @MainActor
    func testManualSignIn_singleOrgStoresPlanTier() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"""
        [{"uuid":"org-manual-1","rate_limit_tier":"default_claude_max_20x","capabilities":["claude_max","chat"]}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-manual; __cf_bm=cf-xyz")

        XCTAssertEqual(auth.accountStore.accounts.first?.rateLimitTier, "default_claude_max_20x",
                       "the paste route must store the plan, or the dial has nothing to convert with")
        XCTAssertEqual(auth.accountStore.accounts.first?.capabilities, ["claude_max", "chat"])
    }

    @MainActor
    func testFetchOrganizationId_singleOrgStoresPlanTier() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"""
        [{"uuid":"org-browser-1","rate_limit_tier":"default_claude_max_5x","capabilities":["claude_max","chat"]}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-browser"
        auth.pendingCookieHeader = "sessionKey=sk-browser; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.first?.rateLimitTier, "default_claude_max_5x",
                       "the browser route must store the plan too; the two routes cannot disagree")
        XCTAssertEqual(auth.accountStore.accounts.first?.capabilities, ["claude_max", "chat"])
    }

    @MainActor
    func testManualSignIn_addingAnOrgWithNoTierStoresNil() async {
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-free-1"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-free; __cf_bm=cf")

        XCTAssertEqual(auth.accountStore.accounts.count, 1, "a plan-less org still signs in")
        XCTAssertNil(auth.accountStore.accounts.first?.rateLimitTier,
                     "no tier on the response means no tier stored, and the dial falls back (R3)")
    }

    // MARK: - Plan tier: re-auth refreshes it (S1, R4)
    // A user can change plan between sign-ins, so a stored tier is only as good as the last one.

    @MainActor
    func testManualSignIn_reAuthUpdatesAChangedPlanTier() async {
        let auth = makeAuthManager()
        let existing = Account(email: "me@x.com", sessionKey: "sk-old", organizationId: "org-a",
                               rateLimitTier: "default_claude_pro", capabilities: ["claude_pro", "chat"],
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"""
        [{"uuid":"org-a","rate_limit_tier":"default_claude_max_5x","capabilities":["claude_max","chat"]}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.count, 1, "a re-auth adds no entry")
        XCTAssertEqual(auth.accountStore.accounts.first?.rateLimitTier, "default_claude_max_5x",
                       "an upgrade must land on re-auth, not wait for a remove-and-re-add")
        XCTAssertEqual(auth.accountStore.accounts.first?.capabilities, ["claude_max", "chat"])
    }

    @MainActor
    func testFetchOrganizationId_reAuthUpdatesAChangedPlanTier() async {
        let auth = makeAuthManager()
        let existing = Account(email: "me@x.com", sessionKey: "sk-old", organizationId: "org-a",
                               rateLimitTier: "default_claude_pro",
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"""
        [{"uuid":"org-a","rate_limit_tier":"default_claude_max_20x","capabilities":["claude_max","chat"]}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.accountStore.accounts.first?.rateLimitTier, "default_claude_max_20x",
                       "the browser re-auth branch refreshes the plan alongside the credentials")
    }

    @MainActor
    func testManualSignIn_reAuthWithNoTierClearsAStoredOne() async {
        // D4 in storage: a response that no longer names a plan must not leave the old string in
        // place. Keeping it would keep converting the dial against capacities the account may have
        // lost; clearing it falls back to the true session number, which is the safe direction.
        let auth = makeAuthManager()
        let existing = Account(email: "me@x.com", sessionKey: "sk-old", organizationId: "org-a",
                               rateLimitTier: "default_claude_max_20x", capabilities: ["claude_max"],
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertNil(auth.accountStore.accounts.first?.rateLimitTier,
                     "a tier that is no longer reported must be dropped, not kept")
        XCTAssertNil(auth.accountStore.accounts.first?.capabilities)
    }

    @MainActor
    func testRepair_savesANewOrganizationNameAndKeepsTheLastOneWhenNoneArrives() async {
        // The plan is the same in every answer, so the name alone has to be worth saving.
        let auth = makeAuthManager()
        XCTAssertTrue(auth.accountStore.addAccount(Account(
            email: "me@x.com", sessionKey: "sk-old", organizationId: "org-a",
            rateLimitTier: "default_claude_max_5x", capabilities: ["claude_max"],
            allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")))
        func answer(name: String) {
            mockSession.responseData = Data(#"""
            [{"uuid":"org-a",\#(name)"rate_limit_tier":"default_claude_max_5x","capabilities":["claude_max"]}]
            """#.utf8)
        }
        func paste() async { _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh") }
        func signInWithTheWindow() async {
            auth.pendingSessionKey = "sk-fresh"
            auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"
            await auth.fetchOrganizationId()
        }
        func nameAfterARelaunch() -> String? {
            AccountStore(storage: StorageService(defaults: defaults, prefix: "cb_")).accounts.first?.organizationName
        }

        answer(name: #""name":"Acme","#)
        await paste()
        XCTAssertEqual(nameAfterARelaunch(), "Acme", "an entry stored without a name gets one")

        answer(name: #""name":"Acme Two","#)
        await signInWithTheWindow()
        XCTAssertEqual(nameAfterARelaunch(), "Acme Two", "the sign-in window picks up a new name")

        answer(name: "")
        await signInWithTheWindow()
        XCTAssertEqual(nameAfterARelaunch(), "Acme Two", "no name in the answer keeps the last one")

        answer(name: #""name":"   ","#)
        await signInWithTheWindow()
        XCTAssertEqual(nameAfterARelaunch(), "Acme Two", "a name made only of spaces is no name")

        answer(name: #""name":"Acme Three","#)
        await paste()
        XCTAssertEqual(nameAfterARelaunch(), "Acme Three", "and so does the paste box")

        answer(name: "")
        await paste()
        XCTAssertEqual(nameAfterARelaunch(), "Acme Three")
        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh", "the entry was repaired each time")
    }

    @MainActor
    func testFetchOrganizationId_allStored_refreshesEveryEntrysPlanTier() async {
        // The multi-org repair route writes several entries in one sign-in, and each one takes ITS
        // OWN org's tier - not the first org's, which is the mistake a shared loop invites.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               organizationName: "Old \(uuid)", rateLimitTier: "default_claude_pro",
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
        }
        mockSession.responseData = #"""
        [{"uuid":"org-a","name":"New org-a","rate_limit_tier":"default_claude_max_5x"},
         {"uuid":"org-b","name":"New org-b","rate_limit_tier":"default_claude_max_20x"}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-a" }?.rateLimitTier,
                       "default_claude_max_5x")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-b" }?.rateLimitTier,
                       "default_claude_max_20x",
                       "each entry takes its own org's tier, not whichever org came first")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationName), ["New org-a", "New org-b"],
                       "and each entry takes its own org's name")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_siblingRepairAlsoRefreshesItsPlanTier() async {
        // The browser picker's tail: repairing a sibling's credentials without its plan would leave
        // a refreshed account converting on a stale tier.
        let auth = makeAuthManager()
        let a = Account(email: "me@x.com", sessionKey: "sk-a-old", organizationId: "org-a",
                        organizationName: "Old org-a", rateLimitTier: "default_claude_pro",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "me@x.com", sessionKey: "sk-b-old", organizationId: "org-b",
                        organizationName: "Old org-b", rateLimitTier: "default_claude_pro",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        let orgs = [
            Organization(uuid: "org-a", name: "New org-a", billingType: nil,
                         rateLimitTier: "default_claude_max_5x", capabilities: ["claude_max"]),
            Organization(uuid: "org-b", name: "New org-b", billingType: nil,
                         rateLimitTier: "default_claude_max_20x", capabilities: ["claude_max"])
        ]

        let wrote = auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-fresh",
                                                       cookieHeader: "sessionKey=sk-fresh; __cf_bm=cf-fresh",
                                                       email: "me@x.com")

        XCTAssertTrue(wrote)
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.rateLimitTier,
                       "default_claude_max_5x", "the picked entry's plan is refreshed")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.rateLimitTier,
                       "default_claude_max_20x", "and so is the sibling's, from the sibling's own org")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationName), ["New org-a", "New org-b"],
                       "and each entry takes its own org's name")
    }

    @MainActor
    func testCompleteManualSignIn_pickingStoredOrg_refreshesSiblingPlanTier() async {
        // The paste-box picker's tail, the manual twin of the test above.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               organizationName: "Old \(uuid)", rateLimitTier: "default_claude_pro",
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
        }
        // Three orgs with one un-stored, so the route needs a pick rather than reporting all-stored.
        mockSession.responseData = #"""
        [{"uuid":"org-a","name":"New org-a","rate_limit_tier":"default_claude_max_5x"},
         {"uuid":"org-b","name":"New org-b","rate_limit_tier":"default_claude_max_20x"},
         {"uuid":"org-c","rate_limit_tier":"default_claude_pro"}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        guard case .needsOrgChoice(let choices) = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh") else {
            return XCTFail("three orgs with one un-stored must ask the user to choose")
        }

        _ = auth.completeManualSignIn(org: choices[0])

        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-a" }?.rateLimitTier,
                       "default_claude_max_5x", "the picked entry's plan is refreshed")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-b" }?.rateLimitTier,
                       "default_claude_max_20x", "and the sibling repaired by the same pick takes its own")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationName), ["New org-a", "New org-b"],
                       "and each entry takes its own org's name")
    }

    @MainActor
    func testManualSignIn_allOrgsStored_refreshesEveryEntrysPlanTier() async {
        // The manual all-already-stored branch, the fourth and last repair route.
        let auth = makeAuthManager()
        for uuid in ["org-a", "org-b"] {
            let acct = Account(email: "me@x.com", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               organizationName: "Old \(uuid)", rateLimitTier: "default_claude_pro",
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
        }
        mockSession.responseData = #"""
        [{"uuid":"org-a","name":"New org-a","rate_limit_tier":"default_claude_max_5x"},
         {"uuid":"org-b","name":"New org-b","rate_limit_tier":"default_claude_max_20x"}]
        """#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-a" }?.rateLimitTier,
                       "default_claude_max_5x")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.organizationId == "org-b" }?.rateLimitTier,
                       "default_claude_max_20x")
        XCTAssertEqual(auth.accountStore.accounts.map(\.organizationName), ["New org-a", "New org-b"],
                       "and each entry takes its own org's name")
    }

    // MARK: - Real account names (S6, R7)
    // `email_address` is absent from the organizations response entirely - two live probes - so every
    // account on every install was once labelled "Account 1", "Account 2". The address comes from
    // `GET /api/account` now, on both sign-in routes, and a re-auth replaces the placeholder an
    // existing user is already carrying.

    /// Stub the `/api/account` body without disturbing the organizations response the test set.
    /// `MockHTTPSession` matches an override by substring and no other path the app calls contains
    /// this one. `email: nil` gives a well-formed body with the field missing, which is a different
    /// case from a non-200 and is worth being able to write on its own.
    private func stubAccountEndpoint(email: String?, statusCode: Int = 200) {
        let body = email.map { #"{"uuid":"acct-1","email_address":"\#($0)"}"# } ?? #"{"uuid":"acct-1"}"#
        mockSession.urlOverrides["/api/account"] = (body.data(using: .utf8)!, statusCode)
    }

    func testIsPlaceholderEmail_matchesOnlyTheAppsOwnLabels() {
        // The whole safety rule behind the repair: match what the app itself writes, nothing else.
        XCTAssertTrue(AuthManager.isPlaceholderEmail("Account 1"))
        XCTAssertTrue(AuthManager.isPlaceholderEmail("Account 12"), "the count is not capped at one digit")
        XCTAssertTrue(AuthManager.isPlaceholderEmail(""), "an empty label renders as nothing at all")
        XCTAssertTrue(AuthManager.isPlaceholderEmail("  "))
        XCTAssertFalse(AuthManager.isPlaceholderEmail("me@x.com"), "a real address is never overwritten")
        XCTAssertFalse(AuthManager.isPlaceholderEmail("account 1"), "the app writes a capital A")
        XCTAssertFalse(AuthManager.isPlaceholderEmail("Account"), "no number is not the app's label")
        XCTAssertFalse(AuthManager.isPlaceholderEmail("Account x"))
        XCTAssertFalse(AuthManager.isPlaceholderEmail("Accountant 2"))
        XCTAssertFalse(AuthManager.isPlaceholderEmail("Account 1 (work)"),
                       "anything a user could have typed stays theirs")
    }

    @MainActor
    func testManualSignIn_labelsANewAccountWithTheAddressFromTheAccountEndpoint() async {
        // AE11 on the paste route. The org body carries no address, which is what production looks
        // like, so before this change the account was stored as "Account 1".
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-new"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "real@example.com")

        _ = await auth.manualSignIn("sessionKey=sk-paste; __cf_bm=cf")

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "real@example.com",
                       "the stored label is the real address, not the positional placeholder")
        XCTAssertEqual(auth.accountStore.accounts.first?.displayName, "real@example.com")
        let accountRequests = mockSession.capturedRequests.filter { $0.url?.path == "/api/account" }
        XCTAssertEqual(accountRequests.count, 1,
                       "exactly one extra request per sign-in, and it never runs on the poll (KTD7)")
    }

    @MainActor
    func testFetchOrganizationId_labelsANewAccountWithTheAddressFromTheAccountEndpoint() async {
        // AE11 on the browser route. The two routes cannot disagree about what an account is called.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-new"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "browser@example.com")
        auth.pendingSessionKey = "sk-browser"
        auth.pendingCookieHeader = "sessionKey=sk-browser; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "browser@example.com")
        XCTAssertEqual(auth.loginState, .idle, "and the sign-in finished normally")
    }

    @MainActor
    func testManualSignIn_accountEndpointWinsOverTheOrgBody() async {
        // An address on the organization is not the address of the person signing in.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-1","email_address":"from-org@example.com"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "from-account@example.com")

        _ = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "from-account@example.com")
    }

    @MainActor
    func testManualSignIn_accountEndpointFailureStillSignsIn() async {
        // The lookup decides a label and nothing else, so its failure must cost the label and not
        // the sign-in.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-1"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: nil, statusCode: 403)

        let result = await auth.manualSignIn("sessionKey=sk-x; __cf_bm=cf")

        XCTAssertEqual(result, .success("Account 1", refreshedCount: 0),
                       "a cosmetic lookup failing must not turn a good paste into an error")
        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.accountStore.accounts.first?.email, "Account 1",
                       "and it falls back to the placeholder it always used")
    }

    @MainActor
    func testFetchOrganizationId_accountEndpointFailureStillSignsIn() async {
        // The browser twin. A 403 here is one endpoint refusing, not the credentials being bad, and
        // the sign-in that just succeeded must not be reported as failed.
        let auth = makeAuthManager()
        mockSession.responseData = #"[{"uuid":"org-1"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: nil, statusCode: 403)
        auth.pendingSessionKey = "sk-browser"
        auth.pendingCookieHeader = "sessionKey=sk-browser; __cf_bm=cf-1"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.accountStore.accounts.first?.email, "Account 1")
        XCTAssertEqual(auth.loginState, .idle, "no error state from a failed name lookup")
    }

    @MainActor
    func testManualSignIn_reAuthRepairsAStoredPlaceholder() async {
        // AE12 on the paste route. This is what makes the fix reach people who already signed in:
        // without it, only accounts added after this release would ever get a real name.
        let auth = makeAuthManager()
        let existing = Account(email: "Account 2", sessionKey: "sk-old", organizationId: "org-a",
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "repaired@example.com")

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "repaired@example.com",
                       "re-authenticating an account named Account 2 replaces the placeholder")
        XCTAssertEqual(auth.accountStore.accounts.count, 1, "a repair adds no entry")
        XCTAssertEqual(result, .success("repaired@example.com", refreshedCount: 1),
                       "the confirmation prints the repaired label, not the placeholder it just replaced")
    }

    @MainActor
    func testFetchOrganizationId_reAuthRepairsAStoredPlaceholder() async {
        // AE12 on the browser route.
        let auth = makeAuthManager()
        let existing = Account(email: "Account 1", sessionKey: "sk-old", organizationId: "org-a",
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "repaired@example.com")
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "repaired@example.com")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh",
                       "the credential refresh this route always did is untouched")
    }

    @MainActor
    func testFetchOrganizationId_allStored_repairsEveryPlaceholderLabel() async {
        // The all-already-stored branch is the route a multi-org existing user actually takes, and
        // it returns before the add path, so it needs the repair of its own.
        let auth = makeAuthManager()
        for (index, uuid) in ["org-a", "org-b"].enumerated() {
            let acct = Account(email: "Account \(index + 1)", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "me@example.com")
        auth.pendingSessionKey = "sk-fresh"
        auth.pendingCookieHeader = "sessionKey=sk-fresh; __cf_bm=cf-fresh"

        await auth.fetchOrganizationId()

        XCTAssertEqual(auth.accountStore.accounts.map(\.email), ["me@example.com", "me@example.com"],
                       "both entries belong to the one login these credentials enumerate, so both take its address")
    }

    @MainActor
    func testManualSignIn_allStored_repairsEveryPlaceholderLabel() async {
        // The paste twin of the branch above.
        let auth = makeAuthManager()
        for (index, uuid) in ["org-a", "org-b"].enumerated() {
            let acct = Account(email: "Account \(index + 1)", sessionKey: "sk-\(uuid)-old", organizationId: uuid,
                               allCookieHeader: "sessionKey=sk-\(uuid)-old; __cf_bm=cf-\(uuid)")
            XCTAssertTrue(auth.accountStore.addAccount(acct))
        }
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "me@example.com")

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.map(\.email), ["me@example.com", "me@example.com"])
    }

    @MainActor
    func testCompleteManualSignIn_pickRepairsThePickedOrgAndItsSiblings() async {
        // The fourth repair route: picking one org also rewrites its stored siblings, so the labels
        // have to travel with the credentials.
        let auth = makeAuthManager()
        let a = Account(email: "Account 1", sessionKey: "sk-a-old", organizationId: "org-a",
                        allCookieHeader: "sessionKey=sk-a-old; __cf_bm=cf-a")
        _ = auth.accountStore.addAccount(a)
        let b = Account(email: "Account 2", sessionKey: "sk-b-old", organizationId: "org-b",
                        allCookieHeader: "sessionKey=sk-b-old; __cf_bm=cf-b")
        _ = auth.accountStore.addAccount(b)
        mockSession.responseData = #"[{"uuid":"org-a"},{"uuid":"org-b"},{"uuid":"org-c"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "me@example.com")

        let result = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")
        guard case .needsOrgChoice(let orgs) = result else {
            return XCTFail("an addable org must still show the picker, got \(result)")
        }
        _ = auth.completeManualSignIn(org: orgs[0])

        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == a.id }?.email, "me@example.com",
                       "the picked entry is repaired")
        XCTAssertEqual(auth.accountStore.accounts.first { $0.id == b.id }?.email, "me@example.com",
                       "and so is the sibling the same pick rescued")
    }

    @MainActor
    func testManualSignIn_reAuthDoesNotOverwriteARealAddress() async {
        // Two claude.ai logins can share one org. The first owner keeps their address, their name
        // for it and their session, and the second login gets an entry of its own.
        let auth = makeAuthManager()
        let existing = Account(email: "first-owner@example.com", sessionKey: "sk-old", organizationId: "org-a",
                               nickname: "Work", allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "someone-else@example.com")

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.first, existing,
                       "address, nickname, session key and cookies all survive a sign-in by a different login")
        XCTAssertEqual(auth.accountStore.accounts.map(\.email), ["first-owner@example.com", "someone-else@example.com"])
        XCTAssertEqual(auth.accountStore.accounts.map(\.sessionKey), ["sk-old", "sk-fresh"])
    }

    @MainActor
    func testManualSignIn_repairLeavesTheNicknameAlone() async {
        // The other half of the nickname rule: a placeholder underneath a nickname is still worth
        // repairing (it is what disambiguates two orgs of one login), and doing so must not disturb
        // the name on top of it.
        let auth = makeAuthManager()
        let existing = Account(email: "Account 3", sessionKey: "sk-old", organizationId: "org-a",
                               nickname: "Personal", allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: "repaired@example.com")

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "repaired@example.com")
        XCTAssertEqual(auth.accountStore.accounts.first?.nickname, "Personal")
        XCTAssertEqual(auth.accountStore.accounts.first?.displayName, "Personal",
                       "displayName is nickname ?? email, so a renamed account looks unchanged")
    }

    @MainActor
    func testManualSignIn_reAuthWithNoAddressLeavesThePlaceholderAlone() async {
        // A failed lookup writes nothing rather than swapping one placeholder for another - the
        // positional count is computed from the store, so a blind rewrite could renumber an entry.
        let auth = makeAuthManager()
        let existing = Account(email: "Account 2", sessionKey: "sk-old", organizationId: "org-a",
                               allCookieHeader: "sessionKey=sk-old; __cf_bm=cf-a")
        XCTAssertTrue(auth.accountStore.addAccount(existing))
        mockSession.responseData = #"[{"uuid":"org-a"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200
        stubAccountEndpoint(email: nil, statusCode: 403)

        _ = await auth.manualSignIn("sessionKey=sk-fresh; __cf_bm=cf-fresh")

        XCTAssertEqual(auth.accountStore.accounts.first?.email, "Account 2",
                       "the stored label is left exactly as it was")
        XCTAssertEqual(auth.accountStore.accounts.first?.sessionKey, "sk-fresh",
                       "and the credential repair still happened")
    }

    // MARK: - Two people in one organization (issue #64)
    // An entry belongs to one person in one organization. A sign-in writes to that person's entries
    // and to nobody else's. Most of these run the paste box and the sign-in window, because a fix
    // for one of the two says nothing about the other.

    private enum Route: CaseIterable { case paste, window }

    private enum Outcome: Equatable {
        case done
        case picker
        case stopped(String)
    }

    private static let connectionError = Outcome.stopped("Connection error. Please try again.")
    private static func notChecked(_ name: String) -> Outcome {
        .stopped("Couldn't check whether \"\(name)\" is this account. Try again, or remove it in Settings first.")
    }

    /// An app with these entries stored and the first one active. Written straight into the list, so
    /// a test can start from two entries that `addAccount` would refuse to put side by side.
    @MainActor
    private func appStoring(_ entries: (email: String, org: String, key: String)...) -> AuthManager {
        let auth = makeAuthManager()
        auth.accountStore.accounts = entries.map {
            Account(email: $0.email, sessionKey: $0.key, organizationId: $0.org,
                    allCookieHeader: "sessionKey=\($0.key); __cf_bm=cf-\($0.key)")
        }
        auth.accountStore.activeAccountId = nil
        if let first = auth.accountStore.accounts.first { auth.accountStore.switchTo(first.id) }
        return auth
    }

    /// What claude.ai says to session `key` on the two paths that tell sessions apart.
    private func answer(_ key: String, account: MockHTTPSession.Answer? = nil, organizations: MockHTTPSession.Answer? = nil) {
        var answers: [String: MockHTTPSession.Answer] = [:]
        answers["/api/account"] = account
        answers["/api/organizations"] = organizations
        mockSession.sessionAnswers[key] = answers
    }

    private func orgList(_ uuids: String...) -> Data {
        Data("[\(uuids.map { #"{"uuid":"\#($0)","name":"\#($0)-name"}"# }.joined(separator: ","))]".utf8)
    }

    /// One sign-in, with the text its route would show. `pick` runs while the picker is open and
    /// returns the uuid of the organization to take. Without it the sign-in ends at the picker.
    @MainActor
    private func signIn(_ auth: AuthManager, key: String, by route: Route, pick: (() -> String)? = nil) async -> Outcome {
        switch route {
        case .paste:
            var result = await auth.manualSignIn("sessionKey=\(key); __cf_bm=cf-\(key)")
            if let pick, case .needsOrgChoice(let orgs) = result {
                let uuid = pick()
                result = auth.completeManualSignIn(org: orgs.first { $0.uuid == uuid }!)
            }
            switch result {
            case .success, .alreadySignedInAllOrgs: return .done
            case .needsOrgChoice: return .picker
            case let failed: return .stopped(AuthManager.failureMessage(failed) ?? "\(failed)")
            }
        case .window:
            if let pick {
                auth.orgPickerStandIn = { orgs, _ in
                    let uuid = pick()
                    return orgs.first { $0.uuid == uuid }
                }
            }
            auth.pendingSessionKey = key
            auth.pendingCookieHeader = "sessionKey=\(key); __cf_bm=cf-\(key)"
            await auth.fetchOrganizationId()
            guard case .error(let message) = auth.loginState else { return .done }
            // The picker is a sheet on a window that does not exist here, so it reads as cancelled.
            return message == "Sign-in cancelled." ? .picker : .stopped(message)
        }
    }

    @MainActor
    private func rows(_ auth: AuthManager) -> [String] {
        auth.accountStore.accounts.map { "\($0.email) \($0.organizationId) \($0.sessionKey)" }
    }

    /// Requests that went out with a stored entry's own cookies.
    private func requests(as key: String) -> [URLRequest] {
        mockSession.capturedRequests.filter {
            $0.value(forHTTPHeaderField: "Cookie")?.hasPrefix("sessionKey=\(key);") ?? false
        }
    }

    // Sibling refresh first: a sign-in writes to more entries than the one it is for.

    @MainActor
    func testCompleteManualSignIn_secondPersonPicksTheirOwnOrg_leavesTheFirstPersonAlone() async {
        let auth = appStoring(("me@org.com", "org-shared", "sk-A"))
        answer("sk-B", account: .email("me.alt@org.com"))
        mockSession.responseData = orgList("org-shared", "org-alt")
        guard case .needsOrgChoice(let orgs) = await auth.manualSignIn("sessionKey=sk-B; __cf_bm=cf-B") else {
            return XCTFail("nothing is stored for this person, so both organizations are offered")
        }

        let result = auth.completeManualSignIn(org: orgs[1])

        XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-alt sk-B"])
        XCTAssertEqual(result, .success("me.alt@org.com", refreshedCount: 0), "nothing of this person's was refreshed")
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_secondPersonPicksTheirOwnOrg_leavesTheFirstPersonAlone() {
        let auth = appStoring(("me@org.com", "org-shared", "sk-A"))
        let orgs = ["org-shared", "org-alt"].map { Organization(uuid: $0, name: nil, billingType: nil) }
        var confirmation: String?
        auth.onSignInConfirmation = { confirmation = $0 }

        XCTAssertTrue(auth.addOrReactivateWebViewAccount(org: orgs[1], orgs: orgs, sessionKey: "sk-B",
                                                         cookieHeader: "sessionKey=sk-B; __cf_bm=cf-B",
                                                         email: "me.alt@org.com"))

        XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-alt sk-B"])
        XCTAssertNil(confirmation, "nothing of this person's was refreshed, so there is nothing to report")
    }

    @MainActor
    func testCompleteManualSignIn_secondPersonPicksTheSharedOrg_reportsAnAddedAccount() async {
        // The reported route: the second login lists the shared organization and one of its own.
        let auth = appStoring(("me@org.com", "org-shared", "sk-A"))
        answer("sk-B", account: .email("me.alt@org.com"))
        mockSession.responseData = orgList("org-shared", "org-alt")
        guard case .needsOrgChoice(let orgs) = await auth.manualSignIn("sessionKey=sk-B; __cf_bm=cf-B") else {
            return XCTFail("nothing is stored for this person, so both organizations are offered")
        }
        XCTAssertFalse(auth.pendingSignInHasStored(orgs[0]), "picking it adds an entry, so it is not \"already added\"")

        guard case .success(let name, let refreshed) = auth.completeManualSignIn(org: orgs[0]) else {
            return XCTFail("the pick adds an account")
        }

        XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-shared sk-B"])
        XCTAssertEqual(AuthManager.signInConfirmation(name: name, refreshedCount: refreshed), "Signed in as me.alt@org.com.")

        _ = await auth.manualSignIn("sessionKey=sk-B; __cf_bm=cf-B")
        XCTAssertTrue(auth.pendingSignInHasStored(orgs[0]), "the second time round it is stored for this person")
        XCTAssertFalse(auth.pendingSignInHasStored(orgs[1]))
    }

    @MainActor
    func testAddOrReactivateWebViewAccount_secondPersonPicksTheSharedOrg_addsASecondEntry() {
        let auth = appStoring(("me@org.com", "org-shared", "sk-A"))
        let orgs = ["org-shared", "org-alt"].map { Organization(uuid: $0, name: nil, billingType: nil) }

        XCTAssertTrue(auth.addOrReactivateWebViewAccount(org: orgs[0], orgs: orgs, sessionKey: "sk-B",
                                                         cookieHeader: "sessionKey=sk-B; __cf_bm=cf-B",
                                                         email: "me.alt@org.com"))

        XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-shared sk-B"])
    }

    @MainActor
    func testSignIn_secondPersonInTheSameOrg_addsASecondEntry() async {
        mockSession.responseData = orgList("org-shared")
        // The spaces must not reach the label of the new entry.
        answer("sk-B", account: .email(" me.alt@org.com "))
        for route in Route.allCases {
            let auth = appStoring(("me@org.com", "org-shared", "sk-A"))

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-shared sk-B"], "\(route)")
            XCTAssertEqual(auth.accountStore.activeAccount?.sessionKey, "sk-B", "\(route)")
        }
        XCTAssertEqual(requests(as: "sk-A").count, 0, "two real addresses are compared, and nobody is asked")
    }

    @MainActor
    func testSignIn_bothPeopleStored_repairsOnlyTheirOwnEntries() async {
        mockSession.responseData = orgList("org-shared", "org-alt")
        // The same person, however claude.ai cases the address.
        answer("sk-B2", account: .email(" Me.Alt@org.com"))
        for route in Route.allCases {
            let auth = appStoring(("me@org.com", "org-shared", "sk-A"), ("me.alt@org.com", "org-shared", "sk-B"),
                                  ("me.alt@org.com", "org-alt", "sk-B"))

            let outcome = await signIn(auth, key: "sk-B2", by: route)

            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-shared sk-B2",
                                        "me.alt@org.com org-alt sk-B2"], "\(route)")
            XCTAssertEqual(auth.accountStore.activeAccount?.sessionKey, route == .window ? "sk-B2" : "sk-A",
                           "the window shows the person who signed in, and a paste switches nobody")
        }
    }

    @MainActor
    func testFetchOrganizationId_pickerMarksOnlyThisPersonsOrgs() async {
        mockSession.responseData = orgList("org-shared", "org-alt")
        answer("sk-B2", account: .email("me.alt@org.com"))
        let auth = appStoring(("me@org.com", "org-shared", "sk-A"), ("me.alt@org.com", "org-alt", "sk-B"))
        var shown: [String] = []
        auth.orgPickerStandIn = { _, titles in
            shown = titles
            return nil
        }

        _ = await signIn(auth, key: "sk-B2", by: .window)

        XCTAssertEqual(shown, ["org-shared-name", "org-alt-name (already added)"],
                       "picking the shared organization adds an entry, so it is not \"already added\"")
    }

    @MainActor
    func testSignIn_everyOrgStoredButNotAllForThisPerson_stillOffersThePicker() async {
        mockSession.responseData = orgList("org-shared", "org-alt")
        answer("sk-B2", account: .email("me.alt@org.com"))
        for route in Route.allCases {
            let auth = appStoring(("me@org.com", "org-shared", "sk-A"), ("me.alt@org.com", "org-alt", "sk-B"))

            let outcome = await signIn(auth, key: "sk-B2", by: route)

            XCTAssertEqual(outcome, .picker, "the shared organization can still be added for this person: \(route)")
            XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-alt sk-B"], "\(route)")
        }
    }

    @MainActor
    func testSignIn_secondPersonWithEverySlotTaken_showsTheLimitAndWritesNothing() async {
        mockSession.responseData = orgList("org-shared")
        answer("sk-B", account: .email("me.alt@org.com"))
        for route in Route.allCases {
            let auth = appStoring(("me@org.com", "org-shared", "sk-A"))
            for i in 1..<AccountStore.maxAccounts {
                _ = auth.accountStore.addAccount(Account(email: "me@org.com", sessionKey: "sk-\(i)", organizationId: "org-\(i)"))
            }
            let before = auth.accountStore.accounts
            XCTAssertEqual(before.count, 10, "precondition")

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, .stopped(route == .paste ? "You can have up to 10 accounts. Remove one first."
                : "You can have up to 10 accounts. Remove one first in Settings, then try again."))
            XCTAssertEqual(auth.accountStore.accounts, before, "\(route)")
        }
    }

    // Entries nobody is named on: their own session says whose they are.

    @MainActor
    func testSignIn_unnamedEntryOfSomeoneElse_getsTheirAddressAndIsKept() async {
        mockSession.responseData = orgList("org-shared")
        answer("sk-A", account: .email("me@org.com"))
        answer("sk-B", account: .email("me.alt@org.com"))
        for route in Route.allCases {
            let auth = appStoring(("Account 3", "org-shared", "sk-A"))

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me@org.com org-shared sk-A", "me.alt@org.com org-shared sk-B"], "\(route)")
        }
    }

    @MainActor
    func testSignIn_unnamedEntryOfTheSamePerson_isRepairedNotDuplicated() async {
        mockSession.responseData = orgList("org-a")
        answer("sk-new", account: .email("me@org.com"))
        // Its session still works, or is refused, or gets no name or refusal here and is then refused
        // its organizations (the mock's default for a stored session).
        let answers: [MockHTTPSession.Answer] = [
            .email("me@org.com"), .http(401),
            .http(403, body: #"{"error":{"details":{"error_code":"account_session_invalid"}}}"#),
            .http(200), .http(404), .http(500), .http(403, headers: ["cf-mitigated": "challenge"])
        ]
        for old in answers {
            answer("sk-old", account: old)
            for route in Route.allCases {
                let auth = appStoring(("Account 3", "org-a", "sk-old"))

                let outcome = await signIn(auth, key: "sk-new", by: route)

                XCTAssertEqual(outcome, .done, "\(route) \(old)")
                XCTAssertEqual(rows(auth), ["me@org.com org-a sk-new"], "\(route) \(old)")
            }
        }
    }

    @MainActor
    func testSignIn_unnamedEntryThatCannotBeChecked_isNamedInTheMessage() async {
        // Cloudflare can refuse an old entry's cookies every time, so the message must not blame the
        // connection and has to say what to remove.
        mockSession.responseData = orgList("org-a", "org-new")
        answer("sk-B", account: .email("me@org.com"))
        let unusable: [MockHTTPSession.Answer] = [
            .http(403, headers: ["cf-mitigated": "challenge"]),
            .http(403, body: "<html>Just a moment...</html>", headers: ["Content-Type": "text/html; charset=UTF-8"]),
            .http(403, body: #"{"error":{"details":{"error_code":"region_unavailable"}}}"#),
            .http(500), .http(429), .http(404), .failure(.timedOut)
        ]
        for unusable in unusable {
            answer("sk-A", account: unusable, organizations: unusable)
            for route in Route.allCases {
                let auth = appStoring(("Account 3", "org-a", "sk-A"))
                let before = auth.accountStore.accounts

                let outcome = await signIn(auth, key: "sk-B", by: route)

                XCTAssertEqual(outcome, Self.notChecked("Account 3"), "\(route) \(unusable)")
                XCTAssertEqual(auth.accountStore.accounts, before, "\(route) \(unusable)")
                XCTAssertEqual(jarSessionKey(), "sk-A", "the active account keeps its cookies: \(route)")
            }
        }
        XCTAssertEqual(Set(requests(as: "sk-A").compactMap { $0.url?.path }), ["/api/account", "/api/organizations"],
                       "both questions carry the entry's whole cookie header, or Cloudflare would refuse more of them")
    }

    @MainActor
    func testSignIn_severalEntriesCannotBeChecked_theFirstIsNamedAsTheListShowsIt() async {
        mockSession.responseData = orgList("org-a", "org-b")
        answer("sk-B", account: .email("me@org.com"))
        for key in ["sk-1", "sk-2"] { answer(key, account: .http(500), organizations: .http(500)) }
        for route in Route.allCases {
            let auth = appStoring(("Account 2", "org-a", "sk-1"), ("Account 2", "org-b", "sk-2"))
            auth.accountStore.accounts[0].organizationName = "Acme"
            auth.accountStore.accounts[1].organizationName = "Beta"

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, Self.notChecked("Account 2 (Acme)"), "\(route)")
        }
    }

    @MainActor
    func testSignIn_ownEntryBesideAnUnnamedOne_repairsTheirOwnAndLeavesTheOther() async {
        // The sign-in would write to their own entry, so it need not settle whose the other one is.
        mockSession.responseData = orgList("org-a")
        answer("sk-new", account: .email("me@org.com"))
        answer("sk-1", account: .http(500), organizations: .http(500))
        for route in Route.allCases {
            let auth = appStoring(("Account 1", "org-a", "sk-1"), ("me@org.com", "org-a", "sk-2"))

            let outcome = await signIn(auth, key: "sk-new", by: route)

            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["Account 1 org-a sk-1", "me@org.com org-a sk-new"], "\(route)")
        }
    }

    @MainActor
    func testSignIn_everyUnnamedEntryIsAskedBeforeOneIsTaken() async {
        // Naming the first entry makes the second the one this sign-in would take over.
        mockSession.responseData = orgList("org-a")
        answer("sk-B", account: .email("me.alt@org.com"))
        answer("sk-1", account: .email("me@org.com"))
        answer("sk-2", account: .http(500), organizations: .http(500))
        for route in Route.allCases {
            let auth = appStoring(("Account 1", "org-a", "sk-1"), ("Account 2", "org-a", "sk-2"))

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, Self.notChecked("Account 2"), "\(route)")
            XCTAssertEqual(auth.accountStore.accounts.map(\.sessionKey), ["sk-1", "sk-2"], "\(route)")
        }
    }

    @MainActor
    func testSignIn_oneEntryCannotBeChecked_nothingElseIsWrittenEither() async {
        // The first entry says whose it is, the second cannot be checked, and the message names the
        // second as the account list does.
        mockSession.responseData = orgList("org-a", "org-b")
        answer("sk-B", account: .email("me.alt@org.com"))
        answer("sk-1", account: .email("me@org.com"))
        answer("sk-2", account: .failure(.timedOut), organizations: .failure(.timedOut))
        for route in Route.allCases {
            let auth = appStoring(("Account 1", "org-a", "sk-1"), ("Account 2", "org-b", "sk-2"))
            auth.accountStore.updateNickname(auth.accountStore.accounts[1].id, "Work")
            let before = auth.accountStore.accounts

            let outcome = await signIn(auth, key: "sk-B", by: route)

            XCTAssertEqual(outcome, Self.notChecked("Work"), "\(route)")
            XCTAssertEqual(auth.accountStore.accounts, before, "\(route)")
        }
    }

    // The person signing in cannot be named.

    @MainActor
    func testSignIn_personUnnamed_storedSessionStillWorks_writesNothing() async {
        mockSession.responseData = orgList("org-shared")
        let nameless: [MockHTTPSession.Answer] = [.http(200, body: #"{"uuid":"acct"}"#), .email(""), .email("  "),
                                                  .http(401), .http(403), .http(404)]
        for own in nameless {
            answer("sk-B", account: own)
            for (email, name) in [("me@org.com", "me@org.com"), ("Account 3", "Account 3")] {
                answer("sk-A", account: .email("me@org.com"))
                for route in Route.allCases {
                    let auth = appStoring((email, "org-shared", "sk-A"))
                    let before = auth.accountStore.accounts

                    let outcome = await signIn(auth, key: "sk-B", by: route)

                    XCTAssertEqual(outcome, Self.notChecked(name), "\(route) \(own)")
                    XCTAssertEqual(auth.accountStore.accounts, before, "\(route) \(own)")
                }
            }
        }
    }

    @MainActor
    func testSignIn_accountEndpointRefusesEveryone_storedSessionStillListsItsOrgs_writesNothing() async {
        // The refusal is about the endpoint, not the session, so the organizations answer decides.
        mockSession.responseData = orgList("org-shared")
        answer("sk-A", account: .http(403), organizations: .http(200, body: #"[{"uuid":"org-shared"}]"#))
        answer("sk-B", account: .http(403))
        for email in ["me@org.com", "Account 3"] {
            for route in Route.allCases {
                let auth = appStoring((email, "org-shared", "sk-A"))
                let before = auth.accountStore.accounts

                let outcome = await signIn(auth, key: "sk-B", by: route)

                XCTAssertEqual(outcome, Self.notChecked(email), "\(route)")
                XCTAssertEqual(auth.accountStore.accounts, before, "\(route)")
            }
        }
    }

    @MainActor
    func testSignIn_personUnnamed_storedSessionRefused_isRepaired() async {
        // If `/api/account` ever goes away, an expired account must still be recoverable.
        mockSession.responseData = orgList("org-a")
        for status in [401, 403, 404] {
            answer("sk-old", account: .http(status), organizations: .http(401))
            answer("sk-new", account: .http(status))
            for route in Route.allCases {
                let auth = appStoring(("me@org.com", "org-a", "sk-old"))

                let outcome = await signIn(auth, key: "sk-new", by: route)

                XCTAssertEqual(outcome, .done, "\(route) \(status)")
                XCTAssertEqual(rows(auth), ["me@org.com org-a sk-new"], "\(route) \(status)")
            }
        }
    }

    /// Nobody can say which of the two is this person's.
    @MainActor
    func testSignIn_personUnnamed_twoEntriesInOneOrg_bothRefused_writesNothing() async {
        mockSession.responseData = orgList("org-a")
        for route in Route.allCases {
            answer("sk-1", account: .http(401), organizations: .http(401))
            answer("sk-2", account: .http(401), organizations: .http(401))
            answer("sk-new", account: .http(404))
            let auth = appStoring(("Account 1", "org-a", "sk-1"), ("Account 2", "org-a", "sk-2"))
            let before = rows(auth)

            let outcome = await signIn(auth, key: "sk-new", by: route)

            XCTAssertEqual(outcome, Self.notChecked("Account 1"), "\(route)")
            XCTAssertEqual(rows(auth), before, "\(route)")
        }
    }

    @MainActor
    func testCompleteManualSignIn_orgFromAnEarlierPaste_writesNothing_andOffersTheRightOnes() async {
        let auth = appStoring(("me@x.com", "org-z", "sk-z"))
        answer("sk-1", account: .email("one@x.com"), organizations: nil)
        mockSession.responseData = orgList("org-a", "org-b")
        guard case .needsOrgChoice(let firstChoice) = await auth.manualSignIn("sessionKey=sk-1; a=1") else { return XCTFail("no picker") }
        answer("sk-2", account: .email("two@x.com"))
        mockSession.responseData = orgList("org-c", "org-d")
        guard case .needsOrgChoice = await auth.manualSignIn("sessionKey=sk-2; a=1") else { return XCTFail("no second picker") }
        let before = rows(auth)

        let result = auth.completeManualSignIn(org: firstChoice[0])

        guard case .needsOrgChoice(let offered) = result else { return XCTFail("\(result)") }
        XCTAssertEqual(offered.map(\.uuid), ["org-c", "org-d"])
        XCTAssertEqual(rows(auth), before)

        _ = auth.completeManualSignIn(org: offered[1])
        XCTAssertEqual(rows(auth), before + ["two@x.com org-d sk-2"], "the newer paste still finishes")
    }

    @MainActor
    func testSignIn_personUnnamed_twoPeopleStored_writesNothing() async {
        // Both sessions are dead, and still nothing says which of the two entries this is. In two
        // organizations as well: one session is one person's, so one of the entries is someone else's.
        for (secondOrg, orgs) in [("org-shared", orgList("org-shared")), ("org-b", orgList("org-shared", "org-b"))] {
            mockSession.responseData = orgs
            for route in Route.allCases {
                let auth = appStoring(("me@org.com", "org-shared", "sk-A"), ("me.alt@org.com", secondOrg, "sk-B"))
                let before = auth.accountStore.accounts

                let outcome = await signIn(auth, key: "sk-new", by: route)

                XCTAssertEqual(outcome, Self.notChecked("me@org.com"), "\(route) \(secondOrg)")
                XCTAssertEqual(auth.accountStore.accounts, before, "\(route) \(secondOrg)")
            }
        }
    }

    @MainActor
    func testSignIn_ownLookupGetsNoUsableAnswer_writesNothing() async {
        // Even with a stored session that Claude refuses. The picker would offer the organization that
        // is not stored, and the refresh behind it would write over the one that is.
        let unusable: [MockHTTPSession.Answer] = [
            .failure(.timedOut), .http(500),
            .http(403, headers: ["cf-mitigated": "challenge"]),
            .http(403, body: "<html></html>", headers: ["Content-Type": "text/html"]),
            .http(403, body: #"{"error":{"details":{"error_code":"region_unavailable"}}}"#)
        ]
        for own in unusable {
            answer("sk-B", account: own)
            for stored in [own, .http(401)] {
                answer("sk-A", account: stored, organizations: stored)
                for (email, orgs) in [("me@org.com", orgList("org-a")), ("Account 3", orgList("org-a")),
                                      ("me@org.com", orgList("org-a", "org-new"))] {
                    mockSession.responseData = orgs
                    for route in Route.allCases {
                        let auth = appStoring((email, "org-a", "sk-A"))
                        let before = auth.accountStore.accounts

                        let outcome = await signIn(auth, key: "sk-B", by: route)

                        XCTAssertEqual(outcome, Self.connectionError, "\(route) \(own) \(stored)")
                        XCTAssertEqual(auth.accountStore.accounts, before, "\(route) \(own) \(stored)")
                        XCTAssertEqual(jarSessionKey(), "sk-A", "the active account keeps its cookies: \(route)")
                    }
                }
            }
        }
        XCTAssertEqual(requests(as: "sk-A").count, 0, "no answer could change the outcome, so the user does not wait for one")
    }

    @MainActor
    func testSignIn_personUnknownAndOrgNotStored_addsAnUnnamedEntry() async {
        mockSession.responseData = orgList("org-new")
        for own: MockHTTPSession.Answer in [.http(403), .http(500), .failure(.timedOut)] {
            answer("sk-B", account: own)
            for route in Route.allCases {
                let auth = appStoring(("me@org.com", "org-a", "sk-A"))

                let outcome = await signIn(auth, key: "sk-B", by: route)

                XCTAssertEqual(outcome, .done, "\(route) \(own)")
                XCTAssertEqual(rows(auth), ["me@org.com org-a sk-A", "Account 2 org-new sk-B"], "\(route) \(own)")
            }
        }
    }

    // Answers that arrive after the entry changed.

    @MainActor
    func testSignIn_entryChangedWhileItWasBeingAsked_writesNothing() async {
        mockSession.responseData = orgList("org-a")
        answer("sk-new", account: .email("me@org.com"))
        for oldAnswer: MockHTTPSession.Answer in [.http(401), .email("someone@org.com")] {
            answer("sk-old", account: oldAnswer)
            for change in ["new session", "removed"] {
                for route in Route.allCases {
                    let auth = appStoring(("Account 3", "org-a", "sk-old"))
                    let id = auth.accountStore.accounts[0].id
                    mockSession.beforeAnswer = { request in
                        guard request.value(forHTTPHeaderField: "Cookie")?.contains("sk-old") ?? false else { return }
                        if change == "removed" { auth.accountStore.removeAccount(id) } else { auth.accountStore.updateSessionKey(id, "sk-other") }
                    }

                    let outcome = await signIn(auth, key: "sk-new", by: route)
                    mockSession.beforeAnswer = nil

                    XCTAssertEqual(outcome, Self.notChecked("Account 3"), "\(route) \(change)")
                    XCTAssertEqual(rows(auth), change == "removed" ? [] : ["Account 3 org-a sk-other"], "\(route) \(change)")
                }
            }
        }
    }

    @MainActor
    func testSignIn_entryChangedWhileThePickerWasOpen_writesNothing() async {
        // The refused session was checked before the picker appeared, and the pick refreshes that
        // entry too. The user can take minutes over it.
        mockSession.responseData = orgList("org-a", "org-b", "org-c")
        answer("sk-new", account: .email("me@org.com"))
        for change in ["none", "new session", "removed", "another entry", "another entry in org-c"] {
            for route in Route.allCases {
                let auth = appStoring(("Account 3", "org-a", "sk-old"))
                let id = auth.accountStore.accounts[0].id
                var before: [String] = []

                let outcome = await signIn(auth, key: "sk-new", by: route) {
                    switch change {
                    case "new session":
                        // What another sign-in does when it gets there first.
                        auth.accountStore.updateSessionKey(id, "sk-other")
                        auth.accountStore.updateEmail(id, "other@org.com")
                    case "removed": auth.accountStore.removeAccount(id)
                    case "another entry", "another entry in org-c":
                        XCTAssertTrue(auth.accountStore.addAccount(Account(email: "Account 2", sessionKey: "sk-2",
                                                                           organizationId: change == "another entry" ? "org-b" : "org-c")))
                    default: break
                    }
                    before = self.rows(auth)
                    return "org-b"
                }

                if change == "none" {
                    XCTAssertEqual(outcome, .done, "\(route)")
                    XCTAssertEqual(rows(auth), ["me@org.com org-a sk-new", "me@org.com org-b sk-new"], "\(route)")
                } else {
                    let name = ["new session": "other@org.com", "removed": "Account 3"][change] ?? "Account 2"
                    XCTAssertEqual(outcome, Self.notChecked(name), "\(route) \(change)")
                    XCTAssertEqual(rows(auth), before, "\(route) \(change)")
                }
            }
        }
    }

    @MainActor
    func testSignIn_entryOfSomeoneElseChangedWhileThePickerWasOpen_doesNotStopThePick() async {
        // It answered with another person's address before the picker, so this sign-in never writes to it.
        mockSession.responseData = orgList("org-a", "org-b")
        answer("sk-old", account: .email("other@org.com"))
        answer("sk-new", account: .email("me@org.com"))
        for change in ["new session", "removed"] {
            for route in Route.allCases {
                let auth = appStoring(("Account 3", "org-a", "sk-old"))
                let id = auth.accountStore.accounts[0].id

                let outcome = await signIn(auth, key: "sk-new", by: route) {
                    if change == "removed" { auth.accountStore.removeAccount(id) } else { auth.accountStore.updateSessionKey(id, "sk-other") }
                    return "org-b"
                }

                XCTAssertEqual(outcome, .done, "\(route) \(change)")
                XCTAssertEqual(rows(auth), (change == "removed" ? [] : ["other@org.com org-a sk-other"]) + ["me@org.com org-b sk-new"],
                               "\(route) \(change)")
            }
        }
    }

    @MainActor
    func testFetchOrganizationId_windowClosedWhileAStoredSessionIsAsked_writesNothing() async {
        let auth = appStoring(("Account 3", "org-a", "sk-A"))
        let before = auth.accountStore.accounts
        mockSession.responseData = orgList("org-a")
        answer("sk-A", account: .email("me@org.com"))
        answer("sk-B", account: .email("me.alt@org.com"))
        var signIn: Task<Void, Never>?
        mockSession.beforeAnswer = { request in
            if request.value(forHTTPHeaderField: "Cookie")?.contains("sk-A") ?? false { signIn?.cancel() }
        }
        auth.pendingSessionKey = "sk-B"
        auth.pendingCookieHeader = "sessionKey=sk-B; __cf_bm=cf-B"

        signIn = Task { await auth.fetchOrganizationId() }
        await signIn?.value

        XCTAssertEqual(auth.accountStore.accounts, before, "not even the address the stored session answered with")
    }

    @MainActor
    func testManualSignIn_storedEntriesAreAskedTogether() async {
        // Asked one by one, a dead connection would cost one timeout for each of up to ten entries.
        let auth = appStoring(("Account 1", "org-a", "sk-1"), ("Account 2", "org-b", "sk-2"))
        mockSession.responseData = orgList("org-a", "org-b")
        answer("sk-new", account: .email("me@org.com"))
        var waiting: [CheckedContinuation<Void, Never>] = []
        mockSession.beforeAnswer = { request in
            guard ["sk-1;", "sk-2;"].contains(where: { request.value(forHTTPHeaderField: "Cookie")?.contains($0) ?? false }) else { return }
            await withCheckedContinuation { waiting.append($0) }
        }

        let paste = Task { await auth.manualSignIn("sessionKey=sk-new; __cf_bm=cf-new") }
        let together = await waitUntil(timeout: 2) { waiting.count == 2 }
        mockSession.beforeAnswer = nil
        waiting.forEach { $0.resume() }
        _ = await paste.value

        XCTAssertTrue(together)
    }

    @MainActor
    func testSignIn_twoEntriesOfOnePersonInOneOrg_repairsTheActiveOne() async {
        // Only a corrected address can leave two such entries behind. Also when the sign-in is for
        // another organization and this one is refreshed along with it.
        answer("sk-new", account: .email("me@org.com"))
        for (orgs, added) in [(orgList("org-a"), []), (orgList("org-a", "org-b"), ["sk-new"])] {
            mockSession.responseData = orgs
            for route in Route.allCases {
                for active in [0, 1, 2] {
                    let auth = appStoring(("me@org.com", "org-a", "sk-0"), ("me@org.com", "org-a", "sk-1"), ("x@y.com", "org-x", "sk-2"))
                    auth.accountStore.switchTo(auth.accountStore.accounts[active].id)

                    let outcome = await signIn(auth, key: "sk-new", by: route) { "org-b" }

                    XCTAssertEqual(outcome, .done, "\(route)")
                    XCTAssertEqual(auth.accountStore.accounts.map(\.sessionKey),
                                   (active == 1 ? ["sk-0", "sk-new", "sk-2"] : ["sk-new", "sk-1", "sk-2"]) + added,
                                   "\(route), entry \(active) active")
                }
            }
        }
    }

    // MARK: - The check at launch: whose session an entry really holds

    @MainActor
    func testCorrectOwner_overwrittenEntryGetsItsRealAddress_andTheMissingPersonCanBeAddedAgain() async {
        for route in Route.allCases {
            let auth = appStoring(("me@org.com", "org-shared", "sk-B"))
            answer("sk-B", account: .email("me.alt@org.com"))
            answer("sk-A", account: .email("me@org.com"))

            await auth.correctOwner(of: auth.accountStore.accounts[0].id)
            XCTAssertEqual(rows(auth), ["me.alt@org.com org-shared sk-B"])

            mockSession.responseData = orgList("org-shared")
            let outcome = await signIn(auth, key: "sk-A", by: route)

            XCTAssertEqual(outcome, .done, "\(route)")
            XCTAssertEqual(rows(auth), ["me.alt@org.com org-shared sk-B", "me@org.com org-shared sk-A"], "\(route)")
        }
    }

    @MainActor
    func testCorrectOwner_nicknameGoesOnlyWithAnAddressThatWasWrong() async {
        answer("sk-B", account: .email("me.alt@org.com"))
        // The nickname was given to the other person, and the popover shows nothing but the nickname.
        let renamed = appStoring(("me@org.com", "org-shared", "sk-B"))
        renamed.accountStore.updateNickname(renamed.accountStore.accounts[0].id, "me@org.com")
        await renamed.correctOwner(of: renamed.accountStore.accounts[0].id)
        XCTAssertEqual(renamed.accountStore.accounts[0].displayName, "me.alt@org.com")

        let unnamed = appStoring(("Account 3", "org-shared", "sk-B"))
        unnamed.accountStore.updateNickname(unnamed.accountStore.accounts[0].id, "Work")
        await unnamed.correctOwner(of: unnamed.accountStore.accounts[0].id)
        XCTAssertEqual(unnamed.accountStore.accounts[0].email, "me.alt@org.com")
        XCTAssertEqual(unnamed.accountStore.accounts[0].displayName, "Work", "this one was always theirs")
    }

    @MainActor
    func testCorrectOwner_anyOtherAnswerChangesNothing() async {
        let others: [MockHTTPSession.Answer] = [.email(" ME@org.com"), .http(200), .http(401), .http(403), .http(500),
                                                .http(403, headers: ["cf-mitigated": "challenge"]), .failure(.timedOut)]
        for other in others {
            answer("sk-A", account: other)
            let auth = appStoring(("me@org.com", "org-a", "sk-A"))
            auth.accountStore.updateNickname(auth.accountStore.accounts[0].id, "Work")
            let before = auth.accountStore.accounts

            await auth.correctOwner(of: before[0].id)

            XCTAssertEqual(auth.accountStore.accounts, before, "\(other)")
        }
        XCTAssertEqual(Set(mockSession.capturedRequests.compactMap { $0.url?.path }), ["/api/account"], "one question, asked once")
    }

    @MainActor
    func testCorrectOwner_asksOnceForEachAccount() async {
        let auth = appStoring(("me@org.com", "org-a", "sk-1"), ("x@y.com", "org-x", "sk-2"))
        let ids = auth.accountStore.accounts.map(\.id)

        for id in [ids[0], ids[1], ids[0], ids[1]] { await auth.correctOwner(of: id) }

        XCTAssertEqual(requests(as: "sk-1").count, 1, "switching back and forth does not ask again")
        XCTAssertEqual(requests(as: "sk-2").count, 1)
    }

    /// The network is often not up yet when the app opens at login.
    @MainActor
    func testCorrectOwner_noAnswerAtFirst_isAskedAgain_butNotForEver() async {
        for (failures, corrected) in [(1, true), (2, true), (3, false)] {
            let auth = appStoring(("me@org.com", "org-shared", "sk-B"))
            let id = auth.accountStore.accounts[0].id
            let before = requests(as: "sk-B").count
            answer("sk-B", account: .failure(.notConnectedToInternet))
            for _ in 0..<failures { await auth.correctOwner(of: id) }
            answer("sk-B", account: .email("me.alt@org.com"))
            for _ in 0..<2 { await auth.correctOwner(of: id) }

            XCTAssertEqual(auth.accountStore.accounts[0].email, corrected ? "me.alt@org.com" : "me@org.com", "\(failures) failures")
            XCTAssertEqual(requests(as: "sk-B").count - before, corrected ? failures + 1 : 3, "\(failures) failures")
        }
    }

    @MainActor
    func testAppWiring_aGoodPollAsksAgainWhoseSessionItIs() async {
        let auth = appStoring(("me@org.com", "org-shared", "sk-B"))
        let usage = makePolling(for: auth)
        defer { usage.stopPolling() }
        mockSession.urlOverrides["/usage"] = (Data(#"{"five_hour":{"utilization":10},"seven_day":{"utilization":20}}"#.utf8), 200)
        answer("sk-B", account: .failure(.notConnectedToInternet))
        await auth.correctOwner(of: auth.accountStore.accounts[0].id)
        answer("sk-B", account: .email("me.alt@org.com"))

        await usage.pollUsage()

        let corrected = await waitUntil { auth.accountStore.accounts[0].email == "me.alt@org.com" }
        XCTAssertTrue(corrected)
    }

    @MainActor
    func testAppWiring_aFailedSignInLeavesPollingRunning_andASwitchAsksForThatAccount() async {
        let auth = appStoring(("me@org.com", "org-a", "sk-1"), ("x@y.com", "org-x", "sk-2"))
        let usage = makePolling(for: auth)
        defer { usage.stopPolling() }
        mockSession.urlOverrides["/usage"] = (Data(#"{"five_hour":{"utilization":10},"seven_day":{"utilization":20}}"#.utf8), 200)
        usage.startPolling()
        await waitUntil { usage.latestUsage != nil && !usage.isPolling }
        answer("sk-new", organizations: .http(500))
        let polls = requestCount("org-a/usage")
        _ = await auth.manualSignIn("sessionKey=sk-new; __cf_bm=cf-new")
        let resumed = await waitUntil { requestCount("org-a/usage") > polls }
        XCTAssertTrue(resumed, "a failed sign-in gives polling back")

        // No good poll, so only the switch itself can ask.
        mockSession.urlOverrides["/usage"] = (Data(), 500)
        auth.accountStore.switchTo(auth.accountStore.accounts[1].id)
        let asked = await waitUntil { requests(as: "sk-2").contains { $0.url?.path == "/api/account" } }
        XCTAssertTrue(asked)
        let polled = await waitUntil { requestCount("org-x/usage") > 0 }
        XCTAssertTrue(polled, "and polls the account the user switched to")
    }

    @MainActor
    func testCorrectOwner_lateAnswerForAChangedEntry_changesNothing() async {
        answer("sk-B", account: .email("me.alt@org.com"))
        for change in ["new session", "removed"] {
            let auth = appStoring(("me@org.com", "org-shared", "sk-B"))
            let id = auth.accountStore.accounts[0].id
            mockSession.beforeAnswer = { _ in
                if change == "removed" { auth.accountStore.removeAccount(id) } else { auth.accountStore.updateSessionKey(id, "sk-A") }
            }

            await auth.correctOwner(of: id)

            XCTAssertEqual(rows(auth), change == "removed" ? [] : ["me@org.com org-shared sk-A"])
        }
    }

    @MainActor
    func testCorrectOwner_personAlreadyStoredForThatOrg_isStillWritten() async {
        answer("sk-B", account: .email("me.alt@org.com"))
        let auth = appStoring(("me@org.com", "org-shared", "sk-B"), ("me.alt@org.com", "org-shared", "sk-B2"))

        await auth.correctOwner(of: auth.accountStore.accounts[0].id)

        XCTAssertEqual(rows(auth), ["me.alt@org.com org-shared sk-B", "me.alt@org.com org-shared sk-B2"],
                       "the user can remove the extra one in Settings")
    }

    @MainActor
    func testLoggedState_leavesOutTheNameOfAnEntryThatWasNotChecked() {
        // The name can be an address or a nickname, and the diagnostics log promises to hold neither.
        let logged = AuthManager.loggedState(.error(AuthManager.entryNotCheckedMessage(name: "Jane at Acme")))
        XCTAssertFalse(logged.contains("Jane"), logged)
        XCTAssertTrue(logged.hasPrefix("error: "), logged)
        XCTAssertEqual(AuthManager.loggedState(.error("Sign-in cancelled.")), "error: Sign-in cancelled.")

        let auth = makeAuthManager()
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        auth.loginState = .error(AuthManager.entryNotCheckedMessage(name: "Jane at Acme"))
        XCTAssertEqual(records(kind: "login-state", from: diagnostics).map { $0["state"] as? String }, [logged],
                       "and that is what the record holds")
    }

    // MARK: - Blocked navigation feedback and diagnostics (U4, issue #49)
    // The allow-list is unchanged. A blocked main-frame or popup hop before capture shows the
    // error overlay with the SSO copy and writes a host-only `nav-decision` record; link and
    // subframe blocks only write the record. The delegate methods are driven with the WebKit
    // fakes at the bottom of this file.

    @MainActor
    private func makeMainFrameAction(_ url: String) -> WKNavigationAction {
        WebKitFakes.action(url: url, targetFrame: WebKitFakes.frame(isMainFrame: true), navigationType: .other)
    }

    @MainActor
    private func makeSubframeAction(_ url: String) -> WKNavigationAction {
        WebKitFakes.action(url: url, targetFrame: WebKitFakes.frame(isMainFrame: false), navigationType: .other)
    }

    @MainActor
    private func makeNilTargetAction(_ url: String, navigationType: WKNavigationType) -> WKNavigationAction {
        WebKitFakes.action(url: url, targetFrame: nil, navigationType: navigationType)
    }

    /// Drive `decidePolicyFor` and return the policy it chose.
    @MainActor
    @discardableResult
    private func decide(_ auth: AuthManager, _ webView: WKWebView, _ action: WKNavigationAction) -> WKNavigationActionPolicy? {
        var decided: WKNavigationActionPolicy?
        auth.webView(webView, decidePolicyFor: action) { decided = $0 }
        return decided
    }

    @MainActor
    func testSignInRecords_allGoToTheSameLog() async {
        let auth = makeAuthManager()
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        mockSession.responseData = orgList("org-a")

        auth.handleCookieCaptured(makeCookie(domain: "evil-claude.ai"))
        auth.pendingCookieHeader = "sessionKey=sk-new; __cf_bm=cf-new"
        auth.captureSessionCookie(from: [makeCookie(value: "sk-new")])
        let added = await waitUntil { !auth.accountStore.accounts.isEmpty }
        XCTAssertTrue(added)
        _ = await auth.manualSignIn("sessionKey=sk-other; a=1")

        XCTAssertEqual(records(kind: "cookie-rejected", from: diagnostics).count, 1)
        XCTAssertEqual(records(kind: "session-cookie-captured", from: diagnostics).count, 1)
        XCTAssertEqual(records(kind: "org-discovery-status", from: diagnostics).map { $0["path"] as? String }, ["webview", "manual"])
    }

    /// An enabled `DiagnosticsLogger` on a per-test temp directory, injected into the manager so
    /// the records it writes can be read back. The directory is removed in `tearDown`.
    private func makeDiagnostics() -> DiagnosticsLogger {
        let dir = FileManager.default.temporaryDirectory
            .appendingPathComponent("AuthManagerDiag-\(UUID().uuidString)", isDirectory: true)
        diagDir = dir
        return DiagnosticsLogger(directoryOverride: dir, enabledOverride: true)
    }

    /// Every record of `kind` the logger wrote, as decoded payloads. `flush()` waits for the
    /// serial write queue, so everything emitted before the call is on disk when it returns.
    private func records(kind: String, from logger: DiagnosticsLogger) -> [[String: Any]] {
        logger.flush()
        guard let url = logger.currentSessionFileURL,
              let content = try? String(contentsOf: url, encoding: .utf8) else { return [] }
        return content.split(separator: "\n").compactMap { line -> [String: Any]? in
            guard let data = line.data(using: .utf8),
                  let entry = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  entry["kind"] as? String == kind else { return nil }
            return entry["payload"] as? [String: Any]
        }
    }

    @MainActor
    func testNavigationBlockKind_table() {
        typealias Kind = AuthManager.NavigationBlockKind
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: true, targetFrameIsNil: false, navigationType: .other, onPopup: false), Kind.main)
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: true, targetFrameIsNil: false, navigationType: .other, onPopup: true), Kind.popupMain)
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: false, targetFrameIsNil: true, navigationType: .other, onPopup: false), Kind.popup)
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: false, targetFrameIsNil: true, navigationType: .linkActivated, onPopup: false), Kind.link)
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: false, targetFrameIsNil: false, navigationType: .other, onPopup: false), Kind.subframe)
        XCTAssertEqual(AuthManager.navigationBlockKind(isMainFrame: false, targetFrameIsNil: false, navigationType: .linkActivated, onPopup: true), Kind.subframe)
        // The record kinds are the exact strings the #49 reply names.
        XCTAssertEqual(Kind.popupMain.rawValue, "popup-main")
        XCTAssertEqual([Kind.main, .popup, .link, .subframe].map(\.rawValue), ["main", "popup", "link", "subframe"])
    }

    @MainActor
    func testHostForDiagnostics_table() {
        XCTAssertEqual(AuthManager.hostForDiagnostics("acme.okta.com"), "acme.okta.com")
        XCTAssertEqual(AuthManager.hostForDiagnostics("login.microsoftonline.com"), "login.microsoftonline.com")
        XCTAssertEqual(AuthManager.hostForDiagnostics("a-b.example"), "a-b.example")
        XCTAssertEqual(AuthManager.hostForDiagnostics("a.b@c"), "(invalid)", "userinfo is not a host")
        XCTAssertEqual(AuthManager.hostForDiagnostics(String(repeating: "a", count: 300)), "(invalid)", "over 253 characters")
        XCTAssertEqual(AuthManager.hostForDiagnostics(String(repeating: "a", count: 64) + ".com"), "(invalid)", "a label over 63 characters")
        XCTAssertEqual(AuthManager.hostForDiagnostics("a..b"), "(invalid)", "an empty label")
        XCTAssertEqual(AuthManager.hostForDiagnostics(""), "(invalid)")
        XCTAssertEqual(AuthManager.hostForDiagnostics("acme.okta.com/app?state=x"), "(invalid)", "a path or query is not a host")
        XCTAssertEqual(AuthManager.hostForDiagnostics("müller.de"), "(invalid)", "only ASCII labels are written")
    }

    @MainActor
    func testDecidePolicy_subframeAndLinkBlocks_leaveStateUnchanged() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        XCTAssertEqual(decide(auth, login, makeSubframeAction("https://tracker.example/pixel")), .cancel)
        XCTAssertEqual(auth.loginState, .idle, "A subframe block only leaves a record")
        XCTAssertEqual(auth.loginOverlayKind, .none)

        // A policy link on the login page that opens a new window on a host outside the list
        // (anthropic.com itself is allowed, so it is not the case here).
        XCTAssertEqual(decide(auth, login, makeNilTargetAction("https://policies.example/privacy", navigationType: .linkActivated)), .cancel)
        XCTAssertEqual(auth.loginState, .idle, "A clicked link opening outside the window must not draw the SSO card")
        XCTAssertEqual(auth.loginOverlayKind, .none)

        let kinds = records(kind: "nav-decision", from: diagnostics).map { $0["kind"] as? String }
        XCTAssertEqual(kinds, ["subframe", "link"], "Both blocks are still recorded")
    }

    @MainActor
    func testDecidePolicy_mainBlockWhileSigningIn_leavesStateUnchanged() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        auth.loginState = .signingIn

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso"))

        XCTAssertEqual(auth.loginState, .signingIn, "A block after capture must not replace Finishing sign-in")
        XCTAssertEqual(auth.loginOverlayKind, .signingIn)
    }

    @MainActor
    func testDecidePolicy_mainBlockAfterCapture_leavesStateUnchanged() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        auth.captureSessionCookie(from: [makeCookie(value: "sk-captured")])
        XCTAssertEqual(auth.loginState, .signingIn)
        // Even if the state were idle again, a captured session alone must keep the card away:
        // "Try again" under a live org discovery would throw the working sign-in away.
        auth.loginState = .idle

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso"))

        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(auth.loginOverlayKind, .none)
        XCTAssertEqual(auth.pendingSessionKey, "sk-captured", "The captured key is untouched")
    }

    @MainActor
    func testRecordBlockedNavigation_collapsesIdenticalRepeats() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso?state=one"))
        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso?state=two"))
        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).count, 1,
                       "Two identical consecutive blocks write one record")

        for attempt in 0..<50 {
            decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso?attempt=\(attempt)"))
        }
        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).count, 1,
                       "Fifty identical blocks still write one record")
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage), "Setting the error is idempotent")
        XCTAssertEqual(auth.loginOverlayKind, .error)
        XCTAssertEqual(login.subviews.filter { $0.identifier == AuthManager.loginOverlayIdentifier }.count, 1,
                       "The overlay is built once, not once per retried hop")

        // A different blocked host is a new bounce and is recorded again. (Microsoft sign-in hosts
        // are allowed since issue #49, so this hop uses a company host that is still blocked.)
        decide(auth, login, makeMainFrameAction("https://adfs.example.com/adfs/ls"))
        let decisions = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(decisions.map { $0["host"] as? String }, ["acme.okta.com", "adfs.example.com"])
        XCTAssertEqual(decisions.map { $0["decision"] as? String }, ["block", "block"])
    }

    @MainActor
    func testRecordBlockedNavigation_retryRecordsTheSameHopAgain() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso"))
        auth.retryLogin()
        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso"))

        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).count, 2,
                       "After Try again the same blocked hop is a fresh attempt and is recorded again")
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage), "and the card is offered again")
    }

    @MainActor
    func testRecordBlockedNavigation_teardownThenNewWindowRecordsTheSameHopAgain() {
        // The window closed (timeout, Cancel, quit-and-reopen) and the user opens sign-in again
        // into the same blocked identity provider. Teardown must forget the collapse key, or the
        // second window's hop is silent in the export.
        let auth = makeAuthManager()
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        let first = makeLoginWebView()
        auth.loginWebView = first

        decide(auth, first, makeMainFrameAction("https://acme.okta.com/app/sso"))
        // What windowWillClose does on a real close: back to idle, then teardown. retryLogin is
        // deliberately NOT called here so only the teardown reset is under test.
        auth.loginState = .idle
        auth.stopLoginWindow()
        XCTAssertNil(auth.loginWebView, "stopLoginWindow releases the first window's web view")

        let second = makeLoginWebView()
        auth.loginWebView = second
        decide(auth, second, makeMainFrameAction("https://acme.okta.com/app/sso"))

        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).count, 2,
                       "After teardown the same blocked hop on a new window is recorded again")
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage), "and the card is shown on the new window")
    }

    @MainActor
    func testNavDecisionBlockPayload_hasExactKeysAndHostOnly() {
        // AE7: the main frame redirects to acme.okta.com with a query the record must not carry.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app?state=abc"))

        let blocks = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(blocks.count, 1)
        let payload = blocks.first ?? [:]
        XCTAssertEqual(Set(payload.keys), ["decision", "kind", "host"], "exactly decision, kind and host: \(payload)")
        XCTAssertEqual(payload["decision"] as? String, "block")
        XCTAssertEqual(payload["kind"] as? String, "main")
        XCTAssertEqual(payload["host"] as? String, "acme.okta.com", "host only, never the path or query")
    }

    @MainActor
    func testNavDecisionAllow_recordsThroughInjectedLogger() {
        // Both branches of decidePolicyFor write through the injected sink, so an allowed hop
        // is readable here too (and a host that should be blocked but is allowed shows up as
        // an `allow` record rather than vanishing into the shared logger).
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        let policy = decide(auth, login, makeMainFrameAction("https://claude.ai/login?return=LEAKEDQUERY"))

        XCTAssertEqual(policy, .allow)
        let decisions = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(decisions.count, 1)
        let payload = decisions.first ?? [:]
        XCTAssertEqual(Set(payload.keys), ["decision", "host"], "exactly decision and host: \(payload)")
        XCTAssertEqual(payload["decision"] as? String, "allow")
        XCTAssertEqual(payload["host"] as? String, "claude.ai", "host only, never the path or query")
        XCTAssertEqual(auth.loginState, .idle, "An allowed hop never touches the login state")
    }

    @MainActor
    func testNavDecisionAllow_hCaptchaSubframeIsAllowedAndRecorded() {
        // #52: the challenge arrives as a subframe load, the exact kind the export showed
        // blocked every time. Drive the same delegate path and confirm it is allowed now and
        // recorded as an `allow`, so the predicate change is covered end to end.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        let policy = decide(auth, login, makeSubframeAction("https://newassets.hcaptcha.com/captcha/v1/api.js"))

        XCTAssertEqual(policy, .allow)
        let decisions = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(decisions.count, 1)
        let payload = decisions.first ?? [:]
        XCTAssertEqual(payload["decision"] as? String, "allow")
        XCTAssertEqual(payload["host"] as? String, "newassets.hcaptcha.com", "host only, never the path")
        XCTAssertEqual(auth.loginState, .idle, "An allowed subframe hop never touches the login state")
    }

    @MainActor
    func testNavDecisionAllow_recordsValidatedHosts() {
        // Issue #49 (R10): every host an SSO sign-in visits is in the export, validated the same
        // way as blocked hosts, with no path or query.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://login.microsoftonline.com/t/oauth2/authorize?login_hint=LEAKED"))
        // Allowed by the `.claude.ai` suffix, but not a valid host name.
        XCTAssertEqual(decide(auth, login, makeSubframeAction("https://bad_host.claude.ai/frame")), .allow)

        let decisions = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(decisions.map { $0["host"] as? String }, ["login.microsoftonline.com", "(invalid)"])
        XCTAssertTrue(decisions.allSatisfy { Set($0.keys) == ["decision", "host"] })
    }

    @MainActor
    func testCreateWebView_disallowedHost_returnsNilAndRecordsPopup() {
        // AE8: a script window.open on an identity-provider URL. No popup, same overlay, kind popup.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        let popup = auth.webView(login, createWebViewWith: WKWebViewConfiguration(),
                                 for: makeNilTargetAction("https://login.microsoftonline.com/common/oauth2/authorize?state=abc", navigationType: .other),
                                 windowFeatures: WKWindowFeatures())

        XCTAssertNil(popup, "A disallowed host must not get a popup")
        XCTAssertNil(auth.popupWebView)
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage))
        XCTAssertEqual(auth.loginOverlayKind, .error)
        let blocks = records(kind: "nav-decision", from: diagnostics)
        XCTAssertEqual(blocks.count, 1)
        XCTAssertEqual(blocks.first?["kind"] as? String, "popup")
        XCTAssertEqual(blocks.first?["host"] as? String, "login.microsoftonline.com")
        XCTAssertEqual(Set((blocks.first ?? [:]).keys), ["decision", "kind", "host"])
    }

    @MainActor
    func testPopupMainBlock_retiresPopup_andRetryLeavesNoPopup() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        guard let popup = auth.webView(login, createWebViewWith: WKWebViewConfiguration(),
                                       for: makeNilTargetAction("about:blank", navigationType: .other),
                                       windowFeatures: WKWindowFeatures()) else {
            return XCTFail("about:blank must mount a popup first")
        }
        XCTAssertTrue(popup.superview === login)

        // The mounted popup's main frame hops to an identity provider.
        XCTAssertEqual(decide(auth, popup, makeMainFrameAction("https://acme.okta.com/app/sso")), .cancel)

        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).first?["kind"] as? String, "popup-main")
        XCTAssertNil(auth.popupWebView, "The popup is retired so Try again does not reload under a blank pane")
        XCTAssertNil(popup.superview, "and it is out of the view hierarchy")
        XCTAssertNil(popup.navigationDelegate)
        XCTAssertNil(popup.uiDelegate)
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage))

        auth.retryLogin()

        XCTAssertNil(auth.popupWebView)
        XCTAssertNil(popup.superview)
        XCTAssertEqual(auth.loginState, .idle)
    }

    @MainActor
    func testNavFailed_payloadHasCodeAndDomainOnly_andLeavesStateAlone() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        // The legacy domain string WebKit still reports for "frame load interrupted by policy
        // change", with the failing URL in userInfo the way WebKit supplies it.
        let error = NSError(domain: "WebKitErrorDomain", code: 102, userInfo: [
            NSURLErrorFailingURLStringErrorKey: "https://idp.example/cb?code=LEAKEDCODE&state=LEAKEDSTATE",
            NSURLErrorFailingURLErrorKey: URL(string: "https://idp.example/cb?code=LEAKEDCODE&state=LEAKEDSTATE")!,
            NSLocalizedDescriptionKey: "Frame load interrupted https://idp.example/cb?code=LEAKEDCODE"
        ])

        auth.webView(login, didFailProvisionalNavigation: nil, withError: error)

        let failures = records(kind: "nav-failed", from: diagnostics)
        XCTAssertEqual(failures.count, 1)
        let payload = failures.first ?? [:]
        XCTAssertEqual(Set(payload.keys), ["code", "domain"], "exactly code and domain: \(payload)")
        XCTAssertEqual(payload["code"] as? Int, 102)
        XCTAssertEqual(payload["domain"] as? String, "WebKitErrorDomain", "the domain string is recorded verbatim")
        XCTAssertEqual(auth.loginState, .idle, "a blocked or cancelled load leaves the login state alone")
        XCTAssertEqual(auth.loginOverlayKind, .none)
        let raw = (try? String(contentsOf: diagnostics.currentSessionFileURL!, encoding: .utf8)) ?? ""
        XCTAssertFalse(raw.contains("LEAKEDCODE") || raw.contains("idp.example"), "the failing URL never reaches the file: \(raw)")
    }

    @MainActor
    func testNavFailed_collapsesIdenticalRepeats_andRecordsADifferentCode() {
        // A page looping on one blocked redirect echoes the same WebKitErrorDomain 102 per attempt.
        // The block record is collapsed; its echo must be too, or the export fills with the noise
        // the collapse was built to stop.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        let interrupted = NSError(domain: "WebKitErrorDomain", code: 102, userInfo: nil)

        auth.webView(login, didFailProvisionalNavigation: nil, withError: interrupted)
        auth.webView(login, didFailProvisionalNavigation: nil, withError: interrupted)
        XCTAssertEqual(records(kind: "nav-failed", from: diagnostics).count, 1,
                       "Two identical consecutive failures write one record")

        let cancelled = NSError(domain: "NSURLErrorDomain", code: -999, userInfo: nil)
        auth.webView(login, didFailProvisionalNavigation: nil, withError: cancelled)
        XCTAssertEqual(records(kind: "nav-failed", from: diagnostics).map { $0["code"] as? Int }, [102, -999],
                       "A different failure is a new record")

        // Try again is a fresh attempt: the same failure is recorded once more.
        auth.retryLogin()
        auth.webView(login, didFailProvisionalNavigation: nil, withError: cancelled)
        XCTAssertEqual(records(kind: "nav-failed", from: diagnostics).count, 3)
        XCTAssertEqual(auth.loginState, .idle, "a blocked or cancelled load leaves the login state alone")
    }

    // MARK: - SSO card (issue #49)

    @MainActor
    func testDecidePolicy_mainBlockDuringSSO_showsSSOCardLeadingToGuidedManualSignIn() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://api.workos.com/sso/authorize"))
        XCTAssertEqual(decide(auth, login, makeMainFrameAction("https://adfs.example.com/adfs/ls")), .cancel)

        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoCardMessage))
        XCTAssertEqual(auth.loginOverlayKind, .error)
        let views = overlayViews(login)
        let labels = views.compactMap { ($0 as? NSTextField)?.stringValue }
        XCTAssertTrue(labels.contains(AuthManager.ssoCardTitle), "The SSO card has its own title")
        XCTAssertFalse(labels.contains("Couldn\u{2019}t finish sign-in"))
        let buttons = views.compactMap { $0 as? NSButton }
        XCTAssertEqual(buttons.first { $0.keyEquivalent == "\r" }?.title, "Sign in manually",
                       "Manual sign-in is the default action on the SSO card")
        XCTAssertTrue(buttons.contains { $0.title == "Try again" })

        let blocked = records(kind: "nav-decision", from: diagnostics).filter { $0["decision"] as? String == "block" }
        XCTAssertEqual(blocked.first?["host"] as? String, "adfs.example.com", "The blocked company host is recorded")
    }

    @MainActor
    func testDecidePolicy_mainBlockOutsideSSO_keepsTheGeneralCard() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login

        decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso"))

        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage))
        let views = overlayViews(login)
        XCTAssertTrue(views.compactMap { ($0 as? NSTextField)?.stringValue }.contains("Couldn\u{2019}t finish sign-in"))
        XCTAssertEqual(views.compactMap { $0 as? NSButton }.first { $0.keyEquivalent == "\r" }?.title, "Try again")
    }

    @MainActor
    func testDecidePolicy_subframeBlockDuringSSO_recordsWithoutACard() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        decide(auth, login, makeMainFrameAction("https://login.microsoftonline.com/t/oauth2/authorize"))
        XCTAssertEqual(decide(auth, login, makeSubframeAction("https://tracker.example/pixel")), .cancel)

        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertEqual(auth.loginOverlayKind, .none)
        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).last?["kind"] as? String, "subframe")
    }

    @MainActor
    func testSSOCardManualTapped_closesWindowAndRequestsGuidedManualSignIn() {
        let auth = makeAuthManager()
        auth.loginWebView = makeLoginWebView()
        auth.loginState = .error(AuthManager.ssoCardMessage)
        var requested: ManualSignInReason?
        auth.onManualSignInRequested = { requested = $0 }

        auth.ssoManualSignInTapped()

        XCTAssertEqual(requested, .singleSignOn)
        XCTAssertEqual(auth.loginState, .idle)
        XCTAssertNil(auth.loginWebView, "The sign-in window is torn down")
    }

    // MARK: - Manual sign-in link (issue #49)

    @MainActor
    func testManualSignInLinkAccessory_trailingLinkStartsHidden() {
        let auth = makeAuthManager()
        let accessory = AuthManager.makeManualSignInLinkAccessory(target: auth)

        XCTAssertEqual(accessory.layoutAttribute, .trailing)
        XCTAssertTrue(accessory.isHidden)
        let button = accessory.view.subviews.compactMap { $0 as? NSButton }.first
        XCTAssertEqual(button?.title, "Sign in manually instead")
        XCTAssertEqual(button?.action, #selector(AuthManager.ssoManualSignInTapped))
    }

    @MainActor
    func testManualSignInLink_showsOnlyOnWorkOSOrMicrosoftPagesWhileIdle() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let accessory = AuthManager.makeManualSignInLinkAccessory(target: auth)
        auth.manualSignInLinkAccessory = accessory

        decide(auth, login, makeMainFrameAction("https://claude.ai/login"))
        XCTAssertTrue(accessory.isHidden, "Hidden on claude.ai")

        decide(auth, login, makeMainFrameAction("https://login.microsoftonline.com/t/oauth2/authorize"))
        XCTAssertFalse(accessory.isHidden, "Visible on a Microsoft sign-in page")

        auth.loginState = .signingIn
        XCTAssertTrue(accessory.isHidden, "Hidden while sign-in is finishing")
        auth.loginState = .idle
        XCTAssertFalse(accessory.isHidden)
        auth.loginState = .error("boom")
        XCTAssertTrue(accessory.isHidden, "Hidden under the error card")
        auth.loginState = .idle

        decide(auth, login, makeMainFrameAction("https://accounts.google.com/o/saml2"))
        XCTAssertTrue(accessory.isHidden, "Hidden on a page that is not WorkOS or Microsoft")
        decide(auth, login, makeMainFrameAction("https://api.workos.com/sso/authorize"))
        XCTAssertFalse(accessory.isHidden, "Visible on a WorkOS page")
        decide(auth, login, makeSubframeAction("https://claude.ai/frame"))
        XCTAssertFalse(accessory.isHidden, "A subframe does not change the page the window shows")

        decide(auth, login, makeMainFrameAction("https://claude.ai/sso-callback"))
        XCTAssertTrue(accessory.isHidden, "Hidden once the sign-in is back on claude.ai")
    }

    @MainActor
    func testManualSignInLinkTapped_closesWindowAndRequestsGuidedManualSignIn() {
        let auth = makeAuthManager()
        auth.loginWebView = makeLoginWebView()
        var requested: ManualSignInReason?
        auth.onManualSignInRequested = { requested = $0 }

        auth.ssoManualSignInTapped()

        XCTAssertEqual(requested, .singleSignOn)
        XCTAssertNil(auth.loginWebView, "The sign-in window is torn down")
    }

    @MainActor
    func testSSOCardCopy_namesManualSignInAndNeverContinueWithEmail() {
        for copy in [AuthManager.ssoCardTitle, AuthManager.ssoCardMessage, AuthManager.ssoBlockedMessage] {
            XCTAssertFalse(copy.contains("Continue with email"), "SSO users are not sent to email sign-in: \(copy)")
            XCTAssertFalse(copy.contains("\u{2014}"), "No em dashes in user-facing copy")
        }
        XCTAssertTrue(AuthManager.ssoCardMessage.contains("Sign in manually"))
    }

    @MainActor
    func testSSOBlockedMessage_isStaticAndNamesTheRoute() {
        let copy = AuthManager.ssoBlockedMessage
        XCTAssertTrue(copy.contains("single sign-on"))
        XCTAssertTrue(copy.contains("Sign in manually"))
        XCTAssertFalse(copy.contains("\u{2014}"), "No em dashes in user-facing copy")
    }

    @MainActor
    func testSettingsCopy_disclosesBlockedHostsAndPasteOnlyHere() {
        XCTAssertTrue(SettingsCopy.diagnosticsCaption.contains("blocked"),
                      "The diagnostics caption must disclose that blocked hosts are recorded")
        XCTAssertTrue(SettingsCopy.diagnosticsCaption.contains("identity provider"))
        XCTAssertTrue(SettingsCopy.cookieHeaderHelp.contains("only here"),
                      "The paste help must say the cookie header goes only into this field")
        XCTAssertTrue(SettingsCopy.cookieHeaderHelp.contains("never into a web page"))
        XCTAssertFalse(SettingsCopy.diagnosticsCaption.contains("\u{2014}"))
        XCTAssertFalse(SettingsCopy.cookieHeaderHelp.contains("\u{2014}"))
    }

    // MARK: - Guided manual sign-in (issue #49)

    @MainActor
    func testManualSignInGuide_ssoRequestIsTakenOnce_generalRequestLeavesNothing() {
        let guide = ManualSignInGuide()
        XCTAssertFalse(guide.takePendingSSORequest())

        guide.request(.general)
        XCTAssertFalse(guide.takePendingSSORequest(),
                       "A plain request keeps today's behavior: Settings only comes to the front")

        guide.request(.singleSignOn)
        XCTAssertTrue(guide.takePendingSSORequest(), "An SSO request guides Settings to the manual sign-in field")
        XCTAssertFalse(guide.takePendingSSORequest(), "Taken once, so opening Settings later does not guide again")
    }

    @MainActor
    func testSettingsCopy_ssoStepsStartWithSSOInTheBrowserAndKeepThePasteWarning() {
        let steps = SettingsCopy.ssoCookieHeaderHelp
        XCTAssertTrue(steps.hasPrefix("1. "), "Numbered steps")
        XCTAssertTrue(steps.contains("single sign-on"), "Step 1 has the user sign in with SSO in a browser")
        XCTAssertTrue(steps.contains("never into a web page"), "The paste warning stays")
        XCTAssertFalse(steps.contains("Continue with email"))
        XCTAssertFalse(SettingsCopy.ssoManualSignInIntro.contains("\u{2014}"))
        XCTAssertFalse(steps.contains("\u{2014}"))
    }

    @MainActor
    func testEmailCodeAlert_copyNamesSingleSignOn() {
        let copy = AuthManager.makeEmailCodeAlert().informativeText
        // Issue #49: SSO can now finish in the window for Microsoft Entra companies, and email
        // sign-in is switched off where a company requires SSO, so SSO users are sent to SSO.
        XCTAssertTrue(copy.contains("If your company uses single sign-on (SSO), choose SSO"),
                      "The email-code sheet must send SSO users to SSO, not to email sign-in: \(copy)")
        XCTAssertFalse(copy.contains("single sign-on (SSO) sign-in aren't available"),
                       "SSO is no longer listed as unavailable in the window")
        XCTAssertTrue(copy.contains("Google and passkey sign-in aren't available"))
    }

    @MainActor
    func testDecidePolicy_mainFrameBlock_showsSSOErrorOverlay() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login

        let policy = decide(auth, login, makeMainFrameAction("https://acme.okta.com/app/sso?state=abc"))

        XCTAssertEqual(policy, .cancel, "The allow-list must still reject the host")
        guard case .error(let message) = auth.loginState else {
            return XCTFail("A blocked main-frame hop before capture must set the error state, got \(auth.loginState)")
        }
        XCTAssertTrue(message.contains("single sign-on"), "Copy must name single sign-on: \(message)")
        XCTAssertTrue(message.contains("Sign in manually"), "Copy must offer the manual route: \(message)")
        XCTAssertFalse(message.contains("okta"), "Copy must never carry the blocked host: \(message)")
        XCTAssertFalse(message.contains("\u{2014}"), "No em dashes in user-facing copy")
        XCTAssertEqual(auth.loginOverlayKind, .error, "The existing error overlay renders the copy")
        XCTAssertTrue(hasMountedOverlay(login))
    }

    @MainActor
    func testPresentLoginReset_afterCompletedSignIn_blockedHopShowsSSOErrorAgain() async {
        // One WebView sign-in completes (say a personal account), then the user opens sign-in
        // again to add a company account that bounces to an identity provider. Success leaves
        // `hasCapturedSession` true on the way out; the fresh window must forget it, or the
        // blocked hop is recorded and the SSO card never shows (the silent nothing of #49).
        // presentLogin builds a real window and sheet, so the reset it performs is driven here
        // through `resetLoginAttemptState`, the seam it calls.
        let auth = makeAuthManager()
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let first = WKWebView(frame: .zero, configuration: config)
        await config.websiteDataStore.httpCookieStore.setCookie(makeCookie(value: "sk-first-account"))
        auth.loginWebView = first
        mockSession.responseData = #"[{"uuid": "org-first-account"}]"#.data(using: .utf8)!
        mockSession.responseStatusCode = 200

        auth.captureSessionCookie(from: [makeCookie(value: "sk-first-account")])
        XCTAssertEqual(auth.loginState, .signingIn)
        // The success path ends in stopLoginWindow, which releases the web view.
        let finished = await waitUntil(timeout: 20) { auth.loginWebView == nil }
        XCTAssertTrue(finished, "the first sign-in did not complete within timeout")
        XCTAssertEqual(auth.accountStore.accounts.count, 1)
        XCTAssertEqual(auth.loginState, .idle, "success returns to idle")

        // Second window, same as presentLogin's fresh-window branch.
        auth.resetLoginAttemptState()
        auth.loginState = .idle
        let second = makeLoginWebView()
        auth.loginWebView = second

        let policy = decide(auth, second, makeMainFrameAction("https://acme.okta.com/app/sso?state=abc"))

        XCTAssertEqual(policy, .cancel)
        XCTAssertEqual(auth.loginState, .error(AuthManager.ssoBlockedMessage),
                       "A blocked hop on the second window must show the SSO card, not stay idle")
        XCTAssertEqual(auth.loginOverlayKind, .error)
        XCTAssertTrue(hasMountedOverlay(second))
        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).map { $0["decision"] as? String }, ["block"])
    }

    @MainActor
    func testCreateWebView_aboutBlankStillOpensPopup() {
        // Pattern #7 regression: the about: scheme is checked before the host, so Google's
        // about:blank OAuth bootstrap still gets a popup after the block recording is added.
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login

        let popup = auth.webView(login, createWebViewWith: WKWebViewConfiguration(),
                                 for: makeNilTargetAction("about:blank", navigationType: .other),
                                 windowFeatures: WKWindowFeatures())

        XCTAssertNotNil(popup, "about:blank must still open a popup (pattern #7)")
        XCTAssertTrue(popup === auth.popupWebView)
        XCTAssertEqual(auth.loginState, .idle, "An allowed popup never touches the login state")
    }

    // MARK: - Links and popups on the sign-in page

    /// What WebKit does when the page in `webView` asks for a new window.
    @MainActor
    private func openWindow(_ auth: AuthManager, from webView: WKWebView, _ url: String, _ type: WKNavigationType) -> WKWebView? {
        auth.webView(webView, createWebViewWith: WKWebViewConfiguration(), for: makeNilTargetAction(url, navigationType: type),
                     windowFeatures: WKWindowFeatures())
    }

    @MainActor
    func testClickedLinkForANewWindow_opensInTheBrowserAndLeavesTheFormInView() {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics
        var opened: [String] = []
        auth.openInBrowser = { opened.append($0.absoluteString) }

        XCTAssertNil(openWindow(auth, from: login, "https://www.anthropic.com/legal/privacy?lang=en#top", .linkActivated))
        XCTAssertEqual(opened, ["https://www.anthropic.com/legal/privacy?lang=en#top"])
        XCTAssertNil(auth.popupWebView)
        XCTAssertEqual(login.subviews.filter { $0 is WKWebView }, [])
        XCTAssertEqual(auth.loginState, .idle)

        // The browser gets only what the window itself may show.
        XCTAssertNil(openWindow(auth, from: login, "https://policies.example/privacy", .linkActivated))
        XCTAssertEqual(opened.count, 1)
        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).map { $0["host"] as? String }, ["policies.example"])
        XCTAssertEqual(auth.loginState, .idle)

        // A link without a new window is a step of the sign-in.
        let step = WebKitFakes.action(url: "https://claude.ai/login/code", targetFrame: WebKitFakes.frame(isMainFrame: true),
                                      navigationType: .linkActivated)
        XCTAssertEqual(decide(auth, login, step), .allow)
        XCTAssertEqual(opened.count, 1)

        // Google opens its sign-in from script.
        let popup = openWindow(auth, from: login, "https://accounts.google.com/o/oauth2", .other)
        XCTAssertNotNil(popup)
        XCTAssertTrue(popup?.superview === login)
        XCTAssertEqual(opened.count, 1)
    }

    /// Which of the two WebKit calls a link, on a real page. No address is loaded: the relay lets
    /// nothing but about:blank through.
    @MainActor
    func testRealPage_linksGoToTheBrowser_scriptPopupsMount_andStepsStayInTheWindow() async throws {
        let auth = makeAuthManager()
        var opened: [String] = []
        auth.openInBrowser = { opened.append($0.absoluteString) }
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let login = WKWebView(frame: NSRect(x: 0, y: 0, width: 480, height: 640), configuration: config)
        let relay = OfflineRelay(auth: auth)
        login.navigationDelegate = relay
        login.uiDelegate = relay
        auth.loginWebView = login
        login.loadHTMLString("""
            <a id=terms target=_blank rel=noopener href="https://www.anthropic.com/legal/terms">Terms</a>
            <a id=step href="https://claude.ai/login/code">Enter verification code</a>
            <button id=google onclick="window.open('https://accounts.google.com/o/oauth2', 'g', 'width=400,height=600')">Google</button>
            <a id=blank href="#" onclick="window.open('about:blank'); return false">Google</a>
            """, baseURL: nil)
        let loaded = await waitUntil(timeout: 20) { relay.finished }
        XCTAssertTrue(loaded, "setup")
        func press(_ id: String) async throws {
            _ = try await login.evaluateJavaScript("document.getElementById('\(id)').click(); 1")
        }

        try await press("terms")
        await waitUntil { !opened.isEmpty || auth.popupWebView != nil }
        XCTAssertEqual(opened, ["https://www.anthropic.com/legal/terms"])
        XCTAssertNil(auth.popupWebView)

        try await press("step")
        await waitUntil { !relay.steps.isEmpty }
        XCTAssertEqual(relay.steps, ["https://claude.ai/login/code"])
        XCTAssertNil(auth.popupWebView)

        for id in ["google", "blank"] {
            try await press(id)
            let mounted = await waitUntil { auth.popupWebView?.superview === login }
            XCTAssertTrue(mounted, id)
            auth.popupBackTapped()
            XCTAssertNil(auth.popupWebView, id)
        }
        XCTAssertEqual(opened.count, 1)
    }

    /// Google's Help, Privacy and Terms are such links, on hosts the window may show.
    @MainActor
    func testWindowRequestedByThePopup_leavesThePopupOnScreen() throws {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        var opened: [String] = []
        auth.openInBrowser = { opened.append($0.absoluteString) }
        let google = try XCTUnwrap(openWindow(auth, from: login, "https://accounts.google.com/o/oauth2", .other))

        XCTAssertNil(openWindow(auth, from: google, "https://support.google.com/accounts", .linkActivated))
        XCTAssertEqual(opened, ["https://support.google.com/accounts"])
        for url in ["https://support.google.com/accounts", "about:blank"] {
            XCTAssertNil(openWindow(auth, from: google, url, .other), url)
        }

        XCTAssertTrue(google.superview === login)
        XCTAssertTrue(auth.popupWebView === google)
        XCTAssertEqual(google.subviews.filter { $0 is WKWebView }, [])
        XCTAssertEqual(opened.count, 1)
    }

    /// A sign-in window with its title-bar links, built the way `presentLogin` builds it and never shown.
    @MainActor
    private func makeTitledWindow(_ auth: AuthManager) -> NSWindow {
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 480, height: 640), styleMask: [.titled, .closable, .resizable],
                              backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        auth.addTitlebarLinks(to: window)
        return window
    }

    /// The links a user can see and click. AppKit draws an item at the side of the title bar whatever
    /// its `isHidden` says, so this looks at the buttons.
    @MainActor
    private func visibleTitlebarLinks(_ window: NSWindow) -> [NSButton] {
        window.layoutIfNeeded()
        return window.titlebarAccessoryViewControllers.flatMap { $0.view.subviews }
            .compactMap { $0 as? NSButton }.filter { $0.window === window && !$0.isHiddenOrHasHiddenAncestor }
    }

    /// A hidden link leaves its room to the one that shows, or that one would sit on the title.
    @MainActor
    func testTitlebarLinks_eachShowsAtTheEdgeOfTheWindowOnlyWhileItIsNeeded() throws {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let window = makeTitledWindow(auth)
        func titles() -> [String] { visibleTitlebarLinks(window).map(\.title) }
        func rightEdge() throws -> CGFloat {
            let link = try XCTUnwrap(visibleTitlebarLinks(window).first)
            return link.convert(link.bounds, to: nil).maxX
        }
        XCTAssertEqual(titles(), [])

        decide(auth, login, makeMainFrameAction("https://login.microsoftonline.com/t/oauth2/authorize"))
        XCTAssertEqual(titles(), ["Sign in manually instead"])
        let edge = try rightEdge()

        _ = try XCTUnwrap(openWindow(auth, from: login, "https://accounts.google.com/o/oauth2", .other))
        XCTAssertEqual(titles(), ["Sign in manually instead", "Back to sign-in"])
        let links = visibleTitlebarLinks(window).map { $0.convert($0.bounds, to: nil) }
        XCTAssertLessThan(try XCTUnwrap(links.last).maxX, try XCTUnwrap(links.first).minX, "side by side")

        decide(auth, login, makeMainFrameAction("https://claude.ai/sso-callback"))
        XCTAssertEqual(titles(), ["Back to sign-in"])
        XCTAssertEqual(try rightEdge(), edge, accuracy: 1)

        auth.popupBackTapped()
        XCTAssertEqual(titles(), [])
    }

    @MainActor
    func testBackLink_showsOnlyWhileAPopupIsOpen() throws {
        let ends: [(name: String, end: @MainActor (AuthManager, WKWebView) -> Void)] = [
            ("the link", { auth, _ in auth.popupBackTapped() }),
            ("the popup closing itself", { $0.webViewDidClose($1) }),
            ("a blocked page", { self.decide($0, $1, self.makeMainFrameAction("https://acme.okta.com/app/sso")) }),
            ("a page that cannot load", { self.failLoad($0, $1, NSURLErrorNotConnectedToInternet) })
        ]
        for (name, end) in ends {
            let auth = makeAuthManager()
            let login = makeLoginWebView()
            auth.loginWebView = login
            let window = makeTitledWindow(auth)
            XCTAssertEqual(visibleTitlebarLinks(window), [], "no popup yet")

            let popup = try XCTUnwrap(openWindow(auth, from: login, "https://accounts.google.com/o/oauth2", .other))
            XCTAssertEqual(visibleTitlebarLinks(window).map(\.title), ["Back to sign-in"], name)

            end(auth, popup)
            XCTAssertEqual(visibleTitlebarLinks(window), [], name)
            XCTAssertNil(popup.superview, name)
        }
    }

    @MainActor
    func testBackLinkTapped_closesThePopupAndResetsTheTitle_andKeepsThePageUnderIt() throws {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let window = NSWindow(contentRect: .zero, styleMask: [.titled], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        auth.loginWindowController = NSWindowController(window: window)
        let back = AuthManager.makePopupBackLinkAccessory(target: auth)
        let popup = try XCTUnwrap(openWindow(auth, from: login, "https://accounts.google.com/o/oauth2", .other))
        window.title = "Sign in to Claude: accounts.google.com"

        let button = try XCTUnwrap(back.view.subviews.compactMap { $0 as? NSButton }.first)
        XCTAssertEqual(button.title, "Back to sign-in")
        button.performClick(nil)

        XCTAssertNil(auth.popupWebView)
        XCTAssertNil(popup.superview)
        // Or a late failure of the closed popup would put the error card over the form.
        XCTAssertNil(popup.navigationDelegate)
        XCTAssertNil(popup.uiDelegate)
        XCTAssertEqual(window.title, "Sign in to Claude")
        XCTAssertTrue(auth.loginWebView === login)
        XCTAssertEqual(login.loads, [], "the page keeps the code or address already typed")
        XCTAssertEqual(auth.loginState, .idle)
    }

    // MARK: - The 10-minute timeout

    /// The email step and the code step are one page, so no load reports that the user moved on.
    @MainActor
    func testLoginTimeout_startsAgainWhenTheWindowLosesOrGainsFocus() async throws {
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let window: NSWindowDelegate = auth
        auth.webView(login, didFinish: nil)
        var deadline = try XCTUnwrap(auth.loginTimeoutDeadline)
        var timeout = try XCTUnwrap(auth.loginTimeoutTask)
        XCTAssertEqual(deadline.timeIntervalSinceNow, 600, accuracy: 5)

        for (name, change) in [("left for the email", { window.windowDidResignKey?(Notification(name: NSWindow.didResignKeyNotification)) }),
                               ("came back with the code", { window.windowDidBecomeKey?(Notification(name: NSWindow.didBecomeKeyNotification)) })] {
            try await Task.sleep(nanoseconds: 20_000_000)
            change()
            let moved = try XCTUnwrap(auth.loginTimeoutDeadline)
            XCTAssertGreaterThan(moved, deadline, name)
            XCTAssertEqual(moved.timeIntervalSinceNow, 600, accuracy: 5, name)
            deadline = moved
            let restarted = try XCTUnwrap(auth.loginTimeoutTask)
            XCTAssertTrue(timeout.isCancelled, "\(name): the earlier one no longer closes the window")
            XCTAssertFalse(restarted.isCancelled, name)
            timeout = restarted
        }
    }

    @MainActor
    func testLoginTimeout_focusNeverStartsOneThatIsNotRunning() async {
        mockSession.responseData = orgList("org-new")
        let auth = makeAuthManager()
        let window: NSWindowDelegate = auth
        func changeFocus() {
            window.windowDidResignKey?(Notification(name: NSWindow.didResignKeyNotification))
            window.windowDidBecomeKey?(Notification(name: NSWindow.didBecomeKeyNotification))
        }
        changeFocus()
        XCTAssertNil(auth.loginTimeoutDeadline, "none was started")

        let login = makeLoginWebView()
        auth.loginWebView = login
        auth.webView(login, didFinish: nil)
        let timeout = auth.loginTimeoutTask
        auth.captureSessionCookie(from: [makeCookie(value: "sk-new")])
        await login.configuration.websiteDataStore.httpCookieStore.setCookie(makeCookie(value: "sk-new"))
        let finished = await waitUntil(timeout: 20) { auth.loginWebView == nil }
        XCTAssertTrue(finished, "setup: \(auth.loginState)")
        XCTAssertNil(auth.loginTimeoutDeadline, "the sign-in is finished")
        XCTAssertEqual(timeout?.isCancelled, true)
        // A closing window loses focus after its teardown.
        changeFocus()
        XCTAssertNil(auth.loginTimeoutDeadline, "a cancelled timeout stays cancelled")
    }

    // MARK: - What the sign-in window writes down

    /// The user turns logging on to report a sign-in that is stuck, and the cookies no longer change.
    @MainActor
    func testCookieNames_areWrittenOnceWhenLoggingIsTurnedOnDuringASignIn() async {
        let auth = makeAuthManager()
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let login = LoadRecordingWebView(frame: .zero, configuration: config)
        await config.websiteDataStore.httpCookieStore.setCookie(makeCookie(name: "activitySessionId", value: "a"))
        auth.loginWebView = login
        // Another web view closing reads the cookies the way the timer does.
        func readCookies() async {
            for _ in 0..<3 {
                auth.webViewDidClose(WKWebView(frame: .zero, configuration: WKWebViewConfiguration()))
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
        }
        auth.diagnostics = DiagnosticsLogger(directoryOverride: FileManager.default.temporaryDirectory, enabledOverride: false)
        await readCookies()

        let on = makeDiagnostics()
        auth.diagnostics = on
        await readCookies()

        let written = records(kind: "cookie-store-poll", from: on)
        XCTAssertEqual(written.map { $0["names"] as? [[String: String]] }, [[["name": "activitySessionId", "domain": "claude.ai"]]])
    }

    /// The host can be the user's employer.
    @MainActor
    func testBlockedPopup_hostIsInTheDiagnosticsFileAndNotInTheSystemLog() throws {
        let host = "idp-\(UUID().uuidString.prefix(8).lowercased()).example"
        let start = Date()
        let auth = makeAuthManager()
        let login = makeLoginWebView()
        auth.loginWebView = login
        let diagnostics = makeDiagnostics()
        auth.diagnostics = diagnostics

        XCTAssertNil(openWindow(auth, from: login, "https://\(host)/sso?code=x", .other))

        XCTAssertEqual(records(kind: "nav-decision", from: diagnostics).map { $0["host"] as? String }, [host])
        let lines = try readableSystemLog(since: start)
        XCTAssertTrue(lines.contains("Blocked popup to disallowed URL (scheme https)"), "\(lines)")
        XCTAssertFalse(lines.contains { $0.contains(host) }, "\(lines)")
    }

    // MARK: - LoginState equality

    func testLoginStateEquality() {
        XCTAssertEqual(LoginState.idle, LoginState.idle)
        XCTAssertEqual(LoginState.signingIn, LoginState.signingIn)
        XCTAssertEqual(LoginState.error("foo"), LoginState.error("foo"))
        XCTAssertNotEqual(LoginState.idle, LoginState.signingIn)
        XCTAssertNotEqual(LoginState.error("a"), LoginState.error("b"))
    }
}

/// An `HTTPDataFetching` double that runs `duringRequest` while the request is in flight, giving
/// the R10 tests a deterministic "the user did something mid-paste" moment instead of racing a
/// detached task against the network call. Kept here rather than folded into MockHTTPSession: the
/// hook has to be async so it can hop back to the main actor to touch the store, and nothing
/// outside the issue #41 restore tests needs it.
private final class InFlightHookSession: HTTPDataFetching {
    private let responseData: Data
    private let statusCode: Int
    private let duringRequest: @Sendable () async -> Void

    init(data: Data, statusCode: Int, duringRequest: @escaping @Sendable () async -> Void) {
        self.responseData = data
        self.statusCode = statusCode
        self.duringRequest = duringRequest
    }

    func data(for request: URLRequest) async throws -> (Data, URLResponse) {
        await duringRequest()
        let url = request.url ?? URL(string: "https://claude.ai")!
        let response = HTTPURLResponse(url: url, statusCode: statusCode, httpVersion: "HTTP/1.1", headerFields: nil)!
        return (responseData, response)
    }
}

// MARK: - WebKit fakes for the navigation-policy delegates (U4, issue #49)

/// `WKNavigationAction` and `WKFrameInfo` have no public initialisers, so the policy delegates are
/// driven with subclasses that override the properties the policy code reads. Every instance is
/// kept alive in `retained` for the life of the process: a subclassed action or frame that
/// deallocates tears down a WebKit-internal object that was never built and crashes the test
/// runner (EXC_BAD_ACCESS in os_unfair_lock_lock, verified with a scratch bundle on 2026-09-04).
@MainActor
enum WebKitFakes {
    static var retained: [NSObject] = []

    static func frame(isMainFrame: Bool) -> WKFrameInfo {
        let frame = FakeFrameInfo(isMainFrame: isMainFrame)
        retained.append(frame)
        return frame
    }

    static func action(url: String, targetFrame: WKFrameInfo?, navigationType: WKNavigationType) -> WKNavigationAction {
        let action = FakeNavigationAction(request: URLRequest(url: URL(string: url)!),
                                          targetFrame: targetFrame,
                                          navigationType: navigationType)
        retained.append(action)
        return action
    }
}

final class FakeFrameInfo: WKFrameInfo {
    private let fakeIsMainFrame: Bool

    init(isMainFrame: Bool) {
        self.fakeIsMainFrame = isMainFrame
        super.init()
    }

    override var isMainFrame: Bool { fakeIsMainFrame }
}

final class FakeNavigationAction: WKNavigationAction {
    private let fakeRequest: URLRequest
    private let fakeTargetFrame: WKFrameInfo?
    private let fakeSourceFrame: WKFrameInfo
    private let fakeNavigationType: WKNavigationType

    init(request: URLRequest, targetFrame: WKFrameInfo?, navigationType: WKNavigationType) {
        self.fakeRequest = request
        self.fakeTargetFrame = targetFrame
        self.fakeSourceFrame = FakeFrameInfo(isMainFrame: true)
        self.fakeNavigationType = navigationType
        super.init()
    }

    override var request: URLRequest { fakeRequest }
    override var targetFrame: WKFrameInfo? { fakeTargetFrame }
    override var sourceFrame: WKFrameInfo { fakeSourceFrame }
    override var navigationType: WKNavigationType { fakeNavigationType }
}

/// Records what the sign-in window was asked to load and loads nothing, so no test reaches claude.ai.
/// Records the clicks and scrolling that reach the page as well.
final class LoadRecordingWebView: WKWebView {
    private(set) var loads: [URLRequest] = []
    private(set) var mouseEvents: [NSEvent.EventType] = []

    override func load(_ request: URLRequest) -> WKNavigation? {
        loads.append(request)
        return nil
    }

    override func mouseDown(with event: NSEvent) { mouseEvents.append(event.type) }
    override func mouseDragged(with event: NSEvent) { mouseEvents.append(event.type) }
    override func mouseUp(with event: NSEvent) { mouseEvents.append(event.type) }
    override func rightMouseDown(with event: NSEvent) { mouseEvents.append(event.type) }
    override func rightMouseDragged(with event: NSEvent) { mouseEvents.append(event.type) }
    override func rightMouseUp(with event: NSEvent) { mouseEvents.append(event.type) }
    override func otherMouseDown(with event: NSEvent) { mouseEvents.append(event.type) }
    override func otherMouseDragged(with event: NSEvent) { mouseEvents.append(event.type) }
    override func otherMouseUp(with event: NSEvent) { mouseEvents.append(event.type) }
    override func scrollWheel(with event: NSEvent) { mouseEvents.append(event.type) }
}

/// Stands between a real page and the manager under test. It asks the manager everything WebKit asks,
/// then lets only about:blank load, so a test page never reaches the network.
@MainActor
private final class OfflineRelay: NSObject, WKNavigationDelegate, WKUIDelegate {
    private let auth: AuthManager
    private(set) var finished = false
    /// Addresses the manager let the page itself move to.
    private(set) var steps: [String] = []

    init(auth: AuthManager) { self.auth = auth }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { finished = true }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        auth.webView(webView, decidePolicyFor: action) { policy in
            guard let url = action.request.url, url.scheme != "about", action.targetFrame != nil else {
                return decisionHandler(policy)
            }
            if policy == .allow { self.steps.append(url.absoluteString) }
            decisionHandler(.cancel)
        }
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for action: WKNavigationAction,
                 windowFeatures: WKWindowFeatures) -> WKWebView? {
        let popup = auth.webView(webView, createWebViewWith: configuration, for: action, windowFeatures: windowFeatures)
        return action.request.url?.scheme == "about" ? popup : nil
    }
}

/// Stands in for claude.ai when it matters WHOSE session a request carries. Each answer is decided by
/// the session key the request goes out with: its own `Cookie` header when it ignores the shared jar,
/// the jar's key otherwise, which is how URLSession builds the header. Session `sk-X` belongs to
/// `x@test.com` in organization `org-X`. Requests can be held by path and key, then released.
private final class SessionKeyedServer: HTTPDataFetching, @unchecked Sendable {
    private let jarKey: () -> String?
    private let lock = NSLock()
    private var holds: [(path: String, key: String)] = []
    private var waiting: [CheckedContinuation<Void, Never>] = []

    init(jarKey: @escaping () -> String?) { self.jarKey = jarKey }

    var parked: Int { lock.withLock { waiting.count } }

    func hold(path: String, key: String) { lock.withLock { holds.append((path, key)) } }

    func releaseAll() {
        let released = lock.withLock { () -> [CheckedContinuation<Void, Never>] in
            defer { waiting = []; holds = [] }
            return waiting
        }
        released.forEach { $0.resume() }
    }

    func data(for request: URLRequest) async throws -> (Data, URLResponse) {
        let url = request.url!
        let key: String
        if request.httpShouldHandleCookies {
            key = await MainActor.run { jarKey() } ?? ""
        } else {
            key = (request.value(forHTTPHeaderField: "Cookie") ?? "").components(separatedBy: "; ")
                .first { $0.hasPrefix("sessionKey=") }.map { String($0.dropFirst("sessionKey=".count)) } ?? ""
        }
        if lock.withLock({ holds.contains { $0.path == url.path && $0.key == key } }) {
            await withCheckedContinuation { continuation in lock.withLock { waiting.append(continuation) } }
        }
        let person = key.replacingOccurrences(of: "sk-", with: "")
        let body: String
        switch url.path {
        case "/api/organizations": body = "[{\"uuid\":\"org-\(person)\",\"name\":\"Org \(person)\"}]"
        case "/api/account": body = "{\"email_address\":\"\(person.lowercased())@test.com\"}"
        default: body = "{}"
        }
        return (Data(body.utf8), HTTPURLResponse(url: url, statusCode: person.isEmpty ? 403 : 200, httpVersion: nil, headerFields: nil)!)
    }
}
