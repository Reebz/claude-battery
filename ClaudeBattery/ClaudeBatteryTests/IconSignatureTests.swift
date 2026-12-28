import XCTest
import AppKit
@testable import ClaudeBattery

final class RenderStateTests: XCTestCase {

    // MARK: - Authentication short-circuits everything

    func testUnauthenticated_ignoresUsageAndFailures() {
        let state = MenuBarController.renderState(
            isAuthenticated: false,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 99,
            isStale: true
        )
        XCTAssertEqual(state, .unauthenticated)

        let stateWithUsage = MenuBarController.renderState(
            isAuthenticated: false,
            authFailed: false,
            usage: Self.makeUsage(weeklyUtilization: 50.0),
            consecutiveFailures: 0,
            isStale: false
        )
        XCTAssertEqual(stateWithUsage, .unauthenticated)
    }

    // MARK: - Usage presence beats failure counters

    func testAuthenticatedWithUsage_returnsBatteryRegardlessOfFailures() {
        let usage = Self.makeUsage(weeklyUtilization: 25.0)

        let zeroFailures = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: usage,
            consecutiveFailures: 0,
            isStale: false
        )
        XCTAssertEqual(zeroFailures, .battery(usage))

        let manyFailures = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: usage,
            consecutiveFailures: 50,
            isStale: true
        )
        XCTAssertEqual(manyFailures, .battery(usage))
    }

    // MARK: - No usage, no failures -> loading

    func testAuthenticatedNoUsage_noFailures_returnsLoading() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 0,
            isStale: false
        )
        XCTAssertEqual(state, .statusLoading)
    }

    // MARK: - Stale branch boundaries

    func testStaleBranch_failuresBelowThreshold_returnsLoading() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 2,
            isStale: true
        )
        XCTAssertEqual(state, .statusLoading)
    }

    func testStaleBranch_failuresMeetThresholdButNotStale_returnsLoading() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 3,
            isStale: false
        )
        XCTAssertEqual(state, .statusLoading)
    }

    func testStaleBranch_failuresAtThresholdAndStale_returnsStale() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 3,
            isStale: true
        )
        XCTAssertEqual(state, .statusStale)
    }

    func testStaleBranch_failuresJustBelowErrorAndStale_returnsStale() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 9,
            isStale: true
        )
        XCTAssertEqual(state, .statusStale)
    }

    // MARK: - Only a refusal that needs the user draws "!"

    func testRefusal_thatNeedsTheUser_drawsTheSameMarkAsAnExpiredSession() {
        let reading = Self.makeUsage(weeklyUtilization: 25.0)
        for error in [UsagePollError.sessionExpired, .noPlanUsage, .organizationNotVisible] {
            for usage in [nil, reading] {
                XCTAssertEqual(MenuBarController.renderState(isAuthenticated: true, pollError: error, usage: usage,
                                                             consecutiveFailures: 1, isStale: false),
                               .authFailed, "\(error)")
            }
        }
        for error in [UsagePollError.regionUnavailable, .connectionBlocked] {
            func state(_ usage: UsageData?, failures: Int) -> RenderState {
                MenuBarController.renderState(isAuthenticated: true, pollError: error, usage: usage,
                                              consecutiveFailures: failures, isStale: true)
            }
            XCTAssertEqual(state(reading, failures: 12), .battery(reading), "\(error)")
            XCTAssertEqual(state(nil, failures: 1), .statusLoading, "\(error)")
            XCTAssertEqual(state(nil, failures: 3), .statusStale, "\(error)")
            XCTAssertEqual(state(nil, failures: 10), .statusError, "\(error)")
        }
    }

    // MARK: - Error branch supersedes stale

    func testErrorBranch_atThreshold_returnsError() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 10,
            isStale: false
        )
        XCTAssertEqual(state, .statusError)
    }

    func testErrorBranch_atThresholdAndStale_errorSupersedesStale() {
        let state = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: nil,
            consecutiveFailures: 10,
            isStale: true
        )
        XCTAssertEqual(state, .statusError)
    }

    // MARK: - An answer with no limits in it is not a full battery

    func testNoReading_isNeverDrawnAsABattery() throws {
        let soon = ISO8601DateFormatter().string(from: Date().addingTimeInterval(3_000))
        for body in ["{}", #"{"five_hour":null,"seven_day":null,"limits":null}"#, #"{"five_hour":null,"seven_day":null,"limits":[]}"#,
                     #"{"five_hour":{"utilization":null},"seven_day":{"utilization":null}}"#,
                     #"{"five_hour":{"utilization":null,"resets_at":"\#(soon)"}}"#] {
            let usage = try Self.makeUsage(json: body)
            func state(signedIn: Bool = true, authFailed: Bool = false, failures: Int = 0) -> RenderState {
                MenuBarController.renderState(isAuthenticated: signedIn, authFailed: authFailed, usage: usage,
                                              consecutiveFailures: failures, isStale: failures > 0)
            }
            XCTAssertEqual(state(), .statusNoReading, body)
            XCTAssertEqual(state(failures: 12), .statusNoReading, "\(body): failed polls must not redraw it")
            XCTAssertEqual(state(authFailed: true), .authFailed, body)
            XCTAssertEqual(state(signedIn: false), .unauthenticated, body)
            XCTAssertEqual(MenuBarController.countdownCell(usage: usage, enabled: true), .none, body)
        }
    }

    /// One value is enough for a battery. That includes an idle 5-hour window, which has nothing used
    /// and no reset time.
    func testOneReading_isStillABattery() throws {
        for (name, body) in [("idle session", #"{"limits":[{"kind":"session","percent":0,"resets_at":null}]}"#),
                             ("idle session, older shape", #"{"five_hour":{"utilization":0,"resets_at":null}}"#),
                             ("weekly alone", #"{"limits":[{"kind":"weekly_all","percent":0}]}"#),
                             ("weekly alone, older shape", #"{"seven_day":{"utilization":0}}"#)] {
            let usage = try Self.makeUsage(json: body)
            XCTAssertEqual(MenuBarController.renderState(isAuthenticated: true, authFailed: false, usage: usage,
                                                         consecutiveFailures: 0, isStale: false), .battery(usage), name)
            XCTAssertEqual(usage.sessionDisplayRemaining, 100, name)
        }
    }

    // MARK: - Battery case carries UsageData identity

    func testBatteryState_distinctUsageValues_areUnequal() {
        let usageA = Self.makeUsage(weeklyUtilization: 25.0)
        let usageB = Self.makeUsage(weeklyUtilization: 75.0)

        let stateA = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: usageA,
            consecutiveFailures: 0,
            isStale: false
        )
        let stateB = MenuBarController.renderState(
            isAuthenticated: true,
            authFailed: false,
            usage: usageB,
            consecutiveFailures: 0,
            isStale: false
        )
        XCTAssertNotEqual(stateA, stateB)
    }

    // MARK: - Helpers

    /// Build a UsageData by round-tripping through the JSON decoder path used in production.
    static func makeUsage(weeklyUtilization: Double) -> UsageData {
        let tier = Self.makeTier(utilization: weeklyUtilization)
        let response = UsageResponse(
            fiveHour: tier,
            sevenDay: tier,
            sevenDayOpus: tier,
            sevenDaySonnet: tier,
            extraUsage: nil,
            limits: nil,
            spend: nil
        )
        return UsageData(from: response)
    }

    /// UsageData with session (fiveHour) and weekly (sevenDay) utilization set independently.
    /// `planRatio` is what turns a weekly percentage into session units; without one no cap can
    /// happen at all, so the weekly-capped cases have to supply it.
    static func makeUsage(sessionUtilization: Double, weeklyUtilization: Double,
                          planRatio: Double? = nil) -> UsageData {
        UsageData(from: UsageResponse(
            fiveHour: Self.makeTier(utilization: sessionUtilization),
            sevenDay: Self.makeTier(utilization: weeklyUtilization),
            sevenDayOpus: nil,
            sevenDaySonnet: nil,
            extraUsage: nil,
            limits: nil,
            spend: nil
        ), planRatio: planRatio)
    }

    /// UsageData for an account with no 5-hour limit: `five_hour` null and only a weekly reading,
    /// the shape claude.ai returns for those plans. Its session fields default to an unused 100.
    static func makeWeeklyOnlyUsage(weeklyUtilization: Double) -> UsageData {
        UsageData(from: UsageResponse(
            fiveHour: nil,
            sevenDay: Self.makeTier(utilization: weeklyUtilization),
            sevenDayOpus: nil,
            sevenDaySonnet: nil,
            extraUsage: nil,
            limits: nil,
            spend: nil
        ))
    }

    /// UsageData from a whole `/usage` body.
    static func makeUsage(json: String) throws -> UsageData {
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        decoder.dateDecodingStrategy = .iso8601
        return UsageData(from: try decoder.decode(UsageResponse.self, from: Data(json.utf8)))
    }

    private static func makeTier(utilization: Double) -> UsageTier {
        let json: [String: Any] = ["utilization": utilization]
        let data = try! JSONSerialization.data(withJSONObject: json)
        let decoder = JSONDecoder()
        decoder.keyDecodingStrategy = .convertFromSnakeCase
        decoder.dateDecodingStrategy = .iso8601
        return try! decoder.decode(UsageTier.self, from: data)
    }
}

// MARK: - IconSignature composition

final class IconSignatureTests: XCTestCase {

    // MARK: - Happy path equality

    func testIdenticalInputs_areEqual() {
        let sig1 = makeSignature(
            style: .dualHorizontal,
            isMenuBarDark: true,
            isAuthenticated: true,
            usage: RenderStateTests.makeUsage(weeklyUtilization: 50.0),
            consecutiveFailures: 0,
            isStale: false
        )
        let sig2 = makeSignature(
            style: .dualHorizontal,
            isMenuBarDark: true,
            isAuthenticated: true,
            usage: RenderStateTests.makeUsage(weeklyUtilization: 50.0),
            consecutiveFailures: 0,
            isStale: false
        )
        XCTAssertEqual(sig1, sig2)
    }

    // MARK: - Each field independently differentiates

    func testStyleChange_producesUnequalSignatures() {
        let sig1 = makeSignature(style: .dualHorizontal)
        let sig2 = makeSignature(style: .minimal)
        XCTAssertNotEqual(sig1, sig2)
    }

    func testIsMenuBarDarkFlip_producesUnequalSignatures() {
        let sig1 = makeSignature(isMenuBarDark: true)
        let sig2 = makeSignature(isMenuBarDark: false)
        XCTAssertNotEqual(sig1, sig2)
    }

    func testIsAuthenticatedFlip_producesUnequalSignatures() {
        let sig1 = makeSignature(isAuthenticated: true)
        let sig2 = makeSignature(isAuthenticated: false)
        XCTAssertNotEqual(sig1, sig2)
    }

    // MARK: - Correctness gate: usage != nil bypasses failure bucket

    func testBatteryBypass_failureStateDoesNotAffectSignature() {
        let usage = RenderStateTests.makeUsage(weeklyUtilization: 30.0)

        let lowFailures = makeSignature(
            isAuthenticated: true,
            usage: usage,
            consecutiveFailures: 0,
            isStale: false
        )
        let highFailuresStale = makeSignature(
            isAuthenticated: true,
            usage: usage,
            consecutiveFailures: 50,
            isStale: true
        )

        // When usage is present, the battery renders regardless of consecutiveFailures or isStale.
        // The signature must treat these as identical to avoid spurious re-renders.
        XCTAssertEqual(lowFailures, highFailuresStale)
    }

    // MARK: - Usage value differences

    func testDistinctUsageValues_produceUnequalSignatures() {
        let usageA = RenderStateTests.makeUsage(weeklyUtilization: 20.0)
        let usageB = RenderStateTests.makeUsage(weeklyUtilization: 80.0)

        let sigA = makeSignature(isAuthenticated: true, usage: usageA)
        let sigB = makeSignature(isAuthenticated: true, usage: usageB)
        XCTAssertNotEqual(sigA, sigB)
    }

    // The stored `sessionRemaining` must stay RAW. The weekly cap lives only in the derived
    // `sessionDisplayRemaining`, never folded back into the field, because the #31 run-out
    // forecast and the Session pace still grade the true 5h window. Two snapshots with the same
    // low weekly but different raw session collapse to the same displayed value, yet must still
    // produce DIFFERENT signatures: the signature carries the whole UsageData, so it stays a
    // superset of what gets drawn - it may redraw an identical image, but never misses a changed
    // one. See IconStyleTests for the drawn-value side of the contract.
    func testWeeklyCapIsDerived_rawSessionSurvivesInTheSignature() {
        // Weekly 5 on a Max 5x ratio converts to 63.1% of a session, so both sessions above it
        // collapse onto that same displayed value.
        let high = RenderStateTests.makeUsage(sessionUtilization: 20, weeklyUtilization: 95,
                                              planRatio: PlanRatio.max5x) // session 80, weekly 5
        let low = RenderStateTests.makeUsage(sessionUtilization: 30, weeklyUtilization: 95,
                                             planRatio: PlanRatio.max5x)  // session 70, weekly 5

        XCTAssertTrue(high.isSessionWeeklyLimited)
        XCTAssertTrue(low.isSessionWeeklyLimited)
        XCTAssertEqual(high.sessionDisplayRemaining, low.sessionDisplayRemaining, accuracy: 0.01) // both -> 63.1
        XCTAssertNotEqual(high.sessionRemaining, low.sessionRemaining, accuracy: 0.01)        // 80 vs 70

        let sigHigh = makeSignature(isAuthenticated: true, usage: high)
        let sigLow = makeSignature(isAuthenticated: true, usage: low)
        XCTAssertNotEqual(sigHigh, sigLow)
    }

    // The plan ratio is a STORED field on UsageData, so it rides inside the signature with the rest
    // of the snapshot. That is what makes the menu bar repaint when the ratio arrives or changes:
    // the session and weekly numbers can be identical while the drawn Session value is not, and the
    // dedup has to notice. Had the ratio been looked up outside UsageData, the icon would keep
    // drawing the pre-conversion number until some other field happened to move.
    func testPlanRatioChange_producesUnequalSignatures() {
        let unknownPlan = RenderStateTests.makeUsage(sessionUtilization: 0, weeklyUtilization: 94)
        let max5x = RenderStateTests.makeUsage(sessionUtilization: 0, weeklyUtilization: 94,
                                               planRatio: PlanRatio.max5x)

        // The drawn number really does differ between these two, so the assertion below is about
        // the dedup rather than about two images that were never the same anyway.
        XCTAssertEqual(unknownPlan.sessionDisplayRemaining, 100, accuracy: 0.01)
        XCTAssertEqual(max5x.sessionDisplayRemaining, 75.76, accuracy: 0.01)
        XCTAssertEqual(unknownPlan.sessionRemaining, max5x.sessionRemaining, accuracy: 0.01)
        XCTAssertEqual(unknownPlan.weeklyRemaining, max5x.weeklyRemaining, accuracy: 0.01)

        XCTAssertNotEqual(makeSignature(isAuthenticated: true, usage: unknownPlan),
                          makeSignature(isAuthenticated: true, usage: max5x))
    }

    func testUsageNilVsPresent_produceUnequalSignatures() {
        let sigNil = makeSignature(isAuthenticated: true, usage: nil)
        let sigPresent = makeSignature(
            isAuthenticated: true,
            usage: RenderStateTests.makeUsage(weeklyUtilization: 50.0)
        )
        XCTAssertNotEqual(sigNil, sigPresent)
    }

    // MARK: - Failure bucket boundaries (usage=nil path)

    func testFailureBuckets_transitionsProduceUnequalSignatures() {
        let loading = makeSignature(
            isAuthenticated: true,
            usage: nil,
            consecutiveFailures: 0,
            isStale: false
        )
        let stale = makeSignature(
            isAuthenticated: true,
            usage: nil,
            consecutiveFailures: 3,
            isStale: true
        )
        let error = makeSignature(
            isAuthenticated: true,
            usage: nil,
            consecutiveFailures: 10,
            isStale: false
        )
        XCTAssertNotEqual(loading, stale)
        XCTAssertNotEqual(stale, error)
        XCTAssertNotEqual(loading, error)
    }

    // MARK: - Countdown drives the per-minute re-render

    // The countdown string is folded into the signature so a per-minute tick ("32m" -> "31m")
    // re-renders the composed icon exactly once. Two signatures identical except for the
    // countdown MUST be unequal, otherwise the new countdown would never paint.
    func testCountdownChange_producesUnequalSignatures() {
        let usage = RenderStateTests.makeUsage(weeklyUtilization: 50.0)
        let sig1 = makeSignature(isAuthenticated: true, usage: usage, countdown: "32m")
        let sig2 = makeSignature(isAuthenticated: true, usage: usage, countdown: "31m")
        XCTAssertNotEqual(sig1, sig2)
    }

    func testCountdownEmptyVsPresent_producesUnequalSignatures() {
        let usage = RenderStateTests.makeUsage(weeklyUtilization: 50.0)
        let off = makeSignature(isAuthenticated: true, usage: usage, countdown: "")
        let on = makeSignature(isAuthenticated: true, usage: usage, countdown: "4h+")
        XCTAssertNotEqual(off, on)
    }

    // A run-out that worsens from Caution to Danger can keep the same text ("14h"), and the cell
    // must still repaint in the new colour.
    func testCountdownToneChange_producesUnequalSignatures() {
        let usage = RenderStateTests.makeWeeklyOnlyUsage(weeklyUtilization: 80)
        let caution = makeSignature(isAuthenticated: true, usage: usage, countdown: "14h", tone: .caution)
        let danger = makeSignature(isAuthenticated: true, usage: usage, countdown: "14h", tone: .danger)
        XCTAssertNotEqual(caution, danger)
    }

    // Switching between a plan with a 5-hour limit and one without changes what is drawn even when
    // the numbers match, so the signature must change with it.
    func testSessionLimitPresence_producesUnequalSignatures() {
        let withSession = RenderStateTests.makeUsage(sessionUtilization: 0, weeklyUtilization: 60)
        let weeklyOnly = RenderStateTests.makeWeeklyOnlyUsage(weeklyUtilization: 60)
        XCTAssertNotEqual(makeSignature(isAuthenticated: true, usage: withSession),
                          makeSignature(isAuthenticated: true, usage: weeklyOnly))
    }

    // The session timer stays in the menu bar's own colour; a run-out cell is tinted so it cannot be
    // read as a reset timer.
    func testTintedCell_looksDifferentFromTheNeutralCell() {
        let battery = IconStyle.dualHorizontal.renderer.makeBatteryIcon(
            usage: RenderStateTests.makeUsage(weeklyUtilization: 50.0), color: .white)
        let neutral = MenuBarController.imageWithCountdownCell(
            countdown: CountdownCell(text: "4h+", tone: .neutral), batteryImage: battery, color: .white)
        let caution = MenuBarController.imageWithCountdownCell(
            countdown: CountdownCell(text: "4h+", tone: .caution), batteryImage: battery, color: .white)
        XCTAssertNotEqual(neutral.tiffRepresentation, caution.tiffRepresentation,
                          "a tinted cell must look different from the plain one")
    }

    // MARK: - Helpers

    private func makeSignature(
        style: IconStyle = .dualHorizontal,
        isMenuBarDark: Bool = true,
        isAuthenticated: Bool = true,
        usage: UsageData? = nil,
        consecutiveFailures: Int = 0,
        isStale: Bool = false,
        countdown: String = "",
        tone: CountdownCell.Tone = .neutral
    ) -> IconSignature {
        let render = MenuBarController.renderState(
            isAuthenticated: isAuthenticated,
            authFailed: false,
            usage: usage,
            consecutiveFailures: consecutiveFailures,
            isStale: isStale
        )
        return IconSignature(style: style, isMenuBarDark: isMenuBarDark, render: render,
                             countdown: CountdownCell(text: countdown, tone: tone))
    }
}

// MARK: - Appearance KVO Dedup

final class AppearanceChangeDedupTests: XCTestCase {

    // MARK: - Nil handling

    func testNilNew_returnsFalse() {
        let dark = NSAppearance(named: .darkAqua)!
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: dark, new: nil))
    }

    func testNilOld_nonNilNew_returnsTrue() {
        let dark = NSAppearance(named: .darkAqua)!
        XCTAssertTrue(MenuBarController.shouldReactToAppearanceChange(old: nil, new: dark))
    }

    func testBothNil_returnsFalse() {
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: nil, new: nil))
    }

    // MARK: - Same brightness bucket should suppress

    func testSameDarkAqua_returnsFalse() {
        let a = NSAppearance(named: .darkAqua)!
        let b = NSAppearance(named: .darkAqua)!
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: a, new: b))
    }

    func testSameAqua_returnsFalse() {
        let a = NSAppearance(named: .aqua)!
        let b = NSAppearance(named: .aqua)!
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: a, new: b))
    }

    // MARK: - Correctness gate: HighContrast sub-variants collapse to the same bucket

    // This is the fix for issue #11 — .name comparison would treat these as different.
    func testAccessibilityHighContrastDarkAqua_collapsesToDark() {
        let dark = NSAppearance(named: .darkAqua)!
        let highContrastDark = NSAppearance(named: .accessibilityHighContrastDarkAqua)!
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: dark, new: highContrastDark))
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: highContrastDark, new: dark))
    }

    func testAccessibilityHighContrastAqua_collapsesToLight() {
        let light = NSAppearance(named: .aqua)!
        let highContrastLight = NSAppearance(named: .accessibilityHighContrastAqua)!
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: light, new: highContrastLight))
        XCTAssertFalse(MenuBarController.shouldReactToAppearanceChange(old: highContrastLight, new: light))
    }

    // MARK: - Real transitions should pass

    func testDarkToLight_returnsTrue() {
        let dark = NSAppearance(named: .darkAqua)!
        let light = NSAppearance(named: .aqua)!
        XCTAssertTrue(MenuBarController.shouldReactToAppearanceChange(old: dark, new: light))
    }

    func testLightToDark_returnsTrue() {
        let dark = NSAppearance(named: .darkAqua)!
        let light = NSAppearance(named: .aqua)!
        XCTAssertTrue(MenuBarController.shouldReactToAppearanceChange(old: light, new: dark))
    }

    func testHighContrastDarkToHighContrastLight_returnsTrue() {
        let hcDark = NSAppearance(named: .accessibilityHighContrastDarkAqua)!
        let hcLight = NSAppearance(named: .accessibilityHighContrastAqua)!
        XCTAssertTrue(MenuBarController.shouldReactToAppearanceChange(old: hcDark, new: hcLight))
    }
}
