# 常见问题

[English](FAQ.en.md) | 中文

- [开着 ExitLock 上不了网怎么办？](#开着-exitlock-上不了网怎么办)
- [ToDesk、Steam、某个游戏用不了](#todesksteam某个游戏用不了)
- [国内网站会不会变慢？](#国内网站会不会变慢)
- [一定要住宅 IP 吗？](#一定要住宅-ip-吗)
- [我在用 Clash Verge / Mihomo Party，还能继续用吗？](#我在用-clash-verge--mihomo-party还能继续用吗)
- [出口 IP 变了，Claude 打不开了](#出口-ip-变了claude-打不开了)
- [SmartScreen 或杀毒软件提示风险](#smartscreen-或杀毒软件提示风险)
- [ExitLock 会收集我的数据吗？](#exitlock-会收集我的数据吗)
- [怎么卸载？](#怎么卸载)
- [我之前用的是 ClashGuard](#我之前用的是-clashguard)
- [怎么反馈问题？](#怎么反馈问题)

## 开着 ExitLock 上不了网怎么办？

多数情况下是代理本身出了问题（节点失效、住宅到期、客户端没开），断网保护正在按设计工作：宁可断网，也不让程序改用真实 IP。按顺序尝试：

1. 看主界面概览的提示，它会说明是哪一段出了问题（虚拟网卡、跳板、住宅……）。
2. 使用 Clash Verge 时，打开 Clash Verge 并等待约 1 分钟。
3. 在主界面关闭「断网保护」开关，或者暂停保护 5 分钟到 2 小时（到时自动恢复）。
4. 托盘程序打不开时，双击桌面上的「ExitLock 恢复网络」，在管理员确认中选择「是」。
5. 以上都不行时，按 [断网急救](emergency.md) 的手动步骤操作。

## ToDesk、Steam、某个游戏用不了

两种可能：

- **程序需要直接联网。** 断网保护会拦截所有绕过代理的连接。在概览的「直连程序」卡片中添加它的 `.exe`，它就会绕过代理、用真实 IP 联网，其他程序仍受保护。程序如果通过单独的更新程序或服务联网，那些进程也要分别添加。
- **程序需要海外 UDP。** 住宅 SOCKS5 只支持 TCP，去海外的 UDP 一律拒绝，所以海外游戏、语音和视频通话等功能用不了。这是设计上的取舍，不是故障；国内的 UDP 不受影响，浏览器会自动改用 TCP。

## 国内网站会不会变慢？

不会。国内网站按规则直连，走的是你本地的宽带，看到的也是你本地的 IP；只有海外流量经过代理出口。

## 一定要住宅 IP 吗？

不一定。部署时可以选三种连接方式：

- **链式代理**（推荐）：本机 → 跳板 → 住宅 SOCKS5 → 网站，网站看到住宅 IP。
- **直连**：本机 → 跳板 → 网站，网站看到跳板的 IP（一般是机房 IP）。
- **只用住宅**：本机 → 住宅 SOCKS5 → 网站，配置最简单，但 SOCKS5 不加密。

暂时没有住宅代理时，可以先用直连完成部署，之后在「管理节点」里添加住宅，即可改为链式代理，不用重新部署。断网保护、DNS 和分流规则在三种方式下完全相同。

## 我在用 Clash Verge / Mihomo Party，还能继续用吗？

可以。部署向导的第一步选择代理内核：

- **内置内核**：不需要安装其他代理软件。
- **Clash Verge Rev**：ExitLock 把分流配置写入 Clash Verge，由它运行内核。
- **其他客户端**（Mihomo Party、FlClash、Clash Nyanpasu 等）：节点和规则仍在原客户端里管理，ExitLock 只负责断网保护和出口检查。

部署前请退出 v2rayN 等不用的代理软件，两个虚拟网卡会互相冲突。

## 出口 IP 变了，Claude 打不开了

这是「出口 IP 变化后暂停 AI 服务」在起作用：海外出口变成一个没确认过的 IP 时（住宅服务商换了 IP，或者你切换了住宅），ExitLock 只拒绝 Claude、ChatGPT、Gemini 的连接，其他网站照常。在概览核对新 IP 的类型和评分，没问题就点「确认使用此 IP」。确认过的 IP 以后不会再暂停。这个功能可以在「设置」中关闭，也可以单独关闭某个服务。

## SmartScreen 或杀毒软件提示风险

ExitLock 的 exe 目前没有代码签名（需要购买证书），而且它会以管理员身份运行脚本、修改网络过滤规则，这些都容易引起 SmartScreen 或安全软件的警惕。可以这样确认你下载的是原版：

- 只从本仓库的 [Releases](https://github.com/liuyun-c/ExitLock-Windows/releases) 下载。发布包由 GitHub Actions 从对应版本的源码自动构建。
- 应用内更新会核对发布者的签名（每个发布包附带 `.sig` 文件），签名不符的版本不会安装。
- 全部源码公开，可以按 README 的「从源码构建」自己编译。

SmartScreen 提示时选择「更多信息 → 仍要运行」。安全软件拦截了管理员确认或脚本时，把 ExitLock 的程序文件夹加入它的信任列表。

## ExitLock 会收集我的数据吗？

不会。ExitLock 没有统计或遥测，也没有自己的服务器。它会访问一些第三方服务来检查出口 IP、DNS 和 WebRTC，例如 Cloudflare、ipip.net、STUN 服务器，以及 GitHub（检查更新）。这些请求都经过代理发出，对方只能看到你的出口 IP。完整列表见 README 的「检测项目与隐私」。日志和记录只保存在本机。

## 怎么卸载？

1. 主界面「设置 → 恢复到部署前」：删除断网保护的过滤规则和计划任务，停止并移除内置内核，把部署时改过的设置还原。原来使用 v2rayN 的会切换回 v2rayN。
2. 退出 ExitLock，删除程序文件夹、`%APPDATA%\ExitLock`（日志和记录）、`C:\ProgramData\ExitLock`（内置内核的节点配置，含账号密码，恢复时特意保留）和 `C:\Program Files\ExitLock`（剩下的日志）。

托盘程序打不开时，可以在管理员 PowerShell 中运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\ExitLock\restore.ps1"
```

## 我之前用的是 ClashGuard

ExitLock 0.13 之前叫 ClashGuard。下载新版并运行，它会询问是否接管旧版的安装：节点、直连程序、设置和记录都会保留，不需要重新部署。详见 README 的[从 ClashGuard 升级](../README.md#从-clashguard-升级)。

## 怎么反馈问题？

在 [GitHub Issues](https://github.com/liuyun-c/ExitLock-Windows/issues/new/choose) 选择「问题反馈」，按模板填写，并附上诊断包（主界面「遇到问题 → 导出诊断包」）。

诊断包不含节点配置：密码、节点地址和用户名都已替换，公网 IP 只保留前两段。上传前可以自己解压检查。请不要在 Issue 中贴出节点链接、订阅地址或住宅账号。
