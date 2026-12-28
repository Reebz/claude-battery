import Combine
import SwiftUI
import UserNotifications

@main
struct ClaudeBatteryApp: App {
    @NSApplicationDelegateAdaptor private var appDelegate: AppDelegate

    var body: some Scene {
        Settings {
            if let accountStore = appDelegate.accountStore,
               let authManager = appDelegate.authManager {
                SettingsView(
                    accountStore: accountStore,
                    authManager: authManager,
                    closeWindow: { NSApp.keyWindow?.close() }
                )
            }
        }
    }
}

@MainActor
class AppDelegate: NSObject, NSApplicationDelegate {
    private var storage: StorageService!
    var accountStore: AccountStore!
    var authManager: AuthManager!
    private var usageService: UsageService!
    private var updateChecker: UpdateChecker!
    private var menuBarController: MenuBarController!
    private var cancellables = Set<AnyCancellable>()

    /// The copy of this app, if any, that was already running when this one started. Two copies
    /// opened together, as at login, see each other, so only the later one may find the other or both
    /// would quit. The process id decides when the launch times are equal or one is missing, as it is
    /// for a copy run from a shell.
    static func otherCopy(among running: [NSRunningApplication],
                          than me: NSRunningApplication = .current) -> NSRunningApplication? {
        running.first { other in
            guard other != me, !other.isTerminated else { return false }
            if let theirs = other.launchDate, let mine = me.launchDate, theirs != mine { return theirs < mine }
            return other.processIdentifier < me.processIdentifier
        }
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        #if DEBUG
        // The unit tests run inside this app, under its real bundle id. Without this check the test
        // host opens the developer's own saved accounts, polls claude.ai with their session and
        // shows its windows.
        if ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil { return }
        #endif

        // macOS starts a second process when the app is opened from another folder. Each copy keeps the
        // whole account list in memory and saves all of it, so two at once undo each other's changes.
        // Checked before anything reads or writes storage.
        if let other = Self.otherCopy(among: NSRunningApplication.runningApplications(
            withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")) {
            NSApp.activate(ignoringOtherApps: true)
            let alert = NSAlert()
            alert.messageText = "Claude Battery is already running"
            alert.informativeText = "The running copy was opened from \(other.bundleURL?.path ?? "an unknown location"). To use the copy you just opened, right-click the Claude Battery icon in the menu bar, choose Quit, then open this copy again."
            alert.addButton(withTitle: "OK")
            alert.runModal()
            NSApp.terminate(nil)
            return
        }

        storage = StorageService()
        accountStore = AccountStore(storage: storage)
        authManager = AuthManager(storage: storage, accountStore: accountStore)
        usageService = UsageService(storage: storage, accountStore: accountStore)

        Self.connect(accountStore, authManager, usageService).forEach { $0.store(in: &cancellables) }

        // Say how many organizations a browser sign-in repaired (R6, issue #41). The manual paste
        // path returns its confirmation and Settings prints it inline; this path closes its window
        // and returns nothing, so an alert is the only place the count can land. Presented on the
        // next main-actor turn so the sign-in window has finished closing first - the message is
        // about a finished sign-in, not a step inside one.
        authManager.onSignInConfirmation = { message in
            Task { @MainActor in
                // LSUIElement app: without this the alert can open behind whatever the user is
                // looking at, the same reason every other window here activates first.
                NSApp.activate(ignoringOtherApps: true)
                let alert = NSAlert()
                alert.messageText = "Sign-in complete"
                alert.informativeText = message
                alert.alertStyle = .informational
                alert.addButton(withTitle: "OK")
                alert.runModal()
            }
        }

        updateChecker = UpdateChecker()
        updateChecker.startChecking()

        menuBarController = MenuBarController(
            accountStore: accountStore,
            authManager: authManager,
            usageService: usageService,
            updateChecker: updateChecker
        )

        // Route the login error overlay's "Sign in manually" button to the Settings paste
        // section (U5) so a user whose account can't complete the embedded flow has a floor.
        authManager.onManualSignInRequested = { [weak self] reason in
            self?.menuBarController.showManualSignIn(for: reason)
        }

        // Set notification delegate early
        UNUserNotificationCenter.current().delegate = usageService

        // Start polling if we have an active account, or auto-present
        // sign-in if this is a fresh install with no accounts
        if let active = accountStore.activeAccount {
            usageService.startPolling()
            Task { await authManager.correctOwner(of: active.id) }
        } else if accountStore.accounts.isEmpty {
            authManager.presentLogin()
        }
    }

    /// What polling, sign-in and the account list tell each other. Keep the result for as long as they
    /// should. Separate from the launch, which the unit tests skip, so they can connect their own.
    static func connect(_ accountStore: AccountStore, _ authManager: AuthManager,
                        _ usageService: UsageService) -> [AnyCancellable] {
        // Stops polling and nothing else: a failed poll is about the stored account and says nothing
        // about a sign-in that is open.
        usageService.onAuthFailure = { [weak usageService] in usageService?.stopPolling() }

        // Restarts polling after any successful authentication. The subscriber below also fires when
        // the account already active is made active again, but not when a paste refreshes that account
        // in place.
        authManager.onAuthSuccess = { [weak usageService] in usageService?.switchAccount() }

        // Pause polling across the network windows of a manual sign-in (R11, issue #41). Two narrow
        // callbacks rather than handing AuthManager the polling service, which it has never held
        // and does not need to know about (KTD7). A poll answered mid-sign-in picks up whichever
        // cookies are in the shared jar when the request goes out, so it can be answered with the
        // pasted account's credentials and 403 a healthy account into an expired state.
        authManager.onSuspendPolling = { [weak usageService] in usageService?.suspendPolling() }
        authManager.onResumePolling = { [weak usageService] in usageService?.resumePolling() }

        return [
            accountStore.$activeAccountId
                .dropFirst()
                .receive(on: RunLoop.main)
                .sink { [weak authManager, weak usageService] activeId in
                    if let activeId {
                        usageService?.switchAccount()
                        Task { await authManager?.correctOwner(of: activeId) }
                    } else {
                        usageService?.stopPolling()
                    }
                },
            // The check at launch can come before the network is up. A good poll shows that it is.
            usageService.$lastSuccessfulFetch
                .compactMap { $0 }
                .receive(on: RunLoop.main)
                .sink { [weak accountStore, weak authManager] _ in
                    guard let active = accountStore?.activeAccountId else { return }
                    Task { await authManager?.correctOwner(of: active) }
                }
        ]
    }

    func applicationWillTerminate(_ notification: Notification) {
        // Write the diagnostic session-end marker + final synchronize on quit. No-op when
        // diagnostic logging is disabled (the gate inside flush handles it).
        DiagnosticsLogger.shared.flush()
    }
}
