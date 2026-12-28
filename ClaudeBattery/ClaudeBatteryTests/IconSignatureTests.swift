import XCTest
import AppKit
import ServiceManagement
import SwiftUI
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

// MARK: - Spoken status

final class SpokenStatusTests: XCTestCase {
    /// What is said for the state the icon would draw.
    private func spoken(signedIn: Bool = true, _ usage: UsageData? = nil, error: UsagePollError? = nil,
                        failures: Int = 0) -> String {
        let render = MenuBarController.renderState(isAuthenticated: signedIn, pollError: error, usage: usage,
                                                   consecutiveFailures: failures, isStale: failures > 0)
        return MenuBarController.spokenStatus(render, pollError: error, consecutiveFailures: failures)
    }

    func testNumbers_areWhatIsLeft_andOnlyOnesTheIconDraws() {
        XCTAssertEqual(spoken(RenderStateTests.makeUsage(sessionUtilization: 40, weeklyUtilization: 30)),
                       "Claude Battery, session 60 percent left, weekly 70 percent left")
        XCTAssertEqual(spoken(RenderStateTests.makeWeeklyOnlyUsage(weeklyUtilization: 30)),
                       "Claude Battery, weekly 70 percent left")
    }

    /// The icon rounds a half to the even number and caps the session at what the week still allows.
    func testNumbers_matchTheIconsDigits() {
        XCTAssertEqual(spoken(RenderStateTests.makeUsage(sessionUtilization: 83.5, weeklyUtilization: 57.5)),
                       "Claude Battery, session 16 percent left, weekly 42 percent left")
        let capped = RenderStateTests.makeUsage(sessionUtilization: 0, weeklyUtilization: 99, planRatio: 0.1)
        XCTAssertEqual(capped.sessionDisplayRemaining, 10, accuracy: 0.001)
        XCTAssertEqual(spoken(capped), "Claude Battery, session 10 percent left, weekly 1 percent left")
    }

    func testNoNumbersYet() {
        XCTAssertEqual(spoken(), "Claude Battery, fetching usage")
        for failures in [1, 3, 10] {
            XCTAssertEqual(spoken(failures: failures), "Claude Battery, unable to reach Claude", "\(failures) failures")
        }
    }

    func testNoLimits() throws {
        let nothing = try RenderStateTests.makeUsage(json: "{}")
        XCTAssertEqual(spoken(nothing), "Claude Battery, no session or weekly limits reported")
        XCTAssertEqual(spoken(nothing, failures: 1), "Claude Battery, no session or weekly limits reported")
    }

    /// The last reading and the last refusal of a removed account are still in memory.
    func testSignedOut_saysNothingElse() {
        XCTAssertEqual(spoken(signedIn: false), "Claude Battery, signed out")
        XCTAssertEqual(spoken(signedIn: false, RenderStateTests.makeUsage(weeklyUtilization: 30), error: .sessionExpired, failures: 2),
                       "Claude Battery, signed out")
    }

    func testNamedReason_isSpokenByItsTitle() {
        for (error, title) in [(UsagePollError.sessionExpired, "Session expired"),
                               (.regionUnavailable, "Claude isn't available in your region"),
                               (.connectionBlocked, "Claude is blocking this connection"),
                               (.noPlanUsage, "This organization has no plan usage"),
                               (.organizationNotVisible, "This sign-in can no longer see this organization")] {
            for failures in [1, 3, 10] {
                XCTAssertEqual(spoken(error: error, failures: failures), "Claude Battery, \(title)", "\(failures) failures")
            }
        }
    }

    /// The popover shows a passing refusal above the last numbers, and the icon keeps the battery.
    func testPassingRefusal_isSpokenAfterWhatTheIconStillDraws() throws {
        let numbers = RenderStateTests.makeUsage(sessionUtilization: 40, weeklyUtilization: 30)
        XCTAssertEqual(spoken(numbers, error: .connectionBlocked, failures: 1),
                       "Claude Battery, session 60 percent left, weekly 70 percent left, Claude is blocking this connection")
        XCTAssertEqual(spoken(try RenderStateTests.makeUsage(json: "{}"), error: .regionUnavailable, failures: 1),
                       "Claude Battery, no session or weekly limits reported, Claude isn't available in your region")
        XCTAssertEqual(spoken(numbers, error: .noPlanUsage, failures: 1), "Claude Battery, This organization has no plan usage",
                       "the icon draws \"!\" and no numbers")
    }
}

// MARK: - Which press opens what

final class ClickPolicyTests: XCTestCase {
    private func opensMenu(_ type: NSEvent.EventType?, _ modifiers: NSEvent.ModifierFlags = [], buttons: Int = 0) -> Bool {
        MenuBarController.clickOpensMenu(eventType: type, modifiers: modifiers, pressedMouseButtons: buttons)
    }

    func testRightClick_opensTheMenu() {
        XCTAssertTrue(opensMenu(.rightMouseUp))
        XCTAssertTrue(opensMenu(.rightMouseDown))
        XCTAssertTrue(opensMenu(.leftMouseUp, buttons: 0b10), "a right click that macOS reports as an ordinary one")
        XCTAssertTrue(opensMenu(.leftMouseDown, buttons: 0b11))
    }

    func testControlClick_opensTheMenu() {
        XCTAssertTrue(opensMenu(.leftMouseUp, .control))
        XCTAssertTrue(opensMenu(.leftMouseDown, [.control, .shift]))
        XCTAssertFalse(opensMenu(.leftMouseUp, [.control, .option]), "Control-Option is VoiceOver's own key pair")
    }

    func testEverythingElse_opensThePopover() {
        XCTAssertFalse(opensMenu(.leftMouseUp))
        XCTAssertFalse(opensMenu(.leftMouseUp, [.option, .command, .shift], buttons: 0b01))
        XCTAssertFalse(opensMenu(nil))
        XCTAssertFalse(opensMenu(nil, .control, buttons: 0b10), "a press with no click behind it")
        XCTAssertFalse(opensMenu(.keyDown, .control))
        XCTAssertFalse(opensMenu(.appKitDefined))
    }
}

// MARK: - The status button itself

/// Drives the real `MenuBarController` through its status button. The button sits in a menu bar of the
/// test's own, which is never on screen, except in the redraw test. Whatever a press would open is
/// recorded instead.
@MainActor
final class StatusItemInteractionTests: XCTestCase {
    private let suiteName = "test.StatusItemInteraction.\(UUID().uuidString)"
    private var http: MockHTTPSession!
    private var store: AccountStore!
    private var auth: AuthManager!
    private var usage: UsageService!
    private var controller: MenuBarController!
    private var button: NSStatusBarButton!

    override func setUp() async throws {
        let storage = StorageService(defaults: UserDefaults(suiteName: suiteName)!, prefix: "cb_")
        storage.saveAccounts([Account(email: "a@example.com", sessionKey: "fake", organizationId: "org-1")])
        http = MockHTTPSession()
        store = AccountStore(storage: storage)
        auth = AuthManager(storage: storage, accountStore: store, session: http)
        usage = UsageService(storage: storage, accountStore: store, session: http)
        try startController()
    }

    private func startController(onScreen: Bool = false) throws {
        let statusBar = TestStatusBar()
        statusBar.isOnScreen = onScreen
        controller = MenuBarController(accountStore: store, authManager: auth, usageService: usage,
                                       updateChecker: UpdateChecker(session: http), statusBar: statusBar)
        button = try XCTUnwrap(statusBar.item?.button)
    }

    override func tearDown() async throws {
        button = nil
        controller = nil
        ClaudeAPI.clearClaudeCookies()
        UserDefaults.standard.removePersistentDomain(forName: suiteName)
    }

    private func poll(_ status: Int, _ body: String = "{}") async {
        http.responseStatusCode = status
        http.responseData = Data(body.utf8)
        await usage.pollUsage()
    }

    private func pollNumbers() async {
        await poll(200, #"{"five_hour":{"utilization":40},"seven_day":{"utilization":30}}"#)
        await assertSays("Claude Battery, session 60 percent left, weekly 70 percent left")
    }

    /// A poll reaches the icon through a throttle, so the words get a moment to follow it.
    private func assertSays(_ words: String, line: UInt = #line) async {
        let deadline = Date().addingTimeInterval(5)
        while button.accessibilityLabel() != words, Date() < deadline {
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTAssertEqual(button.accessibilityLabel(), words, line: line)
    }

    // MARK: Words

    func testFirstFailedPoll_changesTheWordsAndNotTheIcon() async {
        await assertSays("Claude Battery, fetching usage")
        let icon = button.image
        await poll(500)
        await assertSays("Claude Battery, unable to reach Claude")

        // Another failure of the same kind has nothing new to say.
        let saidAgain = XCTKVOExpectation(keyPath: "accessibilityLabel", object: button!)
        saidAgain.isInverted = true
        await poll(500)
        await fulfillment(of: [saidAgain], timeout: 1)
        XCTAssertTrue(button.image === icon, "the icon was drawn again")
    }

    func testPassingRefusal_changesTheWordsAndNotTheIcon() async {
        await pollNumbers()
        let icon = button.image
        await poll(403, #"{"error":{"details":{"error_code":"region_unavailable"}}}"#)
        await assertSays("Claude Battery, session 60 percent left, weekly 70 percent left, Claude isn't available in your region")
        XCTAssertTrue(button.image === icon, "the icon was drawn again")
        await pollNumbers()
    }

    // MARK: Presses

    /// What one click opens. `held` and `buttons` are the live state of the keyboard and the mouse, which
    /// macOS 27 does not copy onto the event it sends.
    private func opened(by type: NSEvent.EventType, _ flags: NSEvent.ModifierFlags = [], held: NSEvent.ModifierFlags = [],
                        buttons: Int = 0, popoverIsOpen: Bool = false) -> [String] {
        let event = NSEvent.mouseEvent(with: type, location: .zero, modifierFlags: flags, timestamp: 0, windowNumber: 0,
                                       context: nil, eventNumber: 0, clickCount: 1, pressure: 0)
        return AppKitStandIns.opened(event: event, held: held, buttons: buttons, popoverIsOpen: popoverIsOpen) {
            NSApp.sendAction(button.action!, to: button.target, from: button)
        }
    }

    /// VoiceOver, Voice Control and menu bar managers press the icon with no event at all.
    func testAccessibilityPress_opensThePopover() {
        XCTAssertEqual(AppKitStandIns.opened(event: nil, held: [.control, .option]) { _ = button.accessibilityPerformPress() },
                       ["popover"])
    }

    func testLeftClick_opensThePopover() {
        XCTAssertEqual(opened(by: .leftMouseUp), ["popover"])
        XCTAssertEqual(opened(by: .leftMouseUp, held: [.control, .option]), ["popover"])
    }

    func testSecondPress_closesTheOpenPopover() {
        XCTAssertEqual(opened(by: .leftMouseUp, popoverIsOpen: true), ["close"])
        XCTAssertEqual(AppKitStandIns.opened(event: nil, popoverIsOpen: true) { _ = button.accessibilityPerformPress() },
                       ["close"])
    }

    func testRightClick_opensTheMenu() {
        XCTAssertEqual(opened(by: .rightMouseUp), ["menu"])
        XCTAssertEqual(opened(by: .leftMouseUp, buttons: 0b10), ["menu"])
    }

    func testControlClick_opensTheMenu() {
        XCTAssertEqual(opened(by: .leftMouseUp, .control), ["menu"])
        XCTAssertEqual(opened(by: .leftMouseUp, held: .control), ["menu"])
    }

    // MARK: Redraws

    /// Issue #11: drawing the icon must never cause another draw. This flips the button's own appearance,
    /// the path that looped, then checks that nothing more is drawn. It is the one test that puts its icon
    /// in the real menu bar, for about a second: with two displays macOS answers every new image there
    /// with more appearance changes, which is what fed the loop. Off screen it reports none.
    func testAppearanceFlips_redrawOncePerFlipAndThenStop() async throws {
        try startController(onScreen: true)
        await pollNumbers()
        var draws = 0
        let observation = button.observe(\.image) { _, _ in draws += 1 }
        defer { observation.invalidate() }
        for flip in 0..<6 {
            button.appearance = NSAppearance(named: flip.isMultiple(of: 2) ? .aqua : .darkAqua)
            try await Task.sleep(nanoseconds: 60_000_000)
        }
        let afterFlips = draws
        XCTAssertGreaterThan(afterFlips, 0, "the flips have to reach the icon, or this proves nothing")
        XCTAssertLessThanOrEqual(afterFlips, 6)
        for _ in 0..<20 {
            button.needsDisplay = true
            button.displayIfNeeded()
            try await Task.sleep(nanoseconds: 20_000_000)
        }
        XCTAssertEqual(draws, afterFlips, "showing the icon drew it again")
    }

    // MARK: Quit

    /// The menu is not the only way out, in case a macOS version stops sending the right click.
    func testSettings_hasAQuitButton() async throws {
        let enhanced = NSAccessibility.Attribute(rawValue: "AXEnhancedUserInterface")
        NSApp.accessibilitySetValue(true, forAttribute: enhanced)
        defer { NSApp.accessibilitySetValue(false, forAttribute: enhanced) }
        // Settings re-registers the login item when it finds it on, and this app is not the installed one.
        let loginItem = class_getInstanceMethod(SMAppService.self, #selector(getter: SMAppService.status))!
        let off = class_getInstanceMethod(AppKitStandIns.self, #selector(AppKitStandIns.loginItemOff))!
        method_exchangeImplementations(loginItem, off)
        defer { method_exchangeImplementations(loginItem, off) }

        let window = NSWindow(contentRect: NSRect(x: -6000, y: -6000, width: 350, height: 1200), styleMask: [.borderless],
                              backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        defer { window.close() }
        let view = NSHostingView(rootView: SettingsView(accountStore: store, authManager: auth, closeWindow: {}))
        window.contentView = view
        view.layoutSubtreeIfNeeded()
        var quit = find("Quit Claude Battery", under: view)
        for _ in 0..<100 where quit == nil {
            try await Task.sleep(nanoseconds: 10_000_000)
            quit = find("Quit Claude Battery", under: view)
        }
        let quitButton = try XCTUnwrap(quit, "Settings has no Quit button")
        XCTAssertEqual(AppKitStandIns.opened(event: nil) { _ = quitButton.accessibilityPerformPress?() }, ["quit"])
    }

    private func find(_ label: String, under node: AnyObject) -> AnyObject? {
        if (node.accessibilityLabel?() ?? nil) == label { return node }
        for child in (node.accessibilityChildren?() ?? nil) ?? [] {
            if let hit = find(label, under: child as AnyObject) { return hit }
        }
        return nil
    }
}

/// Hands the controller a real status item and lets the test reach it. Only the system's own menu bar is
/// ever on screen.
private final class TestStatusBar: NSStatusBar {
    var isOnScreen = false
    private(set) weak var item: NSStatusItem?

    override func statusItem(withLength length: CGFloat) -> NSStatusItem {
        let item = isOnScreen ? NSStatusBar.system.statusItem(withLength: length) : super.statusItem(withLength: length)
        // An item that goes away takes its saved menu bar position with it. Under the default name that
        // would be the position of the installed app's icon.
        item.autosaveName = "StatusItemInteractionTests"
        self.item = item
        return item
    }
}

/// Stand-ins for the AppKit calls that read the mouse and keyboard, put something on screen or quit. They
/// are in place only while `opened` runs its press. `self` is not one of these inside them.
private final class AppKitStandIns: NSObject {
    private static var log: [String] = []
    private static var event: NSEvent?
    private static var held: NSEvent.ModifierFlags = []
    private static var buttons = 0
    private static var popoverIsOpen = false

    @MainActor
    static func opened(event: NSEvent?, held: NSEvent.ModifierFlags = [], buttons: Int = 0, popoverIsOpen: Bool = false,
                       by press: () -> Void) -> [String] {
        (log, self.event, self.held, self.buttons, self.popoverIsOpen) = ([], event, held, buttons, popoverIsOpen)
        func instance(_ cls: AnyClass, _ original: Selector, _ standIn: Selector) -> (Method, Method) {
            (class_getInstanceMethod(cls, original)!, class_getInstanceMethod(self, standIn)!)
        }
        let swaps = [
            instance(NSPopover.self, #selector(NSPopover.show(relativeTo:of:preferredEdge:)), #selector(show)),
            instance(NSPopover.self, #selector(getter: NSPopover.isShown), #selector(isShown)),
            instance(NSPopover.self, #selector(NSPopover.performClose), #selector(performClose)),
            instance(NSMenu.self, #selector(NSMenu.popUp(positioning:at:in:)), #selector(popUp)),
            instance(NSApplication.self, #selector(NSApplication.activate(ignoringOtherApps:)), #selector(activate)),
            instance(NSApplication.self, #selector(NSApplication.terminate), #selector(terminate)),
            instance(type(of: NSApp), #selector(getter: NSApplication.currentEvent), #selector(currentEvent)),
            (class_getClassMethod(NSEvent.self, NSSelectorFromString("modifierFlags"))!, class_getClassMethod(self, #selector(modifierFlags))!),
            (class_getClassMethod(NSEvent.self, NSSelectorFromString("pressedMouseButtons"))!, class_getClassMethod(self, #selector(pressedMouseButtons))!),
        ]
        for (a, b) in swaps { method_exchangeImplementations(a, b) }
        defer { for (a, b) in swaps { method_exchangeImplementations(a, b) } }
        press()
        return log
    }

    @objc private func show(_ rect: NSRect, of view: NSView, edge: NSRectEdge) { AppKitStandIns.log.append("popover") }
    @objc private func isShown() -> Bool { AppKitStandIns.popoverIsOpen }
    @objc private func performClose(_ sender: Any?) { AppKitStandIns.log.append("close") }
    @objc private func popUp(_ item: NSMenuItem?, at point: NSPoint, in view: NSView?) -> Bool {
        AppKitStandIns.log.append("menu")
        return true
    }
    @objc private func activate(_ flag: Bool) {}
    @objc private func terminate(_ sender: Any?) { AppKitStandIns.log.append("quit") }
    @objc private func currentEvent() -> NSEvent? { AppKitStandIns.event }
    @objc private class func modifierFlags() -> NSEvent.ModifierFlags { held }
    @objc private class func pressedMouseButtons() -> Int { buttons }
    @objc func loginItemOff() -> Int { SMAppService.Status.notRegistered.rawValue }
}
