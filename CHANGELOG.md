# Change Log

### v1.78

**Accounts**
- Two people in the same Claude organization can now both be added. The app kept one account per organization, so signing in as the second person replaced the first one, which then showed the second person's usage (issue #64).
- If this already happened to you, first open the account that is left. The app corrects the address on it. Then sign in once more as the other person, because the app no longer has their session.
- If the app can't tell whose account a sign-in would replace, it changes nothing and names the account in the message.
- One damaged saved account no longer empties the whole list.
- Opening a second copy of the app now tells you where the first one is running and quits. Two copies used to overwrite each other's accounts.
- The low-usage alert names the organization when two accounts share an email address.

**Popover**
- The account list and the Settings gear now stay available when an account is expired, blocked or unreachable. They used to disappear, so you could not switch to a working account.
- When the first request fails, the popover says "Unable to reach Claude" right away and offers Retry Now. It used to say "Fetching usage..." for up to an hour.

**Clearer reasons**
- "Session expired" now appears only when your session really was refused. A blocked connection, an API organization with no plan usage, and an organization you no longer belong to each get their own message and next step.
- API-only organizations are left out when you sign in, because the app has nothing to show for them.
- These build on a clean-up of the error handling by @AllDmeat in #61.

**Usage numbers**
- When Claude reports no usage limits for an account, the menu bar shows "--" and the popover says so. The app used to draw two full green batteries.
- A plan change is now noticed within 6 hours, without signing in again. Pro plans now also convert the Session dial with the right ratio.
- The usage numbers no longer wait for the credits request, and the credits row no longer disappears when that request fails.

**Sign-in**
- A sign-in page that can't load now shows an error with a working "Try again", instead of a blank window.
- "Try again" after Claude refuses a session now starts fresh. It used to pick up the same refused session.
- Cloudflare's "verify you are human" box can now appear in the sign-in window.
- While a popup is open, "Back to sign-in" in the title bar closes it.
- The sign-in window no longer times out while you are reading your email. The 10 minutes start again when you leave the window or come back to it.
- Links in the sign-in page, such as the privacy policy, open in your browser.
- Manual sign-in accepts a pasted line that starts with "Cookie:".
- "Sign in manually instead" now shows only on a company's sign-in page, as intended.
- Opening the popover or removing an account no longer disturbs a sign-in that is still running.

**Menu bar and VoiceOver**
- VoiceOver, Voice Control and menu bar managers can now open the app. A press from them used to do nothing.
- Control-click opens the menu, like a right-click.
- VoiceOver reads what the icon shows, and the dials now say how much is left.
- Settings has a "Quit Claude Battery" button.
- The Stacked Bars icon now shows when you are signed out, loading or need to sign in. These states used to look the same.

**Diagnostics**
- The exported log now records which limits Claude reported and why a request failed, with no addresses or names.
- The host of a blocked popup no longer appears in the macOS system log.

### v1.77

**Plans with no 5-hour limit**
- Ultra accounts have no 5-hour limit, but the app still drew a Session battery stuck at 100% with "No reset time". The app now reads the limit from each usage response instead of the plan name, because claude.ai still names these plans Max 20x.
- On such an account every menu bar icon style shows the weekly value alone, and the popover shows the Weekly card on its own, with its lines beside the dial.
- The menu bar countdown now shows how long until you run out at your current pace (for example "14h" or "3d"), tinted like the Weekly dial's pace word. It shows only when you are on pace to run out before your weekly reset. The setting is now called "Show countdown in menu bar" and keeps its saved value.
- On an empty week, the Text Only and Dual Horizontal icons draw the lone weekly value in red, so the menu bar still warns you.
- Accounts with a 5-hour limit keep both batteries and the session countdown.

**Popover**
- A gear in the footer opens Settings. It replaces the hint to right-click the menu bar icon.
- The active account row has a grey fill and a bold name instead of a green fill. The green dot stays.
- The Credits status sits on its own line and wraps, so "Paused - monthly limit reached" is no longer cut off.
- The run-out line is semibold and drops a zero last field ("Out in ~11h", not "~11h 00m"). The reset countdown keeps its padding.
- The footer text is a fixed grey, so it stays readable whatever the wallpaper behind the popover.

### v1.75

**Sign-in with single sign-on (SSO)**
- "Sign in with SSO" can now finish inside the sign-in window for companies that use Microsoft Entra ID. The window used to block claude.ai's hand-off to WorkOS before the company's Microsoft page could load (issue #49). It now allows an exact list of WorkOS and Microsoft sign-in hosts, in the window itself only, never in popups. No wildcard host was added.
- When a company's sign-in page still can't open in the window, such as an ADFS or Okta server, a card now says so and makes "Sign in manually" its default button. Trying again would only reach the same blocked page.
- While a WorkOS or Microsoft page is showing, a "Sign in manually instead" link sits in the window's title bar. It covers companies that refuse sign-in from an app window, for example when they require a managed device.
- Manual sign-in from the SSO card or the link opens Settings at the manual sign-in field, with steps for copying your session from a browser where you signed in with SSO.
- No sign-in message tells SSO users to choose "Continue with email" any more. Companies that require SSO switch email sign-in off, so that advice was a dead end.

**Dropped VPN no longer signs you out**
- When a VPN drops, claude.ai answers usage requests with a 403 "region_unavailable". The app used to read that as an expired session, stop polling, and show "Session expired" until you signed in again. It now backs off and retries (2, 5, 10, then 30 minutes) and never signs you out. The popover shows a "Claude isn't available in your region" card with a Retry Now button, and opening the popover retries right away. Windows gets the same back-off (fix contributed by @AllDmeat in #58).
- A retry that succeeds after a run of failures now refreshes at the normal interval again, instead of waiting out the longest backoff.

**Popover**
- With one account, the link under the dials now reads "Add another account" instead of "Add Account", since an account already exists (issue #53).
- The popover now opens with nothing selected for the keyboard. With macOS Keyboard navigation turned on, it used to put keyboard focus on the first button every time it opened, which drew a blue outline around the one-account link. Press Tab to move focus in, and the outline is drawn fresh at the current text size.

**Diagnostics**
- Exports now record the host of every page the sign-in window allowed, checked the same way as blocked hosts, so an export shows which sign-in step was reached.

### v1.73

**Session and Weekly Dials**
- The lines under each dial now read pace word, then the reset countdown, then the run-out estimate at the bottom only when there is one, so the countdown keeps the same slot either way. The countdown and the run-out are now white, medium weight, and 11pt, up from 10pt regular in grey. Nothing had shrunk in v1.72. The grey on the dark card had cut the contrast from about 15:1 to about 5.3:1 (issue #53).
- A dial with no reset window now reads "No reset time" instead of "Reset time unavailable". The shorter wording still fits at the larger text sizes, so it does not have to shrink to stay on one line.
- VoiceOver reads the reset before the run-out, matching the order on screen.

**Settings**
- A new "Text size" slider in Settings moves every text size in the usage popover together, six steps from 3 points smaller to 2 points larger, with the default in the middle. The caption above it reports the resulting size of the countdown line, such as "Text size: 11pt". Only the popover changes, so the menu bar icon and the Settings window stay as they are. The slider stops at 2 points larger because the popover is a fixed 300pt panel, and at that step the longest countdown just fits its card.

**Popover**
- The footer now reads "Usage updated just now", with the version after it. v1.72 put the version first ("v1.72 · Updated just now"), and read that way it looked like a check for app updates. The line shows how long ago the app last fetched your usage numbers from claude.ai, which it does about every 2 minutes (issue #48).

**Sign-In**
- The sign-in window now allows hCaptcha, both `hcaptcha.com` and every `*.hcaptcha.com` host, following hCaptcha's own Content Security Policy guidance. The login page's hidden hCaptcha frame was blocked on every load before this, so if claude.ai ever shows a visible "verify you are human" box on the email-code path, it can now draw. The session cookie is still only accepted from claude.ai (issue #52).

**Documentation**
- The README now says why the Models card shows the bars it does. Under All Models the card draws one bar for each model that has its own weekly limit in your account's usage data, so a model without one gets no bar and counts only toward the combined total (issue #42).
- The popover screenshot in the README and on the website now shows the current popover. The old one predated the v1.60 concentric arcs and still showed the Claude Design row, which the popover no longer draws.

### v1.72

**Session and Weekly Dials**
- Each dial now shows a run-out estimate under its pace word, such as "Out in ~1h 20m", when usage is running ahead of the clock. It is relative, so it cannot be mistaken for a reset time, and it hides when there is nothing sound to project (issue #31).
- Each dial's reset countdown now sits directly under it, refreshed once a minute while the popover is open, and the separate Resets card is gone. A plan with no reset window reads "Reset time unavailable" (issue #44).
- The outer ring now follows the pace word under it, green for On Track, orange for Caution, red for Danger, and both turn red whenever less than 20% is left, which is the same point the menu-bar icon turns red. Between 20% and 45% left the ring can differ from the icon, since the ring reads pace and the icon reads level. The inner time ring is now a neutral grey so it no longer competes with the pace colour (issue #46).

**Version**
- The running version now shows in the popover footer ("v1.72 · Updated just now") and as the first row of the right-click menu (issue #48).

**Sign-In**
- When the sign-in window blocks a single sign-on redirect, it now says so and offers "Sign in manually" instead of doing nothing. Every blocked hop is recorded in the diagnostics export with its kind and host, never the full URL, so the cause can be diagnosed. The list of allowed hosts is unchanged (issue #49).

### v1.70

**Session Dial**
- When your weekly limit is nearly gone, the Session dial now converts what is left of the week into session terms instead of showing the weekly percentage on a gauge that measures sessions. With 6% of a week left on Max 5x it reads 76%, because that is roughly how much of a 5-hour window you can still use. It previously read 6%, which made a full session look empty.
- The app reads your plan from your account to do that conversion. On a plan it does not recognise, it shows the true session number rather than guessing.
- Each account also works out its own conversion from your real usage over time, and once that is reliable it is used in place of the published figures.
- An exhausted week now reads 0% and says so, even before the app knows your plan.

**Sign-In**
- One sign-in repairs every organization stored under that account. Previously an expired session came back one organization at a time, so you signed in, switched organizations in Settings, and pasted the same credentials again (issue #41).
- Fixed a bug where cancelling a sign-in could leave a different account you were already using unable to refresh, showing as expired until you switched accounts or restarted.
- Pasting only a session key no longer reports success and then fails on the next check.
- The manual paste box stays available when you have reached the account limit, which is when Google and passkey accounts need it most.
- Accounts now show your email address instead of "Account 1".

**Accounts**
- You can now store up to 10 accounts, up from 5. Each organization counts as one, and only the active one is polled, so the extra entries cost nothing.

**Popover**
- The update notice moved to the top of the popover, where it is easier to see, and the last-updated line no longer disappears when an update is waiting.
- Removed the Claude Design row.

**Diagnostics**
- Diagnostics can now record which plan your account is on, so limits can be confirmed on plans we cannot see directly. It records no email address, organization name, or account identifier.

**Documentation**
- The README explains what the Models card shows: your weekly quota per model, how much is left rather than how much is used, and why the models listed depend on your plan (issue #42).

### v1.60

**Concentric Usage Arcs**
- Each Session and Weekly dial is now a two-ring gauge: an outer ring for how much usage is left and an inner ring for how much of the window's time is left. When the inner ring runs longer than the outer one, you are using the quota faster than the clock (issue #31).
- A short pace label sits under each dial - On Track, Caution, or Danger - colored green, amber, or red by how far usage is running ahead of the time left.

**Sign-In**
- You can now add a second organization from the same account through manual sign-in. Reusing the saved account cookie no longer stops at the first organization it finds (issue #32).

### v1.50

**Sign-In Reliability & Opt-In Diagnostics**
- Getting signed in is more reliable for accounts the embedded window could not finish on its own. A clear "use an email code" prompt steers you to the path that works in-app, the "Finishing sign-in" screen now recovers with "Try again" or "Sign in manually" instead of leaving a blank window, and a manual cookie-paste fallback covers Google-federated and passkey-only accounts (issues #7, #17, #25).
- New opt-in Diagnostics section in Settings: turn on logging, reproduce a sign-in problem, then export a redacted log archive to attach to a GitHub issue. No passwords, tokens, or emails are ever saved - the export ships only controlled, redacted logs, and the producer stays completely off until you opt in.
- Hardened the redaction and export internals so a future logging change cannot leak a secret: airtight handling of values nested under credential keys, per-launch log files with retention, and an end-to-end no-secrets gate in the test suite. A follow-up adversarial fuzz pass closed every remaining redaction edge case (unusually shaped or padded credential keys, delimiter remnants, decomposed-Unicode emails, and non-Bearer auth schemes), and the diagnostic export now writes over an existing file atomically so a failed save can never destroy it.
- Sign-in recovery is cleaner: an org-discovery failure now shows a single recoverable error card with "Try again" / "Sign in manually" instead of a redundant alert sheet that blocked those buttons, cancelling the organization picker no longer silently retries on the next cookie poll, and the no-organizations message now notes that a Pro or Max plan may be required.
- Continuing with Google now works in non-US regions. The sign-in window was blocking Google's country-specific account hosts (e.g. `accounts.google.com.tr`) that the OAuth flow redirects through after login, leaving a blank screen. Those localized Google hosts are now allowed, matched exactly per the OAuth-domain hardening rule (issues #17, #25; fix contributed by @MidnightCoke in #24).
- The Session and Weekly reset countdowns no longer render blank for accounts whose usage API returns `resets_at` as a UNIX epoch or a fractional-second timestamp. The value is now parsed tolerantly, and a plan with no reset window shows "Reset times unavailable" instead of empty placeholders (issue #23).

**Usage Panel Overhaul**
- Per-model usage now comes straight from the usage API and is labeled with the model name the API reports (for example "Sonnet"). A model with no data for your account hides its bar instead of showing a frozen, full one, so the Opus bar that used to read 100% on accounts without Opus data is gone.
- The Session and Weekly gauges now carry evenly-spaced tick marks, so you can read roughly how much of each window is left at a glance.
- The credits section was rebuilt around the usage API's current shape. It shows whether spend-based usage is enabled, paused, or just a balance, reads the currency from each value (an Australian account now sees A$ instead of $), and shows the true percentage when you are over your limit (for example 103%) instead of capping the label at 100%. The rolling balance guess from v1.48 is gone.
- Usage bars turn orange below 45% remaining and red below 20%, a little earlier than before, so a low window stands out sooner.
- The "Claude Design" row now reads "Shares standard usage limits" instead of "Coming soon", since Claude Design draws from the same shared usage pool rather than a separate meter.

**Popover & Menu-Bar Polish**
- The Session and Weekly cards now show a time-remaining bar beneath each gauge, colored by your pace - green when you are on or under pace, red when you are burning through the window faster than the clock. A small clock icon and a percent label mark the bar as time, so the reading does not depend on color alone.
- The Models card now leads with an All Models bar (your combined weekly usage) above the per-model bars, so the total is the first thing you see.
- Usage Credits and Prepaid Balance now share a single line. The balance is pinned to the right and never truncates, while the status text flexes to fit.
- A new opt-in setting puts a compact session countdown (for example 4h+, then 32m) as a small tag left of the menu-bar icon, drawn in the same visual language as the battery digits. It refreshes about once a minute and rides the issue #11 CPU-fix path, so it does not spin the CPU.
- 383 automated tests (up from 173).

### v1.48

**Unified Usage Bars, USD Currency Fix, Claude Design Preview**
- Extra Usage and Prepaid rows now render as battery-direction bars: green when remaining is high, transitioning to red as it depletes. Right-side text reads "$X remaining of $Y" so the meaningful number is the one in front of you.
- Prepaid gets a real denominator: each successful poll records the observed balance into a per-account 100-day rolling high-water-mark, so the bar fills against your maximum-observed balance instead of a guess.
- Added a "Claude Design" placeholder row between Prepaid and the Resets card. It currently shows "Coming soon" and an empty track; the row will display Claude Design usage once Anthropic exposes the data via the claude.ai usage API. Until then it is a deliberate stub.
- Fixed currency display for users on non-USD locales (thanks to @AllDmeat for issue and patch). Anthropic charges in USD; the popover now pins the currency code to USD so ru_RU and similar users see "$" instead of their local currency code. Number separators stay locale-aware.
- 173 automated tests (up from 155).

### v1.47

**Sign-In Hardening, Bug Fixes & Prepaid Balance**
- Fixed "Can't get signed in" (issue #7): Google OAuth popups now work correctly, full cookie header capture for Cloudflare compatibility, debug network logging for diagnosis
- Fixed invisible menu bar icon after upgrade (issue #10): polling now restarts after re-authentication to the same org, icon shows "!" on auth failure, auto-login on first launch
- Fixed 99.5% CPU usage with external monitors (issue #11): appearance KVO guard uses bestMatch to collapse sub-variants, IconSignature dedup prevents redundant renders, diagnostic counters for remote debugging
- Fixed update checker false positive when comparing "1.45" vs "1.45.0"
- Added prepaid credit balance display in the popover
- Hardened cookie capture with dashboard URL detection for SPA navigation
- 155 automated tests (up from 92)

### v1.45

**Multi-Org Support & Login Fixes**
- Added organization picker for users with multiple plans (e.g., Team + Free) on the same email
- Fixed 100%/100% false usage display when the wrong org was auto-selected
- Fixed Google OAuth "error logging you in" by replacing the User-Agent append with a full override
- Fixed immediate "Session expired" after email/code login by removing unreliable cookie expiration trust
- Re-authentication now auto-selects the previously used org when it's still available
- Added 92 automated tests covering all services and models

### v1.44

**Sign-In Timeout Fix**
- Fixed login window closing on its own while checking email for the verification code
- Login timeout now resets on each page navigation instead of counting from when the window first opens
- Extended idle timeout from 5 minutes to 10 minutes

### v1.42

**Sign-In Reliability**
- Fixed login window closing before account was actually saved, causing "Session expired" after sign-in
- All sign-in errors now show clear messages instead of failing silently
- Added "Signing in..." spinner so you know the app is working
- Fixed a bug that could permanently lock out sign-in until app restart

### v1.41

**New Icon Styles**
- Claude Battery has new, even more minimalists styles
- Still maintains the battery concept (100% to zero)
- Also added Homebrew install option!

### v1.4

**Update Notifications**
- Claude Battery now checks for new versions once per day via the GitHub Releases API
- When an update is available, the popover footer shows a "v1.x available -- Download" link
- Clicking the link opens the GitHub release page in your browser
- Non-intrusive -- only visible in the popover footer, disappears after updating

### v1.3

**Extra Usage Spend Tracking**
- New horizontal spend bar in the popover shows your extra usage spend against your monthly limit
- Automatically appears when Extra Usage is enabled on your claude.ai account, hidden otherwise
- Displays amounts in your local currency (e.g., A$ for AUD, $ for USD)
- Colour-coded progress: cyan when low, orange approaching limit, red near limit

### v1.2

**Security & Stability Hardening**
- Fixed Keychain password prompt loop caused by URLSession credential storage -- switched to ephemeral sessions
- Hardened auth flow: fixed race conditions in cookie capture, secured domain validation, added session expiration tracking
- Code-signed DMG for smoother installation

### v1.1.1

**Bug Fixes**
- Fixed indefinite "Fetching usage..." spinner caused by silent failure paths in the polling state machine

### v1.1

**Multi-Account Sign-In**
- Sign into up to 5 separate Claude.ai accounts
- Switch between accounts instantly from the popover
- Click the pencil icon on any account to set a custom nickname

### v1.0

**Initial Release**
- Dual battery icons in the menu bar (Session and Weekly)
- Popover with arc gauges, model breakdown, and reset timers
- Low usage notifications with configurable threshold
- Launch at login option
