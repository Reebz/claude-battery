
# <img src="https://iili.io/qdnWVN1.png" width="80" height="72"> Claude Battery

Your Claude usage at a glance. A macOS menu bar widget that shows your Claude session and weekly limits... as a battery.

[Download the app](https://github.com/Reebz/claude-battery/releases/latest) or `brew install reebz/claude-battery/claude-battery`

<div class="styles-grid">
        <div class="style-item">
          <div class="style-preview">
            <img src="https://github.com/user-attachments/assets/2a9b06c6-b724-4ee1-83c7-12f5253cae39" alt="Dual Horizontal icon style showing two side-by-side battery icons with percentages">
      </div>

## Why a battery?

A battery is something everyone already understands. Full means you're good. Half means pace yourself. No documentation required.

Tokens just don't *feel* like anything to me.

Once Opus 4.6 landed, I was quickly aware I needed to keep an eye on usage. I have watched (probably) millions of them tick over in Claude Cowork or Claude Code, but unless you've memorized your plan's limits, the numbers are noise (and then change your plan and the goalposts move again). More and more of my colleagues who are marketers, designers, writers or creatives use Claude daily. They just don't think in tokens or try to optimize for chasing the bleeding edge of token min/maxing, but they did find themselves constantly having to go into Claude > Settings > Usage and double check they weren't setting their quota on fire -- that's why I built this. That said, if you're an engineer who wants usage monitoring that stays out of the way... you're exactly who this is for too.

There are other good usage widgets out there... great ones in fact. Claude Battery takes a different approach: **what can we remove** instead of what can we add - or ["Simplify, and add lightness"](https://www.classicdriver.com/en/article/genius-colin-chapman-simplify-then-add-lightness%E2%80%9D) in the words of Chapman. The result is something lightweight enough to forget it's running, and clear enough to understand at a glance.

And lastly, ["Invert, always invert".](https://www.stripe.press/poor-charlies-almanack/talk-four?progress=14.36%#:~:text=The%20third%20helpful,an%20irrational%20number.)


# Installation

Needs macOS 13.5 or later.

### Download

[Download here](https://github.com/Reebz/claude-battery/releases/latest), or manually find the latest `.dmg` file from the downloads folder, open it, and drag Claude Battery to your Applications folder.

### Homebrew

```bash
brew install reebz/claude-battery/claude-battery
```

## How To Use

1. Launch Claude Battery from Applications
   > Apple may give a warning about opening a downloaded app. To launch, right-click and open.
2. Left-click the battery icon in the menu bar to sign in
3. Choose "Continue with email", or SSO if your company uses single sign-on. Claude emails you a link or a code. If the link shows a code in your browser, enter it in the app's sign-in window under "Enter verification code".
   > Can't finish in the sign-in window? Use [manual sign-in](#manual-sign-in).
4. That's it -- usage updates automatically in the background. Left-click the battery icon for more details.

Right-click the menu bar icon for Settings, Notification customization, and to Quit.

### Manual sign-in

If you get stuck on the sign-in window, you can copy your claude.ai cookie header from your browser instead. This works for every account, including Google, passkey and single sign-on (SSO).

1. In Safari or Chrome, sign in to claude.ai the way you normally do.
2. Open Developer Tools (Option-Cmd-I) and select the Network tab.
   > In Safari, first turn on "Show features for web developers" under Settings > Advanced.
3. Refresh the page, then click any request to claude.ai.
4. Under Request Headers, copy the entire value of the "Cookie" header.
5. Right-click the battery icon, open Settings, and find Manual sign-in. Paste the value into the "Paste cookie header" field and click "Validate & Add". Paste it only here, never into a web page.
6. If you belong to more than one organization, choose one and click "Use this organization".


# Features

- Minimalist and fast -- with a little left-click if you need more
- Launch at login option & checks for updates automatically
- Simple, browser-based sign-in (no weird Keychain prompts)
- Privacy-first -- no analytics, no tracking, no data collection

**Menu Bar**
- Two battery icons with fill level and percentage -- Session (5-hour) and Weekly (7-day)
- Plans with no 5-hour limit show the Weekly battery alone
- Battery icon turns red below 20% so you won't get caught off guard
- 5 selectable icon styles: Dual Horizontal (default), Minimal, Dual Arc Gauge, Text Only, Stacked Bars

**Popover (left-click)**
- Session and Weekly usage arc gauges with colour-coded fill
- Extra Usage spend tracking bar -- see how much you've spent against your monthly limit (only shows when Extra Usage is enabled on your account)
- Models card -- an All Models bar plus one bar for each model that has its own weekly limit, each showing how much of its weekly limit is left
- Reset countdown under each Session and Weekly dial, with a run-out estimate when usage is running ahead of the clock
- Popover text size adjustable in six steps in Settings, from 3 points smaller to 2 points larger
- Account switcher with inline nickname editing (multi-account)

The Models card shows your combined weekly limit and any weekly limit your account reports for a single model. Each bar shows how much of your weekly limit is left for that model, so 97% means 97% left. All Models is your combined weekly total, the same number as the Weekly gauge. Under All Models, the card draws one bar for each model that has its own weekly limit in your account's usage data, so a model without one gets no bar and counts only toward the combined total. The names come from your account's usage data, so which models you see depends on your plan and can change over time. If your account has no per-model data, the card is hidden rather than showing empty or full bars.

**Notifications**
- Low usage alert when your weekly quota drops below a configurable threshold
- Notification threshold adjustable from 5% to 50% in Settings (right-click)

**Multi-Account**
- Sign into up to 10 separate Claude.ai accounts (work, personal, side projects)
- Switch between accounts instantly from the popover
- Custom nicknames per account

<img src="https://claudebattery.com/images/popover-screenshot.png" alt="Claude Battery popover. The Session and Weekly dials show how much usage and time is left, each with a pace label, a reset countdown, and a run-out estimate under it. Below them are the Credits card with the Extra Usage status and balance, the Models card with an All Models bar plus a bar for each model that has its own weekly limit, and the account switcher." />
<br>
<div class="styles-grid">
        <div class="style-item">
          <div class="style-preview">
            <img src="https://claudebattery.com/images/style-dual-horizontal.png" alt="Dual Horizontal icon style showing two side-by-side battery icons with percentages">
          </div>
          <div class="style-name">Dual Horizontal (default)</div>
        </div>
        <div class="style-item">
          <div class="style-preview">
            <img src="https://claudebattery.com/images/style-minimal.png" alt="Minimal icon style showing a single compact battery">
          </div>
          <div class="style-name">Minimal</div>
        </div>
        <div class="style-item">
          <div class="style-preview">
            <img src="https://claudebattery.com/images/style-dual-arc-gauge.png" alt="Dual Arc Gauge icon style showing concentric circular arcs">
          </div>
          <div class="style-name">Dual Arc Gauge</div>
        </div>
        <div class="style-item">
          <div class="style-preview">
            <img src="https://claudebattery.com/images/style-text-only.png" alt="Text Only icon style showing percentages as plain text">
          </div>
          <div class="style-name">Text Only</div>
        </div>
        <div class="style-item">
          <div class="style-preview">
            <img src="https://claudebattery.com/images/style-stacked-bars.png" alt="Stacked Bars icon style showing two horizontal progress bars">
          </div>
          <div class="style-name">Stacked Bars</div>
        </div>
      </div>

## Credits

- More icon choices: thank you to [@AymericFerreira](https://github.com/AymericFerreira) for the PR.
- Homebrew cask: thank you to [@geekuality](https://github.com/geekuality) for the distribution idea.
- Extra usage spend in local currency: thank you to [@theleoborges](https://github.com/theleoborges) for the feature idea.
- Multi-account support: thank you to [@joeymnguyen](https://github.com/joeymnguyen) for the feature idea.
- Popover UI: After deciding on the design direction, I found [Watts](https://apps.apple.com/us/app/watts/id422559334?mt=12) that served as inspiration


## Support

If you find Claude Battery useful, consider [buying me a coffee](https://buymeacoffee.com/reebz).<br>
<a href="https://www.buymeacoffee.com/reebz" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me A Coffee" style="height: 60px !important;width: 217px !important;" ></a>


## Privacy Policy

The developer does not collect or receive any personal data. The app keeps the user's email address, organization name and claude.ai session on the user's Mac, and sends the session only to claude.ai.

The app:
- Does not include analytics
- Does not include tracking
- Does not share data with third parties
- Does not store user data on external servers

Claude Battery only retrieves usage information associated with the user's Claude account. That information goes only between the user's device and claude.ai.

The app connects to other services for two things:
- It asks GitHub for the latest version of the app when it starts, when the Mac wakes, and once a day. The request contains nothing from the user's Claude account.
- The sign-in window loads Claude's sign-in page, the human-verification services that page uses (hCaptcha and Cloudflare), and the sign-in provider the user chooses, such as Google or a company's single sign-on.

No data is retained by the developer.


## License

[MIT](LICENSE)
