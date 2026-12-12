# ExitLock

**English** | [中文](README.md)

[![Release](https://img.shields.io/github/v/release/liuyun-c/ExitLock)](https://github.com/liuyun-c/ExitLock/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6)

**Locks your PC's overseas traffic to one fixed, clean exit IP. The moment the proxy fails, the whole machine goes offline and no program falls back to your real IP, and every protection can be tested to show it holds.**

ExitLock is a leak-protection tool for Windows that works with the [Mihomo](https://github.com/MetaCubeX/mihomo) core: its own built-in core, or the one run by [Clash Verge Rev](https://github.com/clash-verge-rev/clash-verge-rev), Mihomo Party, FlClash or Clash Nyanpasu. Domestic sites connect directly, and all overseas traffic leaves through the exit you choose (a residential IP, for example). Setup is done entirely in the GUI; there are no config files to edit and no commands to type.

<p align="center">
  <img src="docs/images/ui-main.en.png" alt="ExitLock main window" width="760">
</p>

> ExitLock was called ClashGuard up to 0.12.1. It provides no nodes, subscriptions or residential proxies, and it is not an official Clash Verge project. The UI is in English or Chinese: it follows the Windows display language, and Settings → Language changes it.

---

## Contents

- [How it differs from a regular proxy client](#how-it-differs-from-a-regular-proxy-client)
- [Who it is for, and who it is not for](#who-it-is-for-and-who-it-is-not-for)
- [Quick start](#quick-start)
- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Connection modes](#connection-modes)
- [Proxy core](#proxy-core)
- [Installation](#installation)
- [Daily use](#daily-use)
- [Checks and privacy](#checks-and-privacy)
- [Acceptance tests](#acceptance-tests)
- [Emergency and rollback](#emergency-and-rollback)
- [What deployment changes](#what-deployment-changes)
- [Upgrading from ClashGuard](#upgrading-from-clashguard)
- [Building from source](#building-from-source)
- [Documentation](#documentation)
- [Known limitations](#known-limitations)
- [FAQ and feedback](#faq-and-feedback)
- [Disclaimer](#disclaimer)

## How it differs from a regular proxy client

A regular proxy client aims to get you connected. ExitLock aims to never leak, keep one fixed exit, and prove it. With TUN mode on, a regular client still lets the real IP out in the cases below; ExitLock closes each of them:

| Case | A common proxy client (default settings) | ExitLock |
|---|---|---|
| The node, the core or the TUN adapter fails | Windows falls back to the physical adapter and programs use the real IP | The whole PC goes offline until the proxy is back |
| After boot, before the proxy starts | The real IP is used meanwhile | The filters are in place from boot; there is no gap |
| A program binds to the physical adapter, or has a firewall Allow rule | It can get around the TUN | Blocked in the highest-weight sublayer of the Windows Filtering Platform (WFP), which firewall rules cannot override |
| DNS (including a browser's own secure DNS) | Depends on the setup; a browser's DoH often goes around | fake-ip and domain sniffing, the browsers' own secure DNS turned off, DNS outside the TUN blocked, tested every 30 minutes |
| WebRTC, QUIC and other UDP | UDP the proxy cannot carry often goes direct | Overseas UDP refused, browser policies send UDP only through the proxy, tested with STUN every 5 minutes |
| IPv6 | May go out directly | Turned off and blocked |
| The exit IP changes | You do not know | A notification; Claude, ChatGPT and Gemini can be paused until you confirm the new IP |
| Proof that nothing leaks | None | Built-in acceptance tests (9 regular, 3 disruptive) and a 30-day protection record |

## Who it is for, and who it is not for

**For:**

- People who need one fixed, clean overseas exit (a residential IP, say) for IP-sensitive services such as Claude, ChatGPT or Gemini, and do not want the real IP or a datacenter IP mixed in.
- People who care about the moment the proxy drops: better offline than leaking.
- People who want evidence: every protection has a test to run, and each day's protection, outages and leaks are on record.

**Not for:**

- Overseas UDP: overseas games, voice and video calls (a residential SOCKS5 carries TCP only, so overseas UDP is refused; domestic UDP is unaffected).
- macOS, Linux or phones: Windows 10 22H2 and later and Windows 11 only.
- PCs that must never go offline: when the proxy has a problem, ExitLock takes the whole PC offline (single programs can be set to go direct, and protection can be paused).
- PCs without administrator rights (such as company-managed PCs).
- Anyone who just wants a faster or simpler proxy client: a regular client suits that better.

## Quick start

1. Download `ExitLock-v*.zip` from [Releases](https://github.com/liuyun-c/ExitLock/releases/latest) and extract it to a fixed place such as `D:\ExitLock` (a folder whose name starts with ExitLock, not on the Desktop).
2. Double-click `ExitLock.exe` and follow the setup wizard: choose the proxy core and the connection mode, paste your nodes, turn protection on. About 10 minutes.
3. Once it is done, a green shield in the tray means protected. If you cannot get online, see [Emergency and rollback](#emergency-and-rollback) first; "ExitLock 恢复网络" (restore network) on the Desktop turns protection off at any time.

The full steps are under [Installation](#installation).

## Features

**Kill switch**

- Built on the Windows Filtering Platform (WFP). The filters live in ExitLock's own sublayer at the highest weight and are evaluated before Windows Firewall: no firewall Allow rule from another program can get around them, and turning Windows Firewall off does not affect them.
- Only the virtual adapter (TUN), the proxy core, loopback, the local network and DHCP are permitted; every other outbound connection is blocked, including DNS queries outside the TUN.
- The filters are persistent and have boot-time copies: they are enforced from the first moment of startup, with no window after boot.
- Two scheduled tasks running as SYSTEM verify the filters every minute and restore any that are missing.
- Programs that must connect directly, such as ToDesk or Steam, can be set as "direct programs": they are permitted by path and connect around the proxy with the real IP, while everything else stays protected.
- Turning it on or off is atomic, and no Windows Firewall setting is changed.
- Protection can be paused for 5 minutes to 2 hours. The SYSTEM tasks turn it back on when the time is up, even if the tray app has quit or the PC has restarted; Resume now ends the pause early.
- Blocked connections: every minute the watchdog sums up the connections the kill switch stopped (program, count, address), and the Records page lists the last 30 days per program, which shows the programs that try to go around the proxy.

**Leak protection**

- DNS: the system resolver is taken over by Clash (fake-ip) and names are resolved on the exit's side of the proxy; the nodes' own names are resolved over encrypted DNS (DoH) too; the tray runs an end-to-end DNS leak test every 30 minutes.
- Domain sniffing: for connections that get around fake-ip (a browser's own secure DNS, programs with hard-coded addresses) the core reads the name from the TLS / HTTP / QUIC handshake and matches the rules with it, so the Claude, ChatGPT and Gemini rules and exit guard, saving and domestic direct apply to them as well; deployment also turns off the own secure DNS of Chrome, Edge and Firefox. An older profile gets the sniffer settings when it is saved once in Nodes.
- WebRTC / QUIC: overseas UDP is refused (browsers fall back to TCP); Chrome and Edge get a policy to send UDP only through the proxy, and QUIC off (`QuicAllowed=0`: otherwise they try QUIC first and use TCP only after it fails, so pages open noticeably slower), and Firefox is set to use relay servers only; the tray tests this against STUN servers every 5 minutes. The overview shows the browsers' settings (one line when all are in place, with each browser's own line in that row's tooltip), and offers "Fix browser settings" when one is missing, which redoes only that step (Windows asks for administrator approval; protection stays on).
- IPv6: IPv6 is off in Clash, and the kill switch blocks outbound IPv6 as well.
- Location: a site given the location permission can read the real position Windows finds from the Wi-Fi nearby, which the proxy does not hide; the overview checks Windows location services and the location settings of Chrome, Edge and Firefox, and offers "Turn off location" when any is on.

**Exit monitoring**

- Shows the IP that overseas sites, Claude, ChatGPT and domestic sites each see, and the nodes a Gemini connection passes, with a route map of "this PC → TUN → proxy exit → overseas sites".
- Collects the IPSuper safety score, the IPPure purity score and ip.net.coffee's Claude trust score, and tells residential from data-center and native from announced IPs.
- Alerts when the overseas exit IP changes; the Records page keeps the last 30 days and shows, one day at a time, when the machine was protected, offline or leaking, and what happened that day.
- Exit quality: while protection is on, an overseas site is opened through the jump and the residential once a minute; the Records page shows each day's median latency and failed checks over the last 30 days.
- The Connections page lists the Clash core's open connections per program, with the rule each matched and the nodes it passes, and flags a Claude, ChatGPT or Gemini connection that does not pass the residential exit. Check an address opens one connection to an address through the proxy port and shows where it really goes.
- Pause the AI services when the exit IP changes: when the overseas exit shows an IP not confirmed before (the residential provider changed it, or you switched residentials), only the connections of Claude, ChatGPT and Gemini are refused and other sites carry on; check the IP's type and scores, then click Use this IP on the overview. A confirmed IP is not paused again. Settings can switch this off, or leave out any one service. For Gemini only its own addresses wait; Google search, the account sign-in and other Google services carry on.
- Time zone: pages can read Windows' time zone through the browser. Taipei time is the same clock as Beijing (UTC+8) but reads as Asia/Taipei, so it counts as fine; with Beijing time (Asia/Shanghai) the overview offers Use Taipei time, and the clock stays the same. A zone matching the exit's place counts as fine too.
- Residential traffic: while ExitLock runs it counts the traffic through the residential exits (an estimate); Records shows each day's use.

**Node management**

- Add jump nodes by pasting share links (Hysteria2, VLESS + REALITY, Trojan, Shadowsocks, VMess, TUIC v5, AnyTLS); change the residential exit by pasting `host:port:user:password`.
- Subscription import: paste a subscription address (`https://`) where jumps are added; ExitLock downloads it once (a Clash profile or a Base64 list of share links) and you tick the nodes to add. ExitLock remembers the address and the nodes picked: once a day the tray downloads the subscription through the proxy (Settings can switch this off) and tells you when a picked jump changed there (a new password or port, say) or was removed; Nodes checks it as well when it opens, lists the changes, and writes them only on Save and apply (after the core checked them). Nodes not ticked are never added by themselves; importing the same address again does not add nodes already on the list. The subscription addresses themselves go through the jump only, not the residential (rules ExitLock keeps in the profile, updated on save): downloading them uses no residential traffic and still works while the residential is down.
- Several residential exits, latency tests for jumps and residentials, and switching between the three connection modes. Every change is validated with the Mihomo core before it is saved, without turning the kill switch off.
- Automatic jump switching: with two or more jumps, the next one takes over when the jump in use fails; the residential exit, and so the IP sites see, stays the same (not available in the direct mode).
- Save traffic (chained only): video and download sites (YouTube, Netflix, Steam and GitHub downloads and the like) go through the jump only, not the residential; they see the jump's IP, and the AI services and other sites are not affected.
- A node link copied while Nodes is open goes into the matching box by itself; click Add to take it.

**Acceptance and maintenance**

- Automated acceptance tests in two groups: the regular tests 1-9 never go offline and usually take under a minute; the disruptive tests 1-3 deliberately cause failures to prove that a dead exit or a stopped service does not leak.
- Weekly acceptance: once the last run is more than 7 days old, the regular tests run in the background while protection is fine; you hear about it only when a test fails.
- Move to another PC: Settings exports the nodes, residentials and direct programs to one file encrypted with a password; the setup wizard on the new PC imports it at the Nodes step.
- After Clash Verge updates itself, the tray waits for it to settle, runs the regular tests 1-9 in the background and reports the result (an update sometimes turns TUN or service mode off). Settings can switch this off.
- One-click off/on, restore to the pre-deployment state, a desktop "restore network" shortcut, a redacted diagnostics zip, and in-app updates (the publisher's signature is checked first; an unsigned or wrongly signed release is not installed; if copying the new version fails or it quits with an error right after starting, the previous version is put back).
- The UI is in English or Chinese: it follows the Windows display language by default, and Settings → Language switches it.
- Only administrators, SYSTEM and the current user may change the program folder: ExitLock runs the scripts in it with admin rights, so another account that could change them could gain those rights. Deploying and turning protection on tighten it; Settings can do it as well.

## How it works

```
Browser / terminal / any program
        │  all traffic enters the virtual adapter Meta (TUN)
        ▼
   Mihomo rules ──domestic──► direct (your local broadband IP)
        │
        └──overseas──► jump node ──► residential SOCKS5 ──► website
                                             (sites see the residential IP)

   WFP kill switch: only the TUN, the proxy core, loopback, LAN and DHCP are permitted
   → when the proxy or the TUN fails, programs go offline instead of using the real IP
```

A TUN on its own only points the default route at the virtual adapter; it does nothing when traffic cannot get out. ExitLock deals with each kind of leak:

| Leak | What happens | How ExitLock handles it |
|---|---|---|
| Proxy or TUN fails | Windows falls back to the physical adapter's default route and programs use the real IP | The kill switch blocks all outbound traffic outside the TUN |
| Firewall Allow rules | Allow rules shipped by remote-desktop tools, Store apps and others win over "default block" | The filters sit in a separate highest-weight sublayer, evaluated before Windows Firewall |
| DNS | Queries go straight to the ISP's DNS and reveal the sites you visit | The TUN takes over DNS (fake-ip); ports 53 and 853 outside the TUN are blocked; periodic end-to-end tests |
| WebRTC, QUIC (UDP) | A residential SOCKS5 is TCP only, and Mihomo sends UDP it cannot proxy out directly | The profile refuses overseas UDP; Chrome's and Edge's policies allow only proxied UDP, Firefox uses relays only; periodic STUN tests |
| IPv6 | The TUN carries IPv4 only | IPv6 is off in Clash, and the kill switch blocks IPv6 too |

The full design is in [`docs/architecture.md`](docs/architecture.md) (Chinese).

## Requirements

| Item | Requirement |
|---|---|
| Operating system | Windows 11, or Windows 10 22H2 or later (the required .NET Framework 4.8 and WebView2 runtime ship with Windows) |
| Rights | An administrator account: deploying and turning the kill switch on or off ask for confirmation (UAC) |
| Proxy core | One of (see [Proxy core](#proxy-core)): Clash Verge Rev 2.x in service mode (the deploy wizard can install it with winget); ExitLock's built-in core; a client that runs the Mihomo core, such as Mihomo Party, FlClash or Clash Nyanpasu |
| Nodes | A jump node share link and/or a residential SOCKS5 (`host:port:user:password`, TCP only), depending on the connection mode |

Quit v2rayN and other proxy clients you do not use before deploying: their virtual adapters and system proxy settings conflict with the chosen core.

## Connection modes

| Mode | Path | Needs | IP that sites see |
|---|---|---|---|
| Chained (recommended) | PC → jump node → residential SOCKS5 → site | A jump node and a residential SOCKS5 | Residential IP |
| Direct | PC → jump node → site | A jump node | The jump's IP (usually a data-center IP) |
| Residential only | PC → residential SOCKS5 → site | A residential SOCKS5 that accepts connections from your network | Residential IP |

The kill switch, DNS and routing rules are identical in all three modes; only the way out for overseas traffic differs. Residential only is the simplest, but SOCKS5 itself is unencrypted: the credentials and the domains you visit cross the local network in clear text, the residential provider sees your real IP, and cross-border connections are more easily disrupted. If unsure, choose chained. Without a residential proxy yet, deploy in direct mode first and add a residential later in Nodes, which turns it into chained mode with no redeployment.

<p align="center">
  <img src="docs/images/ui-nodes.en.png" alt="Node manager" width="440">
</p>

## Proxy core

Chosen in the first step of the deploy wizard: the built-in core by default, Clash Verge on a PC already deployed with it. Switch later in Settings → Proxy core. Switching between Clash Verge and the built-in core keeps the current nodes; coming from another client, enter the nodes again, or paste its subscription address in Nodes once deployed. Moving to the built-in core or another client, the wizard quits Clash Verge (its background core included), turns off its start at login and sets its service to start on demand (at boot the service starts Clash Verge's core by itself, which takes the TUN address and the proxy port); moving back restores both.

| Core | Notes |
|---|---|
| Built-in core (default) | No other proxy software needed. The release includes the [Mihomo](https://github.com/MetaCubeX/mihomo) core (`core\exitlock-mihomo.exe`, and the arm64 build in `core\arm64\` for Windows on ARM; GPL-3.0); deployment installs it in `C:\Program Files\ExitLock\core`, the scheduled task ExitLockCore runs it as SYSTEM at startup, its virtual adapter is named ExitLock and its configuration is in `C:\ProgramData\ExitLock\core`. Nodes are managed on the Nodes page. The core's configuration also gets `tcp-concurrent: true` (it connects to all the addresses a name resolves to at once and uses the first that answers) and `mtu: 1500` for the virtual adapter (as in Clash Verge; Mihomo's default is 9000), unless the profile sets them itself. Settings → Proxy core restarts the core and checks for core updates: a new version is downloaded from the MetaCubeX/mihomo releases on GitHub and replaces the old one only after its SHA-256 matches and it accepts the configuration; otherwise the old core stays. |
| Clash Verge Rev | ExitLock writes the routing profile into Clash Verge, whose service runs the core. Every feature works, including the disruptive tests and the check after a Clash Verge update. |
| Another client | Mihomo Party, FlClash, Clash Nyanpasu and other clients that run the Mihomo core. Open the client and turn on its TUN (virtual adapter) mode before deploying; the wizard finds its core and the kill switch lets only that core through. Nodes and rules stay in the client, ExitLock does not change its configuration, and the wizard skips the Connection and Nodes steps. The disruptive tests need Clash Verge Rev. |

## Installation

1. Download `ExitLock-v*.zip` from [Releases](https://github.com/liuyun-c/ExitLock/releases/latest) and extract it to a fixed location such as `D:\ExitLock`: a folder of its own, with a name that starts with ExitLock. Do not run it from the Desktop: some security software restricts programs there and the scripts they start. Deployment tightens this folder's permissions so that only administrators, SYSTEM and you can change it.
2. Double-click `ExitLock.exe`. The exe is not code-signed; if SmartScreen warns, choose "More info → Run anyway".
3. On first run the deploy wizard opens. Follow its pages; the whole process takes about 10 minutes:

   | Step | What it does |
   |---|---|
   | Welcome | Picks the proxy core, checks the system, admin rights and other proxy clients |
   | Connection mode | Chained, direct or residential only |
   | Nodes | Paste the jump share links and the residential SOCKS5 |
   | Write profile | Generates the routing profile, validates it with the Mihomo core and installs it in Clash Verge; "Install the core" with the built-in core, "Find the core" with another client |
   | Service and TUN | Install the service and turn on TUN mode in Clash Verge; the wizard detects when everything is ready |
   | Turn on protection | Backs up the current settings, sets the browsers' WebRTC handling, installs the kill switch and the self-healing tasks, runs the regular acceptance tests 1-9 |
   | Done | Optionally runs the disruptive tests 1-3 |

   If the wizard is closed midway, it continues from the same step next time.

<p align="center">
  <img src="docs/images/ui-wizard.en.png" alt="Deploy wizard" width="440">
</p>

To deploy by hand without the tray app, see [`docs/INSTALL.en.md`](docs/INSTALL.en.md).

## Daily use

ExitLock stays in the system tray; the color of the shield shows the state:

| Icon | Meaning |
|---|---|
| Green √ | Protected, overseas exit working |
| Amber ! | Needs attention: a node or the residential is down, the TUN is not connected, and so on. The machine is offline and **nothing leaks** |
| Amber — | Kill switch is off |
| Red ! | Leak detected (overseas sites, an AI service, UDP or DNS), or the kill switch is not in place |
| Gray — | Not deployed yet |

Click the icon to open the main window; the side bar switches pages:

| Page | Contents |
|---|---|
| Overview | State and what to do, route map, the three scores, what each site sees, the kill switch card (switch, Pause…, TUN, Clash Verge service, self-healing tasks) with its leak guards: DNS, WebRTC (with each browser's settings; "Fix browser settings" when one is missing), time zone ("Use Taipei time" on Beijing time or a zone that does not match the exit), location ("Turn off location" when it is on); direct programs |
| Acceptance | Run the regular tests 1-9 or the disruptive tests 1-3; the latest result of each test, and the full log |
| Records | The protection record of the last 30 days, the events of the day picked, the connections the kill switch stopped, exit quality, residential traffic, and the raw logs |
| IP checks | The IPSuper, IPPure and ip.net.coffee check pages inside the app |
| Nodes | Add or remove jumps, automatic jump switching, change the residential exit, save traffic, latency tests, connection mode |
| Connections | Each program's open connections, the rule each matched and the nodes it passes, and where an address goes |
| Clash Verge | Opens Clash Verge's own window; with another client it shows that client's name, with the built-in core it is not shown |
| Help | Step-by-step help when offline, and the diagnostics zip |
| Settings | Autostart, IP change alerts, update checks, acceptance after Clash Verge updates, weekly acceptance, language, the restore-network shortcut, pausing the AI services when the exit IP changes (Claude, ChatGPT and Gemini each on or off), proxy core (switch the core; restart and update the built-in core), deploy wizard, moving to another PC, program folder permissions, restore to pre-deployment state, about |

<p align="center">
  <img src="docs/images/ui-accept.en.png" alt="Acceptance" width="760">
</p>

**Direct programs**: the kill switch blocks every connection around the proxy, so programs that need to connect directly, such as ToDesk or Steam, may stop working. In the Direct programs card of the overview, click Add program… and pick the program's `.exe` to permit it on its own: it then connects around the proxy with the real IP, and every other program stays protected. Programs are matched by path; programs that come with Windows (svchost.exe, powershell.exe and the like) connect for many others and cannot be added. Adding and removing ask for UAC, and the list survives turning protection off and on, restarts and self-healing.

**Records**: the last 30 days, one cell per day; click a day for its timeline from 00:00 to 24:00, the running time and the number of cut-offs, IP leaks and exit IP changes, and that day's events: cut-offs and recoveries, pauses, exit IP changes, Clash Verge and ExitLock updates, the results of acceptance runs and other tasks (each with its log), the watchdog's repairs, and the connections the kill switch stopped. Below them, the connections stopped over the last 30 days per program, and exit quality (each day's median latency and failed checks). The watchdog writes the blocked connections to `C:\Program Files\ExitLock\blocked.log`, exit quality goes to `%APPDATA%\ExitLock\exit-quality.log`, residential traffic to `%APPDATA%\ExitLock\residential-traffic.txt`, and the other events come from the logs ExitLock keeps anyway.

**Side bar status**: the bottom of the side bar always shows the protection state and the overseas exit, on every page; click it for the overview.

Closing the main window leaves ExitLock running in the tray; right-click the icon and choose Quit ExitLock to quit. The tray app runs with normal rights and asks for UAC only for actions that need it. The kill switch is kept in place by scheduled tasks and stays active even when the tray app is not running.

Protection only lets traffic out through Clash Verge. Once you quit Clash Verge from its tray icon (its window and core are both gone), the watchdog lets traffic through after about 1-2 minutes, and every program goes online directly with your real IP; open Clash Verge again and protection is back within a minute, with no need to turn it off and on. The network is still cut when Clash Verge is open but the proxy drops or the core crashes, while Clash Verge is being installed or updated, and in the first 2 minutes after you sign in to Windows (time for Clash Verge to start). Note that a Claude page or the Claude desktop app left open also connects with your real IP while direct. To keep the network cut while Clash Verge is quit, turn off "Go online directly when Clash Verge is quit" in Settings → Setup (Windows asks for administrator approval). Quitting ExitLock while protection is on asks whether to Turn off and quit or Keep it on and quit. Turn off and quit also quits Clash Verge (the way its tray menu does, so it stops its own core; a core its service still keeps running gets its virtual adapter turned off), and every program then goes online directly. Note that closing only the Clash Verge window leaves its core running under the Clash Verge service, so traffic still goes through the proxy; the overview then shows "Window closed, core running" under the virtual adapter. Turning protection back on from the tray or the overview takes about 10 seconds (a few more when Clash Verge has to be started first); the acceptance tests follow in the background (usually under a minute, no outage), and you are told if any fail. When Clash Verge is not running, the overview says so and offers Open Clash Verge.

The watchdog and emergency scripts are copied to `C:\Program Files\ExitLock\`, and updating ExitLock does not replace them; when the overview finds them older than this version it offers Update the watchdog (administrator approval; protection stays on). The watchdog checks every minute and starts Clash Verge's service again when it has been stopped for more than 90 seconds.

## Checks and privacy

| Check | Source | How often |
|---|---|---|
| Overseas exit | Cloudflare (`1.1.1.1/cdn-cgi/trace`) | Every minute |
| Domestic exit | ipip.net | Every minute |
| Claude and ChatGPT exits | `claude.ai/cdn-cgi/trace`, `chatgpt.com/cdn-cgi/trace` | Every 5 minutes |
| Gemini route | One connection to `gemini.google.com` through the proxy port (the proxy handshake only), reading the rule and nodes the core picked for it | Every 5 minutes |
| WebRTC / QUIC | Domestic and overseas STUN servers | Every 5 minutes; when none answers, again after 1 minute, up to 3 times in a row |
| DNS leaks | The [bash.ws](https://bash.ws) DNS leak test | Every 30 minutes |
| IP type and purity | IPPure, ip-api.com | When the exit IP changes; once a day for the same IP |
| Claude trust score | ip.net.coffee | Same as above |
| IPSuper safety score | The ipsuper.com page | When that page is opened |
| Updates | GitHub API | Once a day; can be turned off in Settings |

- Every check goes out through the proxy, so the services see only the exit IP, the same address every website sees.
- ip.net.coffee's check page reports the IPs it finds (the domestic one included) back to its site; inside ExitLock that request is blocked.
- WebRTC in the embedded pages may connect only through relays (TURN), the same effect as the browser settings made at deployment.
- Exit quality uses the overseas exit check made every minute anyway; no request is added. Residential traffic reads only the local Clash core's list of connections, and the time zone check uses the exit's zone from the ip-api.com lookup made anyway. The Connections page reads only the local Clash core's list of connections; Check an address opens one connection to that address through the proxy (the proxy handshake only, no request is sent).
- Logs, run records and the last-24-hours record stay on this machine. A migration file holds the nodes' and residentials' credentials, encrypted with the password set when exporting it (PBKDF2-SHA256 + AES-256, with an integrity check); ExitLock does not keep that password. The diagnostics zip contains no node configuration; passwords, node addresses and user names are replaced and public IPs keep only their first two octets.

## Acceptance tests

The tests come in two groups. Run them from the Acceptance page of the main window, or run the scripts directly: the regular tests `scripts/acceptance.ps1` (normal rights, never offline) and the disruptive tests `scripts/disruptive.ps1` (admin, briefly offline with automatic recovery). The scripts and logs keep the numbers 1-12; the table maps them.

| In the app | In the logs | What it verifies |
|---|---|---|
| Regular 1 | 1 | Clash Verge in rule mode; TUN and autostart on; IPv6 off; strict-route, stack=mixed, dns-mode=hijack |
| Regular 2 | 2 | The final rule points to the overseas group, which holds only residential SOCKS5 proxies (or the jump group in direct mode), never DIRECT |
| Regular 3 | 3 | Domestic sites connect directly and show the domestic IP |
| Regular 4 | 4 | Several overseas lookup services see the same overseas exit IP, outside mainland China, Hong Kong and Macao |
| Regular 5 | 5 | DNS uses fake-ip, returns no AAAA records, and DoH goes through the overseas exit |
| Regular 6 | 6 | Connecting to 1.1.1.1 directly also leaves through the overseas exit |
| Regular 7 | 7 | The kill switch install log has no failures, and protection is not turned off |
| Regular 8 | 8 | All WFP filters and their boot-time copies are in place (the direct programs' permits included); a connection bound to the physical adapter (bypassing the TUN) is blocked; the self-healing tasks are healthy |
| Regular 9 | 12 | Overseas UDP (WebRTC, QUIC) never leaves with the real IP; the Chrome and Edge WebRTC policies, `QuicAllowed=0` and the Firefox relay setting are in place |
| Disruptive 1 | 9 | With the exit down, overseas sites fail and domestic ones work; no fallback to direct |
| Disruptive 2 | 10 | With the proxy service stopped (TUN gone), ordinary programs cannot connect |
| Disruptive 3 | 11 | After quitting the Clash Verge window, the core and TUN keep running in service mode and traffic still goes through the proxy |

How each test decides is described in [`docs/acceptance.md`](docs/acceptance.md) (Chinese).

## Emergency and rollback

If there is no network while ExitLock is on, the proxy itself is usually the problem and the kill switch is doing its job. Try in order:

1. Open Clash Verge and wait about a minute.
2. Turn off the Protection switch in the main window (or use Pause… to get online for a while).
3. If the tray app will not open, double-click "ExitLock 恢复网络" on the Desktop.
4. If scripts cannot run, run `ExitLock.exe --wfp-remove`.

The complete steps, including every manual command, are in [`docs/emergency.en.md`](docs/emergency.en.md). Take a photo of it after deploying.

Or, in an elevated PowerShell:

```powershell
# Turn the kill switch off (Clash Verge stays in use)
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\off.ps1"

# Restore the pre-deployment state (switches back to v2rayN if that was in use)
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\restore.ps1"
```

## What deployment changes

| Location | Contents |
|---|---|
| `C:\Program Files\ExitLock\` | The scripts for self-healing, turning off and restoring (`watchdog.ps1`, `off.ps1`, `restore.ps1`, `acceptance.ps1`, `wfp.cs`), `backup-path.txt` pointing to the first backup, the direct program list `direct-apps.txt`, and logs |
| Windows Filtering Platform | The ExitLock sublayer with 22 persistent filters, plus 22 boot-time copies; with direct programs set, 4 more permits and their boot-time copies. For the blocked connections, the watchdog turns network event collection (`FWPM_ENGINE_COLLECT_NET_EVENTS`, on by default in Windows) on if it was off, and restoring turns it off again |
| Scheduled tasks | `ExitLock` (every minute) and `ExitLockRepair` (every 5 minutes and at startup), running as SYSTEM; `ExitLockCore` too with the built-in core |
| Clash Verge | Profile `guard` made current; TUN, service mode and autostart on; DNS override and IPv6 off |
| Registry | Chrome policy `WebRtcIPHandling`, Edge policy `WebRtcLocalhostIpHandling`, and `DnsOverHttpsMode=off` and `QuicAllowed=0` (QUIC off) for both; the value of `QuicAllowed` from before is recorded in the backup's `state.json` and put back when restoring the pre-install state, while the WebRTC policies stay; autostart entries for Clash Verge and ExitLock |
| Firefox | A block setting `media.peerconnection.ice.relay_only` and `network.trr.mode=5` at the end of each profile's `user.js` (marked with ExitLock comments; the rest of the file is kept) |
| "Fix browser settings" (under the WebRTC row, when a browser's setting is missing) | The same browser settings as turning protection on: writes the Chrome and Edge policies and the Firefox `user.js` block above again, nothing else; logged in `C:\Program Files\ExitLock\browsers.log` |
| "Turn off location" (under the Location row, when location is on) | Chrome and Edge policy `DefaultGeolocationSetting=2`; Windows location `Value=Deny` under `HKLM\...\CapabilityAccessManager\ConsentStore\location` (the same switch as Settings → Privacy & security → Location, which can turn it back on); a second block `geo.enabled=false` in each Firefox profile's `user.js`. The settings from before are kept in `C:\Program Files\ExitLock\location-before.json`; restoring the pre-install state puts the browsers back and leaves Windows' switch to you |
| Desktop | The "ExitLock 恢复网络" (restore network) shortcut |
| The program folder (such as `D:\ExitLock`) | Administrators and SYSTEM full control, the current user modify, other accounts read only (nothing inherited from the parent folder); only a folder whose name starts with ExitLock and that holds just the release |
| `%USERPROFILE%\exitlock-backup\` | A full backup of the pre-deployment state, with a `restore.ps1` for that backup |
| `%APPDATA%\ExitLock\` | Tray logs, acceptance and action records, the protection record and exit quality (last 31 days), residential traffic, confirmed exit IPs |

ExitLock does not modify Windows Firewall. Versions 0.4 and earlier built the kill switch on Windows Firewall; in 0.5, turning protection off and on again restores the firewall settings the old version changed and moves to the WFP kill switch.

## Upgrading from ClashGuard

ExitLock was called ClashGuard before 0.13. The old version's updater cannot find the renamed release, so download the new one yourself:

1. Download `ExitLock-v*.zip`, extract it to a new folder (such as `D:\ExitLock`) and run `ExitLock.exe`. The old tray program quits by itself.
2. ExitLock finds the old install and asks whether to take it over. Choose Take over, and Yes when Windows asks for approval; it takes about half a minute.
3. Taking over renames the scheduled tasks `ClashGuard*` to `ExitLock*` and the folders `C:\Program Files\ClashGuard` and `C:\ProgramData\ClashGuard` to `...\ExitLock`; the built-in core and its TUN adapter get the new name, the Desktop shortcut becomes "ExitLock 恢复网络", and start at login points to ExitLock. Nodes, direct programs, settings, the protection record and the backup from before the first install all stay; nothing needs setting up again.
4. The protection filters stay on throughout: the network drops for the few seconds the core takes to switch, but nothing goes out with the real IP.
5. Once everything looks right, you can delete the old program folder (such as `D:\ClashGuard-v0.12.1`).

## Building from source

Requires the [.NET SDK](https://dotnet.microsoft.com/download) (the target framework is .NET Framework 4.8):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File app\build.ps1       # dist\ExitLock\ and a zip
powershell -NoProfile -ExecutionPolicy Bypass -File app\test.ps1        # regression tests
powershell -NoProfile -ExecutionPolicy Bypass -File app\screenshots.ps1 # regenerate the screenshots from sample data (-Language en: English)
```

GitHub Actions builds and runs the regression tests on every push, then cuts the network for real on a throwaway Windows VM (`app\e2e.ps1`, which runs only on a GitHub-hosted runner): with protection on and the core stopped, HTTPS, a plain IP, TCP and DNS must all fail; the core must come back by itself; turning protection off and restoring must leave no task or file behind. A second run installs ClashGuard 0.12.1 first and checks that this version takes it over completely. The screenshots are rendered from sample data too (Chinese and English); running the build workflow by hand with "screenshots" ticked commits that run's screenshots to its branch. Pushing a `v*` tag packages the zip and uploads it to that release. Before publishing, the maintainer runs `app\sign-release.ps1 -Tag vX.Y.Z` with their own private key to sign the zip and upload the signature; the in-app updater installs only releases with a valid signature. With a code-signing certificate, set `EXITLOCK_SIGN_PFX` (the .pfx) and `EXITLOCK_SIGN_PASSWORD` before `build.ps1` to sign ExitLock.exe itself with signtool (Windows SDK), so SmartScreen stops warning; without them the exe stays unsigned.

```
ExitLock/
├─ app/        The tray app ExitLock.exe (C#, .NET Framework 4.8), build and test scripts
├─ scripts/    Deployment, kill switch (wfp.cs), self-healing, off, restore and acceptance scripts
├─ config/     Routing profile templates (chained / residential only); all credentials are placeholders
└─ docs/       Design notes, manual install, acceptance tests, emergency guide
```

### Releasing a new version (maintainer)

Raise `<Version>` in `app\ExitLock.csproj`, commit and push it to main, then run in your clone:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -DryRun   # the checks only: no tag, no upload, nothing published
powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1           # the release (asks before publishing; -Yes does not ask)
```

`release.ps1` checks first: the GitHub CLI (`gh`, which `sign-release.ps1` uses too) is installed and signed in; you are on main with nothing uncommitted, at the same commit as origin/main; the tag `v<Version>` exists neither here nor on GitHub and no release has it; the version is newer than the latest release; the signing key is there; CI passed for this commit on main (it waits while CI runs and stops if it failed). It then pushes the tag, looks at the tag's CI run every 20 s (40 minutes at most; `-TimeoutMinutes` changes that), waits for the draft release with the zip, runs `app\sign-release.ps1 -Tag v<Version>` to sign it and upload the .sig, checks that the signature is on the release, shows the version, files, sizes and link, and once you confirm publishes the draft as the latest release. If a step fails after the tag is pushed, it says where things are (tag, CI run, draft, zip and signature) and how to go on: fix the cause (for a failed CI run, re-run its failed jobs on GitHub), then `app\release.ps1 -Resume -Tag v<Version>` continues from waiting for CI. Answering N at the question leaves a draft that the same command publishes later.

## Documentation

| Document | Contents |
|---|---|
| [`docs/architecture.md`](docs/architecture.md) | Design: traffic path, routing and DNS, kill switch, self-healing, what the tests prove (Chinese) |
| [`docs/INSTALL.en.md`](docs/INSTALL.en.md) | Semi-automatic installation without the tray app |
| [`docs/manual.md`](docs/manual.md) | Manual steps, adding jumps and changing residentials (Chinese) |
| [`docs/acceptance.md`](docs/acceptance.md) | How the regular and disruptive tests and the DNS leak check decide (Chinese) |
| [`docs/emergency.en.md`](docs/emergency.en.md) | Emergency guide |
| [`docs/FAQ.en.md`](docs/FAQ.en.md) | Frequently asked questions |

## Known limitations

- The kill switch stops programs from connecting around the proxy: ToDesk, Steam and other apps that rely on direct connections may not work. Set them as direct programs (they then use the real IP), or turn protection off for a while.
- Direct programs are permitted by path: when an update moves a program to a new folder, click Choose again in the Direct programs card (the tray says when a file is gone); helper processes it connects through (a separate updater or service) have to be added as well.
- Firefox is set to use WebRTC relay servers only: video calls on pages that configure no TURN server may fail to connect in Firefox; Chrome and Edge are not affected.
- The residential proxy is TCP only, so overseas UDP is refused: overseas games and voice or video calls that require UDP do not work (browsers fall back to TCP; domestic UDP is unaffected).
- The released exe is not code-signed yet (that takes a paid certificate; `build.ps1` signs it when one is set up), so SmartScreen may warn on first run.
- The embedded IP check pages need the WebView2 runtime; without it only those pages are unavailable.

## FAQ and feedback

Common questions (cannot get online, a program does not work, antivirus warnings, the exit IP changed, uninstalling) are answered in [`docs/FAQ.en.md`](docs/FAQ.en.md).

To report a problem, [open an issue](https://github.com/liuyun-c/ExitLock/issues/new/choose) and attach the diagnostics: main window, Help → Export diagnostics. They hold no node configuration; passwords, node addresses and user names are replaced, and public IPs keep only their first two parts. You can open the zip and check it before you upload it.

## Disclaimer

- Use only on networks and devices you own or are authorized to use.
- This project provides no nodes, subscriptions or residential proxies; the sample profiles contain no real credentials.
- Deployment changes network settings; make sure you have a fallback (a phone hotspot, for example) before deploying. The authors are not responsible for lost connectivity, data or accounts.

Released under the [MIT License](LICENSE).
