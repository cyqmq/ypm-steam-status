# ypm-steam-status

把 **YesPlayMusic 正在听的歌**，**实时**显示到 **Steam 好友状态**。

```
┌─────────────────────┐  playback 事件   ① host.spawn 拉起内置桥接   ┌──────────────────────┐   SteamKit2   ┌────────┐
│  YesPlayMusic 插件   │ ────────────────► ② POST 127.0.0.1:47824    │  ypm-steam-bridge.exe │ ────────────► │ Steam  │
│  index.js（自包含）  │   回环 HTTP NDJSON │  （无窗口，随插件启停）      │                      │   状态推送     │ 好友列表│
└─────────────────────┘                   └──────────────────────┘               └────────┘
```

为什么需要桥接程序：YesPlayMusic 插件跑在 QuickJS 沙箱里，**不能直连 Steam**。所以插件**自己拉起**内置的桥接程序（`bridge/ypm-steam-bridge.exe`），通过**本机回环 HTTP** 把播放状态喂给它，由桥接程序登录 Steam 并实时推送。桥接随插件启动/停止、崩溃自动重启——你只需要在 YesPlayMusic 里放歌。

> 说明：Steam 没有像 Discord 那样的 "Listening to" 状态，所以这里沿用 MuSync 的手法——用 `CMsgClientGamesPlayed` 的 `game_extra_info` 把状态文字作为"非 Steam 游戏名"推送。好友看到的是"正在玩 你的文字"。这是目前唯一能实时显示任意状态文字的途径。

---

## ⚠️ 风险警告（务必先读）

**这个插件会以第三方客户端身份登录你的 Steam 账号，可能触发 Steam 的安全风控，导致账号被标记/锁定（如提示"此帐户可能被他人登录过"），需要联系 Steam 客服人工解封。**

- 桥接程序使用 **SteamKit2**（第三方库，**非 Steam 官方客户端**）通过你的刷新令牌登录 Steam。Steam 的安全系统可能把这种"非官方客户端 + 非常用设备"的登录判定为**账号可能被盗**，从而锁定账号。
- 常见触发因素：用非官方客户端登录、设备名（`ypm-steam-bridge`）与常用设备不同、短时间内多次登录/重连等。
- **一旦被锁定**，通常需在 Steam 客服提交工单，说明"这是我自己的工具"，并提供佐证，由客服人工解封（可能耗时数天到数周，且**不一定成功**）。

**建议：**

- **不要在主号 / 有价值的账号上使用**；建议用**小号**（专门用于此插件的账号）测试和使用。
- 如果你无法接受账号被锁定的风险，请**不要使用本插件**。
- 登录越少越安全：避免频繁重启 YesPlayMusic（每次启动都会触发一次登录/重连）。

> 本项目作者不对因使用本插件导致的任何账号异常负责，请自行评估风险。

---

## 目录结构

> 仓库根 = 插件根：`plugin.json` 就在根目录，所以 `github.com/cyqmq/ypm-steam-status` 可以直接被 YesPlayMusic 安装。

```
ypm-steam-status/               # 仓库根 = 插件根
├── plugin.json                 # 清单：权限(network/process/player) + 设置
├── index.js                    # 拉起桥接 + POST 状态（host.spawn / host.player / playback）
├── bridge/
│   └── ypm-steam-bridge.exe    # 内置桥接程序（发布产物，约 36 MB）
├── src/                        # 桥接程序源码（C# / .NET + SteamKit2）
│   ├── ypm-steam-bridge.csproj
│   ├── Program.cs              # 入口：--hidden / --login / 手动模式
│   ├── SteamSession.cs         # Steam 连接/登录/重连/状态推送
│   ├── StatusService.cs        # 状态合成与去重推送
│   ├── HttpServer.cs           # 回环 HTTP 监听（插件 POST 到这里）
│   ├── MessageServer.cs        # 命名管道（保留，供手动联调）
│   ├── StatusFormatter.cs      # 模板替换 + 截断
│   └── Config.cs               # 配置 + 令牌 DPAPI 加密
├── dev/send-test.ps1           # 联调：POST 一条假状态到桥接
├── LICENSE
└── README.md
```

---

## 需求

- **YesPlayMusic 3.1.0+**（用到 `playback`、`host.spawn`、`host.player`、`host.ui`）
- **.NET 8 SDK**（仅构建时需要；发布产物是自包含的，运行不需要）
- Windows 10/11；macOS/Linux 的桥接可用（Unix 域套接字，但插件内置的 `--hidden` + HTTP 路径以 Windows 为主）
- 一个愿意用来登录 Steam 的账号

---

## 一、构建 / 发布桥接程序

```powershell
cd src
dotnet build -c Release                                  # 编译检查
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o ..\publish
```

产物：`publish\ypm-steam-bridge.exe`（约 36 MB，单文件、自包含，运行无需 .NET）。
把它拷到仓库根的 `bridge\ypm-steam-bridge.exe`，仓库根就是一个完整的可安装插件。

> 依赖 SteamKit2 **3.5.0**（3.5.1 只有 alpha，请勿引用）+ QRCoder **1.6.0**（生成扫码登录的二维码，纯托管）。

---

## 二、登录（保存 Steam 令牌，之后免登录）

**首选：在 YesPlayMusic 界面里登录**（不需要碰命令行）

1. 打开 YesPlayMusic → **设置 → 插件 → Steam 状态** 卡片 → 点卡片右侧的 **⋯ 菜单 →「登录」**；
2. YesPlayMusic 会弹出登录对话框，里面直接显示**二维码**；
3. 打开**手机 Steam App** → 顶部菜单/头像 → **「扫码登录」(Scan QR code)** → 对着屏幕上 YesPlayMusic 里的二维码扫一下 → 在手机上**确认登录**；
4. 登录成功，二维码消失，⋯ 菜单变成「退出登录」。

桥接程序会在后台自动完成登录，并把刷新令牌加密存到**插件数据目录** `%APPDATA%\YesPlayMusic\plugin-data\cyqmq.steam-status\bridge\config.json`（Windows 用 DPAPI 加密）。**卸载插件时该目录会被自动删除，不会残留登录令牌。**之后插件自动拉起桥接并免登录，无需再操作。

> 前提：插件已经**勾选「允许运行本机程序」**（否则登录时会提示）。`⋯ 菜单 → 登录` 这个入口，只要插件导出了 `signIn`/`account`/`signOut` 就会出现——和是不是音乐来源无关。

**备选：命令行一次性登录**（与界面登录等价）

```powershell
.\bridge\ypm-steam-bridge.exe --login
```

同样支持**手机扫码登录（推荐，默认）**和**账号密码登录**；扫码时会弹出一张二维码图片（终端里也会打印一份 ASCII 二维码兜底）。

---

## 三、安装插件到 YesPlayMusic

> **先说体积**：本插件的发布包约 **31 MB**，因为它把桥接程序 `bridge/ypm-steam-bridge.exe`（自包含 .NET 运行时，**约 36 MB**，装了就不用另装 .NET）一起打包进去了。这不是插件代码，是 .NET 运行时。
>
> 所以**装得快慢取决于网络，不取决于插件本身**。下面两种方式都能装，按你的网络选：

### 方式 A（推荐，最稳）：用 Releases 里的 zip 本地安装

YPM 的"从仓库安装"是**由 YPM 自己下载整个发布包**，网络不好时这一步会**长时间卡在「读取中」**（看起来像死了，其实是在慢慢下）。改用本地安装就绕开它：

1. 浏览器打开 <https://github.com/cyqmq/ypm-steam-status/releases/latest>，下载里面的 `ypm-steam-status-vX.Y.Z.zip`（浏览器有自己的进度条，能看清有没有在动）；
2. 打开 YesPlayMusic → **设置 → 插件 →「安装插件」** → 选择 **从本地 `.zip` 安装**（或"安装本地插件"）→ 选中刚才下载的 zip；
3. **首次**：在插件卡片 ⋯ 菜单里勾选 **「允许运行本机程序」**（`host.spawn` 需要这个授权），再重新加载一次；
4. （可选）在 插件设置 里填 **状态模板**。

更新也一样：下载新版本的 zip，再用本地安装（已装的会是「替换」，设置和登录令牌保留）。

### 方式 B：从 GitHub 仓库地址直装（一键，但慢网络会久）

1. 打开 YesPlayMusic → **设置 → 插件 →「安装插件」**；
2. 粘贴仓库地址 `github.com/cyqmq/ypm-steam-status`（或 `https://github.com/cyqmq/ypm-steam-status`）→ **安装**；
3. 装完同样记得勾选 **「允许运行本机程序」**（见方式 A 第 3 步）。

> **⚠️ 直装为什么会"卡"：** YPM 走 `api.github.com` 取到最新发布后，会**下载那个 ~31 MB 的 zip**。国内直连 GitHub 的下载 CDN 常常只有 **几十 KB/s**，31 MB 可能要**几十分钟**，而 YPM 这一步只显示「读取中」、没有进度条——**看着像卡死，其实是在下**。
>
> **判断/解决：** 如果「读取中」卡了超过一两分钟不动，**别干等**，换回**方式 A**（浏览器下载 zip，能看到进度）。netease 那种纯 JS 插件只有几十 KB，所以它秒装不卡；本插件带 36 MB 的桥接程序，天生就大。

### 方式 C：本地文件夹安装（开发者）

1. 打开 YesPlayMusic → **设置 → 插件 →「打开插件目录」**；
2. 把本仓库根文件夹**整个复制**到 `plugins/cyqmq.steam-status/`（含 `bridge\ypm-steam-bridge.exe`）；
3. 回到设置 → 插件 → **「重新加载」**；首次记得按方式 A 第 3 步勾选「允许运行本机程序」。

> 本插件只导出 `playback`（不做音乐来源），所以**不会出现在「音乐来源」里**，这是正常的。

---

## 四、使用

1. 先跑过 `--login`（或直接在插件 ⋯ 菜单里「登录」，见上，一次即可）；
2. 在 YesPlayMusic 里放一首歌；
3. 好友列表里你的状态实时变成配置的文字（如 `正在听：稻香 - 周杰伦`）。

插件加载时自动拉起桥接；关掉 YesPlayMusic 时桥接随之结束。若桥接崩溃会自动重启（每 3 秒重试）。

### 显示歌词（可选）

默认状态显示"正在听：歌名 - 歌手"。要改成**显示当前歌词行**：

1. 插件设置 → **「状态显示歌词」→ 开**；
2. 放歌时，Steam 状态会**实时显示当前歌词行**（每行变化就更新）；没有歌词的歌曲自动退回"正在听：..."。

原理：Steam 状态是静态文本，插件按本地时钟估算播放进度，算出当前歌词行并推送给桥接（每 500ms 检查一次，仅在行变化时更新，不会频繁刷）。状态模板里也可用 `{lyric}` 占位符自由组合，如 `{lyric} · {song}`。

---

## 配置

`config.json`（插件模式在 `%APPDATA%\YesPlayMusic\plugin-data\cyqmq.steam-status\bridge\config.json`；命令行独立运行 `%LocalAppData%\ypm-steam-bridge\config.json`）：

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `SteamUsername` | `""` | 登录账号（`--login` 自动保存） |
| `EncryptedRefreshToken` | `""` | 加密的刷新令牌（`--login` 自动保存） |
| `Template` | `"正在听：{song} - {artist}"` | 状态模板；支持 `{song}` `{artist}` `{album}` `{sep}` |
| `ClearOnPause` | `true` | 暂停时清掉状态；`false` 则暂停时仍显示歌名 |
| `PauseWhenRealGame` | `true` | 本账号在玩真实 Steam 游戏时暂停推送（不覆盖游戏状态） |

> 状态文字按 UTF-8 最多 128 字节（Steam 限制），超长自动截断；控制字符会被清洗。
> 插件设置里的「状态模板」若填了，会**覆盖**桥接程序的 `Template`。

---

## 更新 / 卸载（自动处理，无需手动）

- **更新插件**：桥接程序随插件目录一起更新。更新前 YesPlayMusic 会停止插件（桥接子进程随之结束），替换 `bridge/ypm-steam-bridge.exe` 后重新拉起新版。令牌存在**插件数据目录**，更新不会丢登录。
- **卸载插件**：整个插件目录被删除，`bridge/ypm-steam-bridge.exe` 一并删除；令牌随插件数据目录 `%APPDATA%\YesPlayMusic\plugin-data\cyqmq.steam-status\` 一起删除，**不会残留**。
- **YPM 崩溃后**：桥接内置**父进程看门狗**（插件传 `--parent-pid`），发现 YesPlayMusic 退出就自动结束，不会留下孤儿进程锁住 exe（那会挡住更新/卸载）。

---

## 联调（不登录 Steam 也能测）

先跑 `.\bridge\ypm-steam-bridge.exe`（或 `--hidden`），再：

```powershell
.\dev\send-test.ps1          # POST 一条假状态（稻香），桥接日志应显示「HTTP 监听」且无解析错误
.\dev\send-test.ps1 -Clear   # 发空状态
```

桥接日志在 `%LocalAppData%\ypm-steam-bridge\bridge.log`（无窗口模式也落盘）。

---

## 安全与注意

- 桥接程序用 **SteamKit2 直连 Steam 网络**登录你的账号，属于**第三方登录**。请只运行你自己构建的 exe；刷新令牌在 Windows 上用 DPAPI 加密后落盘。
- 发布文件**未做代码签名**，系统可能提示"未知发布者"，属正常。
- 插件能**启动本机程序**（`host.spawn`），所以必须只在"允许运行本机程序"勾选后使用——只装你信任的插件。
- 推送的"状态"本质是**伪装成非 Steam 游戏名**，所以好友看到的是"正在玩"，而不是 Discord 那种 "Listening to"。这是 Steam 的协议限制。
- 暂停时默认清状态；正在玩真实 Steam 游戏时自动让位，不覆盖你的游戏状态。
- 不提供进度条实时更新：`playback` 事件只在状态变化时触发，不是逐秒流，所以没有实时进度。

---

## License

MIT
