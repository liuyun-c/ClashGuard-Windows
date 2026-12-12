# ExitLock

[English](README.en.md) | 中文

[![Release](https://img.shields.io/github/v/release/liuyun-c/ExitLock)](https://github.com/liuyun-c/ExitLock/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D6)

**把电脑的海外出口锁在一个固定、干净的 IP 上：代理一断，整台电脑立即断网，任何程序都不会改用真实 IP；而且每一项都能验收给你看。**

ExitLock 是 Windows 上的防泄漏工具，配合 [Mihomo](https://github.com/MetaCubeX/mihomo) 内核使用：可以用它内置的内核，也可以配合 [Clash Verge Rev](https://github.com/clash-verge-rev/clash-verge-rev)、Mihomo Party、FlClash、Clash Nyanpasu 等客户端。国内网站直连，海外流量统一从你选定的出口（例如住宅 IP）出去。部署全程在图形界面中完成，不需要编辑配置文件或输入命令。

<p align="center">
  <img src="docs/images/ui-main.png" alt="ExitLock 主界面" width="760">
</p>

> ExitLock 原名 ClashGuard（0.12.1 及以前）。它不提供任何节点、订阅或住宅代理，也不是 Clash Verge 的官方项目。

---

## 目录

- [和普通代理客户端有什么不同](#和普通代理客户端有什么不同)
- [适合谁，不适合谁](#适合谁不适合谁)
- [快速开始](#快速开始)
- [主要功能](#主要功能)
- [工作原理](#工作原理)
- [系统要求](#系统要求)
- [连接方式](#连接方式)
- [代理内核](#代理内核)
- [安装与部署](#安装与部署)
- [日常使用](#日常使用)
- [检测项目与隐私](#检测项目与隐私)
- [验收](#验收)
- [应急与回滚](#应急与回滚)
- [部署后系统中的变更](#部署后系统中的变更)
- [从 ClashGuard 升级](#从-clashguard-升级)
- [从源码构建](#从源码构建)
- [文档](#文档)
- [已知限制](#已知限制)
- [常见问题与反馈](#常见问题与反馈)
- [免责声明](#免责声明)

## 和普通代理客户端有什么不同

普通代理客户端的目标是「连得上」；ExitLock 的目标是「绝不漏、出口固定、能证明」。打开 TUN 模式的普通客户端在下面这些情况会让真实 IP 出去，ExitLock 逐一堵上：

| 情况 | 常见代理客户端（默认设置） | ExitLock |
|---|---|---|
| 节点、代理内核或虚拟网卡失效 | Windows 回落到物理网卡，程序直接用真实 IP 联网 | 整台电脑断网，直到代理恢复 |
| 开机后、代理启动之前 | 这段时间用真实 IP | 过滤规则开机即生效，没有空窗期 |
| 程序绑定物理网卡，或带有防火墙「允许」规则 | 可以绕过虚拟网卡 | 在 Windows 筛选平台（WFP）的最高权重子层拦截，防火墙规则绕不过去 |
| DNS（含浏览器自带的安全 DNS） | 取决于配置，浏览器的 DoH 常常绕过 | fake-ip + 域名嗅探，关闭浏览器自带的安全 DNS，拦截虚拟网卡以外的 DNS，每 30 分钟实测 |
| WebRTC、QUIC 等 UDP | 代理不支持的 UDP 常被改走直连 | 去海外的 UDP 一律拒绝，浏览器策略只经代理，每 5 分钟用 STUN 实测 |
| IPv6 | 可能直接出去 | 关闭并拦截 |
| 出口 IP 变了 | 不知道 | 弹出提醒；可让 Claude、ChatGPT、Gemini 暂停，确认新 IP 后再恢复 |
| 怎么证明没漏 | 没有办法 | 内置验收（普通 9 项，破坏性 3 项）和 30 天保护记录 |

## 适合谁，不适合谁

**适合：**

- 需要一个固定、干净的海外出口（例如住宅 IP）来使用 Claude、ChatGPT、Gemini 等对 IP 敏感的服务，不希望真实 IP 或机房 IP 混进来的人。
- 在乎「代理断开的那一刻」的人：宁可断网，也不能漏。
- 需要证据的人：每一项防护都能运行验收，每天的保护、断网、泄漏情况都有记录。

**不适合：**

- 需要海外 UDP 的场景：海外游戏、语音和视频通话（住宅 SOCKS5 只支持 TCP，去海外的 UDP 会被拒绝；国内 UDP 不受影响）。
- macOS、Linux、手机：只支持 Windows 10 22H2 及以上、Windows 11。
- 不能接受断网的电脑：代理有问题时 ExitLock 会让整台电脑断网（可以把个别程序设为直连，或暂停保护）。
- 没有管理员权限的电脑（例如公司统一管理的电脑）。
- 只想要一个更快、更省事的代理客户端：那样的话普通客户端更合适。

## 快速开始

1. 从 [Releases](https://github.com/liuyun-c/ExitLock/releases/latest) 下载 `ExitLock-v*.zip`，解压到 `D:\ExitLock` 这样的固定位置（文件夹名以 ExitLock 开头，不要放在桌面）。
2. 双击 `ExitLock.exe`，按部署向导操作：选择代理内核和连接方式，粘贴节点，开启保护。约 10 分钟。
3. 部署完成后，托盘盾牌为绿色即表示保护中。上不了网时先看[应急与回滚](#应急与回滚)；桌面上的「ExitLock 恢复网络」可以在任何时候关闭保护。

详细步骤见[安装与部署](#安装与部署)。

## 主要功能

**断网保护**

- 基于 Windows 筛选平台（WFP）。过滤规则位于 ExitLock 自己的最高权重子层，先于 Windows 防火墙判定：其他程序的防火墙放行规则绕不过它，关闭 Windows 防火墙也不影响它。
- 只放行虚拟网卡（TUN）、代理内核、本机回环、局域网和 DHCP，其余出站一律拦截，包括 TUN 以外的 DNS 查询。
- 规则持久保存，并带有开机副本：从系统启动的第一刻起就生效，不存在开机后的空窗期。
- 两个以 SYSTEM 身份运行的计划任务每分钟核对一次，规则缺失时自动补回。
- 可以把 ToDesk、Steam 等需要直接联网的程序设为「直连程序」：按程序路径放行，它们绕过代理、使用真实 IP，其余程序仍受保护。
- 开关是原子操作；不修改 Windows 防火墙的任何设置。
- 可以暂停保护 5 分钟到 2 小时：到时间后由 SYSTEM 计划任务自动恢复，即使托盘程序已退出或电脑重启过也会恢复；需要提前结束时点「立即恢复」。
- 拦截记录：自愈任务每分钟汇总一次被断网保护拦下的连接（程序、次数、目标地址），「记录」页按程序列出最近 30 天的结果，可据此找出试图绕过代理的程序。

**防泄漏**

- DNS：系统 DNS 由 Clash 接管（fake-ip），域名交给代理在出口一侧解析；节点自身的域名也用加密 DNS（DoH）解析；托盘程序每 30 分钟做一次端到端的 DNS 泄漏测试。
- 域名嗅探：浏览器自带的安全 DNS、写死 IP 的程序等绕过 fake-ip 的连接，内核从 TLS / HTTP / QUIC 握手中读出域名再匹配规则，Claude、ChatGPT、Gemini 的规则与出口守卫、省流和国内直连对它们同样生效；部署时还会关闭 Chrome、Edge 和 Firefox 自带的安全 DNS。旧配置打开「管理节点」保存一次即可补上嗅探设置。
- WebRTC / QUIC：去海外的 UDP 一律拒绝（浏览器会自动改用 TCP）；Chrome、Edge 设置只经代理发送 UDP 的策略，并关闭 QUIC（`QuicAllowed=0`：否则浏览器会先尝试 QUIC，等它失败后才改用 TCP，网页打开明显变慢），Firefox 设置 WebRTC 只经中继服务器；托盘程序每 5 分钟用 STUN 服务器实测一次；概览页显示各浏览器的设置（都已就位时合为一行，逐个浏览器的情况在该行的提示中），有浏览器缺少设置时提供「补全浏览器设置」，只重做这一步（需要管理员确认，保护不中断）。
- IPv6：Clash 关闭 IPv6，断网保护同时拦截 IPv6 出站。
- 定位：网站获得定位权限后可读取 Windows 依据附近 Wi-Fi 得出的真实位置，代理无法隐藏；概览页检查 Windows 定位服务和 Chrome、Edge、Firefox 的定位设置，开着时提供「关闭定位」。

**出口监测**

- 实时显示海外网站、Claude、ChatGPT、国内网站各自看到的 IP 和 Gemini 连接经过的节点，并以线路图展示「本机 → 虚拟网卡 → 代理出口 → 海外网站」的连通状态。
- 汇总 IPSuper 安全分、IPPure 纯净度、ip.net.coffee 的 Claude 信任评分，并判断出口是住宅还是机房、原生还是广播 IP。
- 海外出口 IP 发生变化时弹出提醒；「记录」页保存最近 30 天，可逐日查看保护、断网和泄漏的时间段，以及当天发生过的事件。
- 出口质量：保护开启时每分钟经跳板和住宅访问一次海外网站，「记录」页显示最近 30 天每天的中位延迟和检查失败次数。
- 「连接」页：按程序列出 Clash 内核当前的连接，以及每个连接命中的规则和经过的节点；Claude、ChatGPT、Gemini 的连接没有经过住宅出口时标红。「查询网址」经代理端口访问一次指定网址，显示它实际的走向。
- 出口 IP 变化后暂停 AI 服务：海外出口变为未确认过的 IP 时（住宅服务商更换了 IP，或切换了住宅），只拒绝 Claude、ChatGPT、Gemini 的连接，其他网站照常；核对 IP 类型和评分后，在概览点击「确认使用此 IP」恢复。已确认的 IP 以后不再暂停。可在设置中关闭，也可单独关闭某个服务。Gemini 只暂停其自身的网址，Google 搜索、账号登录等其他 Google 服务不受影响。
- 时区：检查 Windows 时区（网页可通过浏览器读取）。台北时间与北京时间相同（UTC+8），网页读到的是 Asia/Taipei，视为正常；北京时间（Asia/Shanghai）时提供「改为台北时区」，时间显示不变。与出口所在地时区一致同样视为正常。
- 住宅流量：ExitLock 运行时统计经过住宅出口的流量（估算），「记录」页显示每天的用量。

**节点管理**

- 粘贴分享链接添加跳板节点（Hysteria2、VLESS + REALITY、Trojan、Shadowsocks、VMess、TUIC v5、AnyTLS），粘贴 `host:port:用户名:密码` 更换住宅出口。
- 订阅导入：在添加跳板的输入框粘贴订阅地址（`https://`），ExitLock 下载一次订阅（Clash 配置或 Base64 分享链接列表），勾选要添加的节点即可。ExitLock 记住订阅地址和所选节点：托盘每天经代理检查一次订阅（设置中可关闭），所选跳板的设置有变化（如更换密码、端口）或已从订阅中删除时会通知；打开「管理节点」时同样会检查，改动列在下方，点击「保存并生效」后才写入（先经内核校验）。未勾选的节点不会自动加入；再次导入同一地址时，已在列表中的节点不会重复添加。订阅地址本身只经过跳板、不经过住宅（配置中由 ExitLock 维护的规则，随保存更新），下载订阅不消耗住宅流量，住宅失效时也能更新。
- 支持多个住宅出口、跳板与住宅测速、在三种连接方式之间切换。保存前用 Mihomo 内核校验，无需关闭断网保护。
- 跳板自动切换：有两个以上跳板时，可让当前跳板失效时按顺序换用下一个；住宅出口不变，网站看到的 IP 也不变（直连模式下不可用）。
- 省流（仅链式代理）：YouTube、Netflix、Steam 下载、GitHub 下载等视频和下载网站只经过跳板、不经过住宅，节省住宅流量；这些网站看到的是跳板的 IP，AI 服务和其他网站不受影响。
- 打开「管理节点」时复制的节点链接会自动填入对应的输入框，确认后点击「添加」。

**验收与维护**

- 自动验收分两组：普通验收 1-9 不断网，通常不到 1 分钟；破坏性验收 1-3 主动模拟故障，验证出口失效、服务停止时不会泄漏。
- 每周自动验收：距上次验收超过 7 天时，在保护正常的情况下于后台运行一次普通验收，仅在有项目未通过时提醒。
- 换机迁移：在「设置」中把节点、住宅和直连程序导出为一个用密码加密的文件；新电脑的部署向导在「节点信息」一步导入即可部署。
- Clash Verge 自动更新后，托盘程序等它运行稳定，在后台运行一次普通验收 1-9 并通知结果（更新有时会关闭虚拟网卡或服务模式）。可在设置中关闭。
- 一键关闭与开启保护、恢复到部署前、桌面「恢复网络」快捷方式、导出脱敏的诊断包、在线检查和安装更新（安装前核对发布者签名，未签名或签名不符的版本不会安装；新版本复制失败或启动后立即出错退出时，自动还原到原来的版本）。
- 界面支持中文和英文，默认跟随 Windows 的显示语言，可在「设置 → 语言」中切换。
- 程序文件夹只允许管理员、系统和当前用户修改：ExitLock 会以管理员身份运行其中的脚本，其他账户能改动它就能借机提权。部署和开启保护时自动收紧，设置中也可以手动收紧。

## 工作原理

```
浏览器 / 终端 / 任意程序
        │  所有流量进入虚拟网卡 Meta（TUN）
        ▼
   Mihomo 规则分流 ──国内──► 直连（本地宽带 IP）
        │
        └──海外──► 跳板节点 ──► 住宅 SOCKS5 ──► 目标网站
                                        （网站看到的是住宅 IP）

   WFP 断网保护：只放行 TUN、代理内核、本机回环、局域网和 DHCP，其余一律拦截
   → 代理或 TUN 失效时，普通程序直接断网，而不是回落到真实 IP
```

单靠 TUN 只能把默认路由指向虚拟网卡，无法处理「出不去」的情况。ExitLock 针对以下几类泄漏分别处理：

| 泄漏途径 | 发生的情况 | ExitLock 的处理 |
|---|---|---|
| 代理或 TUN 失效 | Windows 回落到物理网卡的默认路由，程序用真实 IP 联网 | 断网保护拦截 TUN 以外的全部出站 |
| 防火墙放行规则 | 远程控制、商店应用等自带的「允许」规则优先于「默认阻止」 | 过滤规则位于最高权重的独立子层，先于 Windows 防火墙判定 |
| DNS | 查询直接发给运营商的 DNS，暴露访问的网站 | TUN 接管 DNS（fake-ip）；TUN 以外的 53、853 端口被拦截；定期端到端测试 |
| WebRTC、QUIC（UDP） | 住宅 SOCKS5 只支持 TCP，Mihomo 会把它无法代理的 UDP 改走直连 | 配置中去海外的 UDP 一律拒绝；Chrome、Edge 策略只允许经代理的 UDP，Firefox 只经中继；定期 STUN 实测 |
| IPv6 | TUN 只接管 IPv4 | 关闭 Clash 的 IPv6，断网保护同时拦截 IPv6 |

完整的设计说明见 [`docs/architecture.md`](docs/architecture.md)。

## 系统要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 11，或 Windows 10 22H2 及以上（所需的 .NET Framework 4.8 和 WebView2 运行库为系统自带） |
| 权限 | 管理员账号：部署、开启或关闭断网保护时会请求管理员确认（UAC） |
| 代理内核 | 以下任选其一（见[代理内核](#代理内核)）：Clash Verge Rev 2.x（服务模式，未安装时部署向导可以通过 winget 安装）；ExitLock 内置内核；Mihomo Party、FlClash、Clash Nyanpasu 等使用 Mihomo 内核的客户端 |
| 节点 | 跳板节点的分享链接，和/或住宅 SOCKS5（`host:port:用户名:密码`，只使用 TCP），视连接方式而定 |

部署前请退出 v2rayN 等不使用的代理软件，它们的虚拟网卡和系统代理会与所选内核冲突。

## 连接方式

| 方式 | 链路 | 需要 | 网站看到的 IP |
|---|---|---|---|
| 链式代理（推荐） | 本机 → 跳板节点 → 住宅 SOCKS5 → 网站 | 跳板节点和住宅 SOCKS5 | 住宅 IP |
| 直连 | 本机 → 跳板节点 → 网站 | 跳板节点 | 跳板的 IP（一般为机房 IP） |
| 只用住宅 | 本机 → 住宅 SOCKS5 → 网站 | 住宅 SOCKS5，且服务商允许从你的网络直接连接 | 住宅 IP |

三种方式的断网保护、DNS 和分流规则完全相同，区别只在海外流量的出口。只用住宅的配置最简单，但 SOCKS5 本身不加密，账号、密码和访问的域名会以明文经过本地网络，住宅服务商也能看到你的真实 IP，跨境连接更容易被干扰；不确定时请选择链式代理。暂时没有住宅代理时，可以先用直连完成部署，之后在「管理节点」中添加住宅，即可切换为链式代理，无需重新部署。

<p align="center">
  <img src="docs/images/ui-nodes.png" alt="管理节点" width="440">
</p>

## 代理内核

在部署向导的第一步选择，默认为内置内核；已用 Clash Verge 部署过的电脑默认为 Clash Verge。部署后可在「设置 → 代理内核」中切换。在 Clash Verge 和内置内核之间切换时，向导沿用当前的节点；从其他客户端切换过来时，需重新填写节点，或在部署后于「管理节点」中粘贴订阅地址。改用内置内核或其他客户端时，向导会退出 Clash Verge（包括其后台内核），关闭其开机自启，并将其服务改为手动启动（该服务开机时会自行启动 Clash Verge 的内核，占用虚拟网卡地址和代理端口）；改回 Clash Verge 时恢复。

| 内核 | 说明 |
|---|---|
| 内置内核（默认） | 无需安装其他代理软件。发布包附带 [Mihomo](https://github.com/MetaCubeX/mihomo) 内核（`core\exitlock-mihomo.exe`，ARM 版 Windows 使用 `core\arm64\` 中的 arm64 版本，GPL-3.0），部署时安装到 `C:\Program Files\ExitLock\core`，由计划任务 ExitLockCore 在开机时以系统身份运行，虚拟网卡名为 ExitLock，配置在 `C:\ProgramData\ExitLock\core`。节点在「管理节点」中维护。内核配置另加 `tcp-concurrent: true`（同时连接域名解析出的各个地址，用最先连上的）和虚拟网卡的 `mtu: 1500`（与 Clash Verge 相同；Mihomo 默认为 9000），节点配置中自己设置了的以其为准。「设置 → 代理内核」中可以重启内核、检查内核更新：新版本从 MetaCubeX/mihomo 的 GitHub 发布页下载，核对 SHA-256 并用新内核校验配置后才替换，失败时保留原内核。|
| Clash Verge Rev | ExitLock 把分流配置写入 Clash Verge，由 Clash Verge 服务运行内核。支持全部功能，包括破坏性验收和 Clash Verge 更新后的自动验收。 |
| 其他客户端 | Mihomo Party、FlClash、Clash Nyanpasu 等使用 Mihomo 内核的客户端。部署前打开该客户端并开启虚拟网卡（TUN）模式，向导识别其内核后，断网保护只放行这个内核。节点和分流规则在该客户端中管理，ExitLock 不修改其配置，向导跳过「连接方式」和「节点信息」。破坏性验收仅支持 Clash Verge Rev。 |

## 安装与部署

1. 从 [Releases](https://github.com/liuyun-c/ExitLock/releases/latest) 下载 `ExitLock-v*.zip`，解压到 `D:\ExitLock` 这类固定位置，单独一个文件夹，名字以 ExitLock 开头。请勿放在桌面：部分安全软件会限制桌面上的程序及其启动的脚本。部署时会收紧这个文件夹的权限，只允许管理员、系统和你的账户修改。
2. 双击 `ExitLock.exe`。程序没有代码签名，如出现 SmartScreen 提示，选择「更多信息 → 仍要运行」。
3. 首次运行会打开部署向导，按页面提示完成以下步骤，全程约 10 分钟：

   | 步骤 | 内容 |
   |---|---|
   | 欢迎 | 选择代理内核，检查系统、管理员权限和其他代理软件 |
   | 连接方式 | 选择链式代理、直连或只用住宅 |
   | 节点信息 | 粘贴跳板分享链接和住宅 SOCKS5 |
   | 写入配置 | 生成分流配置，用 Mihomo 内核校验后写入 Clash Verge；使用内置内核时为「安装内核」，使用其他客户端时为「识别内核」 |
   | 服务和 TUN | 在 Clash Verge 中安装服务、打开虚拟网卡模式，向导自动检测是否就绪 |
   | 开启保护 | 备份当前设置，设置浏览器 WebRTC，安装断网保护和自愈任务，运行普通验收 1-9 |
   | 完成 | 可选运行破坏性验收 1-3 |

   中途关闭向导，下次启动时会从中断的步骤继续。

<p align="center">
  <img src="docs/images/ui-wizard.png" alt="部署向导" width="440">
</p>

如需在不使用托盘程序的情况下手动部署，请参阅 [`docs/INSTALL.md`](docs/INSTALL.md)。

## 日常使用

ExitLock 常驻系统托盘，盾牌图标的颜色表示当前状态：

| 图标 | 含义 |
|---|---|
| 绿色 √ | 保护中，海外出口正常 |
| 橙色 ! | 需要注意：节点或住宅不可用、TUN 未连接等。此时处于断网状态，**不会泄漏 IP** |
| 橙色 — | 断网保护已关闭 |
| 红色 ! | 检测到泄漏（海外网站、AI 服务、UDP 或 DNS），或断网保护异常 |
| 灰色 — | 尚未部署 |

单击图标打开主界面，左侧栏切换页面：

| 页面 | 内容 |
|---|---|
| 概览 | 当前状态与处理建议、线路图、三项评分、各网站看到的出口、断网保护卡片（开关、暂停、虚拟网卡、Clash Verge 服务、自愈任务）及其下的「防泄漏」：DNS、WebRTC（含各浏览器的设置，缺少时可「补全浏览器设置」）、时区（北京时间或与出口不符的时区时可「改为台北时区」）、定位（开着时可「关闭定位」）；直连程序 |
| 验收 | 运行普通验收 1-9 或破坏性验收 1-3，逐项显示最近一次的结果，并可查看完整日志 |
| 记录 | 最近 30 天的保护记录，所选那一天的事件列表，断网保护拦截的连接，出口质量，住宅流量，以及原始日志的入口 |
| IP 检测 | 在程序内打开 IPSuper、IPPure、ip.net.coffee 的检测页面 |
| 管理节点 | 添加或删除跳板、跳板自动切换、更换住宅出口、省流、测速、切换连接方式 |
| 连接 | 每个程序当前的连接、命中的规则和经过的节点，以及查询某个网址的走向 |
| Clash Verge | 打开 Clash Verge 自身的窗口；使用其他客户端时显示该客户端的名称，使用内置内核时不显示 |
| 遇到问题 | 断网时按顺序处理的步骤，以及导出诊断包 |
| 设置 | 开机自启、IP 变化提醒、自动检查更新、Clash Verge 更新后自动验收、每周自动验收、界面语言、恢复网络快捷方式、出口 IP 变化后暂停 AI 服务（Claude、ChatGPT、Gemini 可分别开关）、代理内核（切换内核；使用内置内核时可重启和更新内核）、部署向导、换机迁移、程序文件夹权限、恢复到部署前、关于 |

<p align="center">
  <img src="docs/images/ui-accept.png" alt="验收" width="760">
</p>

**直连程序**：断网保护会拦截所有绕过代理的连接，ToDesk、Steam 这类需要直接联网的程序因此可能无法使用。在概览的「直连程序」卡片中点击「添加程序…」选择它的 `.exe`，即可单独放行：该程序将绕过代理、使用真实 IP 联网，其他程序仍受保护。放行按程序路径匹配；Windows 自带的程序（如 svchost.exe、powershell.exe）会替很多程序联网，不能设为直连。添加和移除都需要管理员确认，列表在关闭再开启保护、开机和自愈时都会保留。

**记录**：按天显示最近 30 天的状态，点击某一天可查看当天 0 点到 24 点的时间轴，运行时长、断网次数、IP 泄漏次数和出口 IP 变化次数，以及当天的事件：断网和恢复、暂停、出口 IP 变化、Clash Verge 和 ExitLock 的更新、验收和其他操作的结果（可直接打开对应日志）、自愈任务的修复、断网保护拦截的连接。页面下方按程序汇总最近 30 天被拦截的连接，并显示出口质量（每天的中位延迟和检查失败次数）和住宅流量（每天经过住宅出口的流量）。拦截记录由自愈任务写入 `C:\Program Files\ExitLock\blocked.log`，出口质量记录在 `%APPDATA%\ExitLock\exit-quality.log`，住宅流量记录在 `%APPDATA%\ExitLock\residential-traffic.txt`，其余事件由已有的日志整理而来。

**侧边栏状态**：侧边栏底部始终显示当前的保护状态和海外出口，切换到其他页面时也能看到；点击它回到概览。

关闭主窗口后程序继续在托盘运行；右键托盘图标选择「退出 ExitLock」才会退出。托盘程序以普通权限运行，需要管理员权限的操作会单独请求 UAC。断网保护由系统计划任务维持，即使托盘程序未运行也始终有效。

断网保护只放行经过 Clash Verge 的流量。从托盘退出 Clash Verge 后（界面和内核都已退出），自愈任务约 1-2 分钟后自动放行，所有程序直接用真实 IP 上网；重新打开 Clash Verge，1 分钟内自动恢复保护，不用手动关闭再开启。以下情况照常断网：Clash Verge 开着但代理断线或内核崩溃、Clash Verge 正在安装或更新、刚登录 Windows 的 2 分钟内（留给 Clash Verge 自启动）。注意：直连期间没关掉的 Claude 网页或桌面版也会用真实 IP 连接。想让 Clash Verge 退出后也保持断网，在「设置 → 部署」关闭「退出 Clash Verge 后直接联网」（会弹出管理员确认）。保护开着时选择「退出 ExitLock」，会提示选择「关闭保护并退出」或「保持保护并退出」：「关闭保护并退出」会同时退出 Clash Verge（和从它的托盘菜单退出一样，由它自己停止内核；内核仍由服务留在后台时，关掉它的虚拟网卡），之后所有程序直接上网。注意：只关 Clash Verge 的窗口时，内核仍由 Clash Verge 服务在后台运行，流量照常走代理，概览的虚拟网卡一栏会显示「界面已关，内核仍在运行」。从托盘或概览重新开启保护约需 10 秒（Clash Verge 没在运行时要先启动它，再多几秒），普通验收随后在后台运行（通常不到 1 分钟，不会断网），有未通过的项目会提醒。Clash Verge 没有运行时，概览会直接说明原因，并提供「打开 Clash Verge」按钮。

自愈任务和应急脚本复制在 `C:\Program Files\ExitLock\`，更新 ExitLock 不会替换它们；概览发现它们比当前版本旧时，会提供「更新自愈任务」按钮（需要管理员确认，保护不中断）。自愈任务每分钟检查一次，Clash Verge 服务停止超过 90 秒时会把它重新启动。

## 检测项目与隐私

| 检测项目 | 数据来源 | 频率 |
|---|---|---|
| 海外出口 | Cloudflare（`1.1.1.1/cdn-cgi/trace`） | 每分钟 |
| 国内出口 | ipip.net | 每分钟 |
| Claude、ChatGPT 出口 | `claude.ai/cdn-cgi/trace`、`chatgpt.com/cdn-cgi/trace` | 每 5 分钟 |
| Gemini 线路 | 经代理端口向 `gemini.google.com` 建立一次连接（只完成代理握手），读取内核为其选择的规则和节点 | 每 5 分钟 |
| WebRTC / QUIC | 国内与海外的 STUN 服务器 | 每 5 分钟；全都无响应时 1 分钟后重测，最多连续 3 次 |
| DNS 泄漏 | [bash.ws](https://bash.ws) 的 DNS 泄漏测试 | 每 30 分钟 |
| IP 类型与纯净度 | IPPure、ip-api.com | 出口 IP 变化时，同一 IP 每天一次 |
| Claude 信任评分 | ip.net.coffee | 同上 |
| IPSuper 安全分 | ipsuper.com 页面 | 打开该页面时 |
| 版本更新 | GitHub API | 每天一次，可在设置中关闭 |

- 所有检测请求都经过代理发出，第三方服务只能看到出口 IP，也就是任何网站都能看到的那个地址。
- ip.net.coffee 的检测页会把它查到的 IP（包括国内 IP）回传给网站；在 ExitLock 中打开时，这个回传请求会被拦截。
- 内嵌检测页中的 WebRTC 只允许经中继（TURN）连接，效果与部署时为浏览器做的设置相同。
- 「出口质量」使用每分钟一次的海外出口检测结果，不另外发出请求；「住宅流量」只读取本机 Clash 内核的连接列表；时区检查使用 ip-api.com 查询结果中的出口所在地时区，不另外发出请求。「连接」页只读取本机 Clash 内核的连接列表；「查询网址」会经代理向该网址建立一次连接（只完成代理握手，不发送请求内容）。
- 日志、运行记录和「保护记录」只保存在本机（保留 31 天）。迁移文件包含节点和住宅的账号密码，使用导出时设置的密码加密（PBKDF2-SHA256 + AES-256，带完整性校验），ExitLock 不保存该密码。导出的诊断包不含节点配置，密码、节点地址和用户名已替换，公网 IP 只保留前两段。

## 验收

验收分为两组，可以在主界面「验收」页运行，也可以直接运行脚本：普通验收 `scripts/acceptance.ps1`（普通权限，不断网）和破坏性验收 `scripts/disruptive.ps1`（管理员权限，会短暂断网并自动恢复）。脚本和日志沿用 1-12 的编号，下表列出对应关系。

| 界面编号 | 日志编号 | 验证内容 |
|---|---|---|
| 普通 1 | 1 | Clash Verge 处于规则模式；TUN、开机自启开启；IPv6 关闭；strict-route、stack=mixed、dns-mode=hijack |
| 普通 2 | 2 | 兜底规则指向海外出口组，组内只有住宅 SOCKS5（或直连方式下的跳板组），没有 DIRECT |
| 普通 3 | 3 | 国内网站直连，显示国内 IP |
| 普通 4 | 4 | 多个海外查询源看到同一个海外出口 IP，且不在中国大陆、香港、澳门 |
| 普通 5 | 5 | DNS 使用 fake-ip、不返回 AAAA 记录，DoH 查询经海外出口 |
| 普通 6 | 6 | 直接访问 1.1.1.1 同样从海外出口发出 |
| 普通 7 | 7 | 断网保护的安装日志没有失败，保护未被关闭 |
| 普通 8 | 8 | WFP 过滤规则及开机副本全部就位（包括直连程序的放行规则）；绑定物理网卡、绕过 TUN 的连接被拦截；自愈任务正常 |
| 普通 9 | 12 | 海外 UDP（WebRTC、QUIC）不会以真实 IP 发出；Chrome、Edge 的 WebRTC 策略、`QuicAllowed=0` 和 Firefox 的中继设置已就位 |
| 破坏性 1 | 9 | 出口失效时，海外访问失败、国内正常，不会回落直连 |
| 破坏性 2 | 10 | 停止代理服务（TUN 消失）后，普通程序无法联网 |
| 破坏性 3 | 11 | 退出 Clash Verge 界面后，服务模式下内核与 TUN 仍在，流量仍经代理 |

每一项的判定方法见 [`docs/acceptance.md`](docs/acceptance.md)。

## 应急与回滚

开着 ExitLock 无法上网时，多数是代理本身出了问题，断网保护正在正常工作。请依次尝试：

1. 打开 Clash Verge，等待约 1 分钟。
2. 在主界面关闭「断网保护」开关。
3. 托盘程序无法打开时，双击桌面上的「ExitLock 恢复网络」。
4. 脚本无法运行时，运行 `ExitLock.exe --wfp-remove`。

完整步骤（包括全部手动命令）见 [`docs/emergency.md`](docs/emergency.md)，建议部署后拍照保存。

也可以在管理员 PowerShell 中直接运行：

```powershell
# 关闭断网保护（Clash Verge 继续使用）
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\off.ps1"

# 恢复到部署前（原来使用 v2rayN 的会切换回 v2rayN）
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\restore.ps1"
```

## 部署后系统中的变更

| 位置 | 内容 |
|---|---|
| `C:\Program Files\ExitLock\` | 自愈任务、关闭和恢复所用的脚本（`watchdog.ps1`、`off.ps1`、`restore.ps1`、`acceptance.ps1`、`wfp.cs`），首次备份的位置记录 `backup-path.txt`，直连程序列表 `direct-apps.txt`，以及各项日志 |
| Windows 筛选平台 | ExitLock 子层和其中的 22 条持久过滤规则，另有 22 条开机副本；设置了直连程序时再加 4 条放行规则及其开机副本。为生成拦截记录，网络事件收集（`FWPM_ENGINE_COLLECT_NET_EVENTS`，Windows 默认开启）若被关闭，自愈任务会将其开启，恢复到部署前时再关闭 |
| 计划任务 | `ExitLock`（每分钟）、`ExitLockRepair`（每 5 分钟及开机时），以 SYSTEM 身份运行；使用内置内核时另有 `ExitLockCore` |
| Clash Verge | 配置 `guard` 设为当前；TUN、服务模式、开机自启开启；DNS 覆写、IPv6 关闭 |
| 注册表 | Chrome 策略 `WebRtcIPHandling`、Edge 策略 `WebRtcLocalhostIpHandling`，两者的 `DnsOverHttpsMode=off` 和 `QuicAllowed=0`（关闭 QUIC；部署前的值记在备份的 `state.json`，恢复到部署前时还原，WebRTC 策略则保留）；Clash Verge 与 ExitLock 的开机自启 |
| Firefox | 每个配置文件的 `user.js` 末尾加一段 `media.peerconnection.ice.relay_only` 和 `network.trr.mode=5`（以 ExitLock 注释标记，保留文件中原有的内容） |
| 「补全浏览器设置」（WebRTC 一行下，浏览器缺少设置时） | 与开启保护时的浏览器设置相同：重新写入上面的 Chrome、Edge 策略和 Firefox `user.js` 中的那一段，不改其他设置；日志在 `C:\Program Files\ExitLock\browsers.log` |
| 「关闭定位」（定位一行下，定位开着时） | Chrome、Edge 策略 `DefaultGeolocationSetting=2`；Windows 定位 `HKLM\...\CapabilityAccessManager\ConsentStore\location` 的 `Value=Deny`（与「设置 → 隐私和安全性 → 定位」是同一个开关，可在那里重新打开）；Firefox 每个配置文件的 `user.js` 另加一段 `geo.enabled=false`。改动前的设置记在 `C:\Program Files\ExitLock\location-before.json`，恢复到部署前时还原浏览器的设置，Windows 的开关留给你自己决定 |
| 桌面 | 「ExitLock 恢复网络」快捷方式 |
| 程序文件夹（如 `D:\ExitLock`） | 权限改为管理员和 SYSTEM 完全控制、当前用户可修改、其他账户只读（不再继承上级文件夹的权限）；只改名字以 ExitLock 开头、且只有发布包内容的文件夹 |
| `%USERPROFILE%\exitlock-backup\` | 部署前的完整备份，以及该备份专用的 `restore.ps1` |
| `%APPDATA%\ExitLock\` | 托盘程序的日志、验收与操作记录、保护记录和出口质量记录（最近 31 天）、住宅流量记录、已确认的出口 IP |

ExitLock 不修改 Windows 防火墙。0.4 及更早的版本使用 Windows 防火墙实现断网保护；在 0.5 中关闭再重新开启保护，旧版改动的防火墙设置会被还原，并换用 WFP 方案。

## 从 ClashGuard 升级

ExitLock 0.13 之前叫 ClashGuard。旧版的自动更新找不到改名后的发布包，请手动下载新版：

1. 下载 `ExitLock-v*.zip`，解压到新文件夹（例如 `D:\ExitLock`），运行 `ExitLock.exe`。旧的托盘程序会自动退出。
2. ExitLock 检测到旧版的安装，会询问是否接管。选择「接管」并在管理员确认中选择「是」，约半分钟。
3. 接管时：计划任务 `ClashGuard*` 换成 `ExitLock*`，`C:\Program Files\ClashGuard`、`C:\ProgramData\ClashGuard` 改名为 `...\ExitLock`，内置内核及其虚拟网卡改用新名字，桌面快捷方式换成「ExitLock 恢复网络」，开机自启改为指向 ExitLock。节点、直连程序、设置、保护记录和首次部署前的备份全部保留，不需要重新部署。
4. 断网保护的过滤规则在整个过程中一直生效：内核切换的几秒内会断网，但不会经真实 IP 联网。
5. 确认一切正常后，可以删除旧的程序文件夹（例如 `D:\ClashGuard-v0.12.1`）。

## 从源码构建

需要 [.NET SDK](https://dotnet.microsoft.com/download)（目标框架为 .NET Framework 4.8）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File app\build.ps1      # 生成 dist\ExitLock\ 和 zip
powershell -NoProfile -ExecutionPolicy Bypass -File app\test.ps1       # 回归测试
powershell -NoProfile -ExecutionPolicy Bypass -File app\screenshots.ps1 # 用示例数据重新生成截图（-Language en：英文版）
```

每次推送都会由 GitHub Actions 编译并运行回归测试，再在一次性的 Windows 虚拟机上真实断网测试一遍（`app\e2e.ps1`，只在 GitHub 托管的机器上运行）：装好后停掉内核，确认 HTTPS、直连 IP、TCP 和 DNS 都出不去，内核能自己恢复，关闭保护和还原后不留下任务和文件；另一轮先装 ClashGuard 0.12.1，再确认新版能完整接管。截图也会用示例数据重新渲染（中英文各一套），在 Actions 页面手动运行 build 并勾选 screenshots，会把这次渲染的截图提交到所在分支。推送 `v*` 标签时自动打包并上传到对应的 Release。发布前，维护者在本机用自己的私钥运行 `app\sign-release.ps1 -Tag vX.Y.Z`，为 zip 生成签名文件并上传；应用内更新只安装签名有效的版本。如有代码签名证书，构建前设置 `EXITLOCK_SIGN_PFX`（.pfx 文件）和 `EXITLOCK_SIGN_PASSWORD`，`build.ps1` 会用 signtool（Windows SDK）为 ExitLock.exe 本身签名，SmartScreen 便不再警告；未设置时 exe 保持未签名。

```
ExitLock/
├─ app/        托盘程序 ExitLock.exe（C#，.NET Framework 4.8）、构建与测试脚本
├─ scripts/    部署、断网保护（wfp.cs）、自愈、关闭、恢复与验收脚本
├─ config/     分流配置模板（链式代理 / 只用住宅），所有凭据均为占位符
└─ docs/       设计说明、手动安装、验收说明、断网急救
```

### 发布新版本（维护者）

在 `app\ExitLock.csproj` 中提高 `<Version>`，提交并推送到 main，然后在本机的仓库目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1 -DryRun   # 只做检查，不打标签、不上传、不发布
powershell -NoProfile -ExecutionPolicy Bypass -File app\release.ps1           # 发布（发布前询问；加 -Yes 不询问）
```

`release.ps1` 先检查：已安装并登录 GitHub CLI（`gh`，`sign-release.ps1` 也用它）、当前在 main 分支、没有未提交的修改、与 origin/main 是同一个提交、标签 `v<Version>` 在本地和 GitHub 上都不存在且没有同名 Release、版本号高于最新发布的版本、签名私钥存在、这个提交在 main 上的 CI 已通过（仍在运行时等它结束，失败则停止）。然后推送标签，每 20 秒查看一次标签的 CI（最长 40 分钟，`-TimeoutMinutes` 可改），等草稿 Release 和 zip 出现后运行 `app\sign-release.ps1 -Tag v<Version>` 签名并上传 .sig，确认签名已在 Release 上，列出版本、文件和大小、链接，确认后把草稿发布为最新版本。标签推送之后任何一步失败，脚本都会说明此时的状态（标签、CI、草稿、zip 和签名）并给出继续的命令：排除问题后（CI 失败时在 GitHub 上重新运行失败的任务）运行 `app\release.ps1 -Resume -Tag v<Version>`，从等待 CI 处继续；在询问时回答 N 也可以之后用同一命令发布。

## 文档

| 文档 | 内容 |
|---|---|
| [`docs/architecture.md`](docs/architecture.md) | 设计说明：流量路径、分流与 DNS、断网保护、自愈、验收依据 |
| [`docs/INSTALL.md`](docs/INSTALL.md) | 不使用托盘程序的半自动安装步骤 |
| [`docs/manual.md`](docs/manual.md) | 手动操作、添加跳板与更换住宅 |
| [`docs/acceptance.md`](docs/acceptance.md) | 普通验收、破坏性验收与 DNS 泄漏检测的判定方法 |
| [`docs/emergency.md`](docs/emergency.md) | 断网急救 |
| [`docs/FAQ.md`](docs/FAQ.md) | 常见问题 |

## 已知限制

- 断网保护会阻止程序绕过代理直接联网：ToDesk、Steam 等依赖直连的应用可能无法使用。可以把它们设为直连程序（使用真实 IP），或临时关闭保护。
- 直连程序按路径放行：程序更新后换了安装位置，需要在「直连程序」中点击「重新选择」（找不到文件时托盘会提醒）。程序如果通过其他进程（例如单独的更新程序或服务）联网，那些进程也要分别添加。
- Firefox 的 WebRTC 设置为只经中继服务器：没有配置 TURN 服务器的网页视频通话在 Firefox 中可能无法建立连接；Chrome 和 Edge 不受影响。
- 住宅代理只支持 TCP，去海外的 UDP 一律拒绝：海外游戏、语音和视频通话等必须使用 UDP 的功能不可用（浏览器会自动改用 TCP，国内 UDP 不受影响）。
- 发布的 exe 暂无代码签名（需要购买证书；配置证书后 `build.ps1` 会自动签名），首次运行可能出现 SmartScreen 提示。
- 内嵌的 IP 检测页面需要 WebView2 运行库；缺少时只有这几个页面无法显示。

## 常见问题与反馈

常见问题（上不了网、某个程序不能用、杀毒软件提示、出口 IP 变化、卸载等）见 [`docs/FAQ.md`](docs/FAQ.md)。

遇到问题请[提交 Issue](https://github.com/liuyun-c/ExitLock/issues/new/choose)，并附上诊断包：主界面「遇到问题 → 导出诊断包」。诊断包不含节点配置，密码、节点地址和用户名已替换，公网 IP 只保留前两段；上传前也可以自己打开检查。

## 免责声明

- 仅用于你自己拥有或已获授权的网络与设备。
- 本项目不提供任何节点、订阅或住宅代理，示例配置不含真实凭据。
- 部署会修改网络设置；请在部署前确认已有可用的应急手段（例如手机热点）。作者不对断网、数据或账号问题承担责任。

本项目以 [MIT 许可证](LICENSE) 发布。
