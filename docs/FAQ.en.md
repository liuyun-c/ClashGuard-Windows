# Frequently asked questions

**English** | [中文](FAQ.md)

- [I cannot get online with ExitLock on](#i-cannot-get-online-with-exitlock-on)
- [ToDesk, Steam or a game does not work](#todesk-steam-or-a-game-does-not-work)
- [Are domestic sites slower?](#are-domestic-sites-slower)
- [Do I need a residential IP?](#do-i-need-a-residential-ip)
- [I use Clash Verge or Mihomo Party. Can I keep it?](#i-use-clash-verge-or-mihomo-party-can-i-keep-it)
- [The exit IP changed and Claude stopped working](#the-exit-ip-changed-and-claude-stopped-working)
- [SmartScreen or my antivirus warns about it](#smartscreen-or-my-antivirus-warns-about-it)
- [Does ExitLock collect my data?](#does-exitlock-collect-my-data)
- [How do I uninstall it?](#how-do-i-uninstall-it)
- [I used ClashGuard before](#i-used-clashguard-before)
- [How do I report a problem?](#how-do-i-report-a-problem)

## I cannot get online with ExitLock on

Usually the proxy itself has a problem: a node is down, the residential plan ran out, or the client is not running. The kill switch is then doing its job: it would rather take you offline than let programs use your real IP. Try these in order:

1. Read the advice on the main window's Overview. It says which part has the problem (the TUN adapter, a jump, the residential, ...).
2. With Clash Verge, open Clash Verge and wait about a minute.
3. Switch Protection off on the main window, or pause it for 5 minutes to 2 hours (it comes back by itself).
4. If the tray program will not open, double-click "ExitLock 恢复网络" (restore network) on the Desktop and choose Yes when Windows asks.
5. If none of that works, follow the manual steps in the [emergency guide](emergency.en.md).

## ToDesk, Steam or a game does not work

There are two possible causes:

- **The program needs to connect directly.** The kill switch blocks every connection that goes around the proxy. Add its `.exe` in the Direct programs card on the Overview: it then goes around the proxy with the real IP, and everything else stays protected. If the program connects through a separate updater or service, add those processes as well.
- **The program needs overseas UDP.** A residential SOCKS5 carries TCP only, so overseas UDP is refused, and overseas games and voice or video calls do not work. This is by design, not a fault. Domestic UDP is unaffected, and browsers fall back to TCP by themselves.

## Are domestic sites slower?

No. Domestic sites connect directly over your own broadband and see your local IP. Only overseas traffic goes through the proxy exit.

## Do I need a residential IP?

No. Setup offers three connection modes:

- **Chain** (recommended): PC → jump → residential SOCKS5 → site. Sites see the residential IP.
- **Direct**: PC → jump → site. Sites see the jump's IP, usually a datacenter one.
- **Residential only**: PC → residential SOCKS5 → site. This is the simplest, but SOCKS5 is not encrypted.

Without a residential proxy yet, set up with Direct. Add a residential under Nodes later to switch to Chain without setting up again. The kill switch, DNS and routing rules are the same in all three modes.

## I use Clash Verge or Mihomo Party. Can I keep it?

Yes. The setup wizard's first step chooses the proxy core:

- **Built-in core**: no other proxy software is needed.
- **Clash Verge Rev**: ExitLock writes the routing profile into Clash Verge, which runs the core.
- **Another client** (Mihomo Party, FlClash, Clash Nyanpasu, ...): nodes and rules stay in that client, and ExitLock only does the kill switch and the exit checks.

Quit proxy software you do not use, such as v2rayN, before setting up. Two TUN adapters get in each other's way.

## The exit IP changed and Claude stopped working

This is the pause for AI services after an exit IP change. When the overseas exit becomes an IP you have not confirmed (the residential provider changed it, or you switched residentials), ExitLock refuses only Claude, ChatGPT and Gemini; other sites work as usual. Check the new IP's type and scores on the Overview, then click Use this IP. A confirmed IP never pauses them again. Settings can turn this off, for all three services or one at a time.

## SmartScreen or my antivirus warns about it

The exe is not code-signed yet, because that takes a paid certificate. It also runs scripts as administrator and changes network filters, which makes SmartScreen and security software wary. To make sure you have the real thing:

- Download only from this repository's [Releases](https://github.com/liuyun-c/ExitLock-Windows/releases). GitHub Actions builds each release from the source of its version.
- The in-app updater checks the publisher's signature (each release has a `.sig` file) and does not install a release whose signature does not match.
- All the source is public, and you can build it yourself (see Building from source in the README).

When SmartScreen warns, choose More info → Run anyway. If security software blocks the administrator prompt or the scripts, add ExitLock's program folder to its trusted list.

## Does ExitLock collect my data?

No. ExitLock has no analytics or telemetry, and no server of its own. To check the exit IP, DNS and WebRTC, it contacts some third-party services: Cloudflare, ipip.net, STUN servers, and GitHub for updates. Those requests all go through the proxy, so the services see only your exit IP. Checks and privacy in the README has the full list. Logs and records stay on your PC.

## How do I uninstall it?

1. On the main window, choose Settings → Restore the pre-install state. This removes the kill switch's filters and scheduled tasks, stops and removes the built-in core, and puts back the settings that setup changed. If you used v2rayN before, it switches back to v2rayN.
2. Quit ExitLock, then delete the program folder, `%APPDATA%\ExitLock` (logs and records), `C:\ProgramData\ExitLock` (the built-in core's node profile with its credentials, kept on purpose by the restore) and `C:\Program Files\ExitLock` (the remaining logs).

If the tray program will not open, run this in an administrator PowerShell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\restore.ps1"
```

## I used ClashGuard before

ExitLock was called ClashGuard before 0.13. Download the new version and run it: it offers to take over the old install. Nodes, direct programs, settings and records stay, and nothing needs setting up again. See [Upgrading from ClashGuard](../README.en.md#upgrading-from-clashguard) in the README.

## How do I report a problem?

On [GitHub Issues](https://github.com/liuyun-c/ExitLock-Windows/issues/new/choose), choose Bug report, fill in the template, and attach the diagnostics (main window: Help → Export diagnostics).

The diagnostics hold no node configuration: passwords, node addresses and user names are replaced, and public IPs keep only their first two parts. You can unzip them and check before you upload. Do not paste node links, subscription URLs or residential accounts into an issue.
