// YesPlayMusic 插件：把播放状态实时同步到 Steam 状态。
//
// 桥接模式参考 ypm-plugin-taskbar-lyrics：
//   ① 插件自己拉起内置的桥接程序（bridge/ypm-steam-bridge.exe --hidden），随插件启停、崩溃自动重启；
//   ② 通过本机回环 HTTP（127.0.0.1:47824）POST newline-delimited JSON 把状态喂给它；
//   ③ Steam 的连接、登录与状态推送全部由桥接程序完成（插件沙箱不能直连 Steam）。
//
// 宿主事件：playback({ track, playing, position }) —— 换歌/播放/暂停/拖进度/停止 都会触发。
// 插件还读取 host.player.current() 快照，用于"插件/桥接刚启动、歌已经在放"时补发一次。

const BASE = "http://127.0.0.1:47824";
const HTTP = BASE + "/status";
const BRIDGE_EXE = "bridge/ypm-steam-bridge.exe";

// 本次插件加载的唯一标识。桥接（含它启动的临时副本）通过 /instance 原样带回，
// 插件据此判断"端口上在服务的桥接是不是自己拉起的那个"。
const INSTANCE = "ypm-" + Date.now().toString(36) + "-" + Math.random().toString(36).slice(2, 10);

let proc = null;        // host.spawn 返回的桥接进程
let procDead = false;   // 桥接退出过（区分"没启动"和"崩了"）
let linked = false;     // HTTP 是否可达
let spawnTries = 0;
let spawnCooldownTimer = null; // spawnTries 满后进入冷却，到期重置（不永久放弃）
let spawnToastShown = false;   // 每个冷却周期只弹一次「启动失败」提示，避免刷屏
let retryTimer = null;
let started = false;
let loginErrorNotified = false; // 「未登录原因」提示只弹一次/登录周期

// ── 歌词行跟踪 ──
// Steam 状态是静态字符串，歌词却逐行随时间变化。插件按本地时钟估算当前播放位置，
// 找到"当前歌词行"（最后一条 start<=pos 的行），行变化时推送给桥接。
let cur = { track: null, playing: false, position: 0, at: 0 }; // 最近一次播放参考（at=收到时刻）
let lyricLines = [];    // 当前歌曲的歌词行（按 start 升序）
let lyricTrackId = "";  // lyricLines 当前属于哪首歌的 id（换歌/启动时据此避免误清已加载的歌词）
let lastLyric = null;   // 上一次发送的歌词行（去重）
let lastTrackKey = "";  // 上一次的歌曲标识（换歌时重置歌词状态）

function lyricMode() { return host.setting("lyricMode") === "on"; } // 「开」=on，默认 "" = 关
function keyOfTrack(t) {
  return t ? String(t.id ?? "") + "|" + String(t.name ?? "") : "";
}
function trackKey() { return keyOfTrack(cur.track); }
function estPos() {
  return cur.playing ? cur.position + (Date.now() - cur.at) : cur.position;
}
function activeLyric() {
  const n = lyricLines.length;
  if (!n) return "";
  const pos = estPos();
  // 二分找"最后一条 start <= pos"的行（lyricLines 已按 start 升序）
  let lo = 0, hi = n - 1, idx = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if ((lyricLines[mid].start ?? 0) <= pos) { idx = mid; lo = mid + 1; }
    else hi = mid - 1;
  }
  return idx >= 0 ? (lyricLines[idx].text || "") : "";
}
function setLyrics(snapshot) {
  const lines = snapshot?.lyrics?.lines;
  lyricLines = Array.isArray(lines) ? lines.slice().sort((a, b) => (a.start ?? 0) - (b.start ?? 0)) : [];
  // 记录这批歌词属于哪首歌的 id：优先用快照自带的 track，否则用当前播放的曲目
  // （只比 id，避免快照 track 缺 name 等字段导致误判；换歌/启动时据此避免误清刚加载好的歌词）
  const st = snapshot?.track;
  lyricTrackId = String((st && st.id != null) ? st.id : (cur.track && cur.track.id != null) ? cur.track.id : "");
}

// 把播放状态整理成桥接程序认识的紧凑状态对象
// ── 无意义歌词（纯音乐 / 暂无歌词等占位文本）──
// YPM 对无歌词、纯音乐曲目常返回「纯音乐请欣赏」「暂无歌词」等占位行。把它们当成真歌词推给
// Steam 毫无意义（好友列表显示「纯音乐请欣赏」而不是歌名）。识别后视为「无歌词」，让状态
// 退回歌曲模板（歌名/歌手）。
const MEANINGLESS_LYRICS = new Set([
  "纯音乐请欣赏", "纯音乐", "请欣赏", "暂无歌词", "无歌词", "纯音乐无歌词", "纯音乐无词",
  "未找到歌词", "暂无", "纯音乐请欣赏暂无歌词", "暂无歌词纯音乐", "请欣赏纯音乐",
  "纯音乐请欣赏无歌词", "无歌词纯音乐请欣赏", "纯音乐请欣赏（无歌词）", "纯音乐无歌词请欣赏",
  "（纯音乐）", "（暂无歌词）", "[纯音乐]", "[暂无歌词]", "【纯音乐】", "【暂无歌词】",
  "前奏", "间奏", "尾奏", "[前奏]", "[间奏]", "[尾奏]", "（间奏）", "（前奏）", "（尾奏）",
  "instrumental", "no lyrics", "nolyrics", "nolryics", "instrumental music",
]);

// 版权/制作信息行：以「编曲:」「制作人：」「作词:」「混音:」等标签开头（整行都是这类元数据）。
// 常见于歌词末尾的 credit，如「编曲:xxx 制作人:xxx」。
const CREDIT_LINE = /^\s*(?:\[\d{1,2}:\d{2}(?:\.\d+)?\]\s*)?(?:编曲|作词|作曲|制作人|制作|混音|母带|监制|统筹|企划|文案|发行|出品|录音|和声|和声编写|吉他|贝斯|鼓手|鼓|键盘|钢琴|弦乐|小提琴|大提琴|长笛|萨克斯|编舞|导演|摄影|美术|造型|出品人|总监|总策划|版权|原唱|翻唱|词|曲|op|sp|isrc|arranger|producer|lyricist|lyrics|composer|music|mixing|mix|mastering|recorded|recording|guitar|bass|drums|drum|keyboard|piano|violin|viola|cello|strings)\s*[:：]/i;

function isMeaninglessLyric(line) {
  const s = (line || "").trim();
  if (!s) return true; // 空 = 无歌词
  if (CREDIT_LINE.test(s)) return true; // 编曲/制作人等信息行
  // 归一化：去空白/标点/括号/引号（便于匹配各种写法），英文转小写
  const n = s.toLowerCase().replace(/[\s（）()\[\]【】.,，。!！?？:：;；·\-—–_~…"“”'‘’]+/g, "");
  if (!n) return true;
  if (MEANINGLESS_LYRICS.has(n)) return true;
  if (n.includes("暂无歌词") || n.includes("未找到歌词")) return true;
  if (n.includes("纯音乐") && n.length <= 8) return true; // 短且含「纯音乐」→ 占位（"纯音乐请欣赏"等）
  return false;
}

function toState({ track, playing, position } = {}, lyric = null) {
  const custom = host.setting("statusFormat");
  const on = lyricMode();
  // 歌词模式：有意义歌词行 → 用 {lyric} 模板（用户模板里若含 {lyric} 则用它的）；
  // 无歌词 / 占位歌词（纯音乐、暂无歌词等）→ 退回歌曲模板
  const hasLyric = on && isMeaninglessLyric(lyric) === false;
  const state = {
    type: "status",
    playing: playing === true,
    track: null,
    positionMs: Number(position) || 0,
    format: hasLyric ? (custom.includes("{lyric}") ? custom : "{lyric}") : custom,
    lyric: hasLyric ? lyric : null,
    // 设置项为 select：「开」= ""（含未设置，即默认开），「关」= "off"（与 taskbar-lyrics 一致）
    clearOnPause: host.setting("clearOnPause") !== "off",
    pauseWhenRealGame: host.setting("pauseWhenRealGame") !== "off",
    updateMode: host.setting("updateMode") === "clearSet" ? "clearSet" : "direct",
  };
  if (track) {
    const artist = (track.artists ?? [])
      .map((a) => a?.name ?? "")
      .filter(Boolean)
      .join(", ");
    state.track = {
      name: track.name ?? "",
      artist,
      album: track.album?.name ?? "",
      durationMs: Number(track.duration) || 0,
    };
  }
  return state;
}

// 端口上是否已有桥接在跑（HTTP 根路径任意请求返回 200 即算在跑）。
async function bridgeAlive() {
  try {
    const r = await fetch(BASE, { method: "GET" });
    return r.ok;
  } catch {
    return false;
  }
}

// 端口上桥接的实例标识；不是新版本桥接（或请求失败）时返回 ""。
async function bridgeInstance() {
  try {
    const r = await fetch(BASE + "/instance", { method: "GET" });
    if (!r.ok) return "";
    const j = await r.json().catch(() => null);
    return (j && typeof j.instance === "string") ? j.instance : "";
  } catch {
    return "";
  }
}

// 请旧桥接实例退出。老版本桥接没有 /exit（会把任何请求都答成 200），
// 所以不能只看返回码，要再探测一次端口是否真的空了来判断它是否支持。
async function requestExitAndAwait(maxMs = 2500) {
  try {
    await fetch(BASE + "/exit", { method: "POST" });
  } catch {
    // 连接被重置（旧实例正在退出）：视为已退出
    return true;
  }
  const start = Date.now();
  while (Date.now() - start < maxMs) {
    await sleep(300);
    if (!(await bridgeAlive())) return true;
  }
  return false;
}

async function ensureProc() {
  if (proc) return true;
  if (spawnTries >= 3) {
    // 失败过多：不永久放弃。进入 30s 冷却后重置重试计数，避免「重载插件前永不重试」。
    // 场景：杀毒扫描/瞬时文件锁导致 host.spawn 抛错，冷却后会自动恢复，无需重载插件。
    if (spawnCooldownTimer == null) {
      spawnCooldownTimer = setTimeout(() => {
        spawnCooldownTimer = null;
        spawnTries = 0;
        spawnToastShown = false; // 下一轮允许再提示一次
        ensureRetry();           // 若当前没有重试循环，主动触发一次
      }, 30000);
    }
    return false;
  }

  // 端口上可能已有桥接在服务（上次插件重载后残留 / 手动运行过 exe / 旧版桥接没被杀掉）。
  // 关键：不能直接复用。复用的进程不在当前宿主（YPM）的进程表里，插件更新/重载时宿主杀不到它，
  // 运行中的 exe 会一直锁住插件目录，导致 YPM 更新时无法改名/删除插件目录 → 报「安装失败」。
  // 正确做法：让旧实例退出（/exit），由本实例自己拉起，让宿主始终认识并管理这个进程。
  if (await bridgeAlive()) {
    const cur = await bridgeInstance();
    if (cur === INSTANCE) {
      // 已经是我们拉的（例如桥接进程崩了被宿主重启后端口上还是同一个实例）
      linked = true;
      procDead = false;
      return true;
    }
    spawnTries = 0;
    if (await requestExitAndAwait()) {
      // 旧实例已退出，落到下面正常拉起
    } else {
      // 旧实例不支持 /exit（老版本 exe）：退而求其次复用，保证功能可用
      linked = true;
      procDead = false;
      return true;
    }
  }

  spawnTries++;
  try {
    // --parent-pid：YesPlayMusic 的进程号（host.pid）。桥接发现宿主退出就自己结束，
    //   避免 YPM 崩溃后留下孤儿进程锁住 exe（会挡住更新/卸载）。
    // --data-dir：桥接的令牌/配置存到插件数据目录（卸载插件时 YPM 会自动删掉整个目录，不留残留）。
    // --instance：本插件加载的标识，桥接经 /instance 带回，供插件判断进程归属。
    proc = await host.spawn(BRIDGE_EXE, [
      "--hidden",
      "--parent-pid", String(host.pid),
      "--data-dir", host.dataDir + "/bridge",
      "--instance", INSTANCE,
    ]);
  } catch (e) {
    proc = null;
    if (!spawnToastShown) {
      spawnToastShown = true; // 每个冷却周期只提示一次，避免失败时反复刷 toast
      host.ui.toast("Steam 桥接启动失败：请①在插件菜单勾选「允许运行本机程序」；②若用的是 lite 版，需安装 .NET 8 运行时（或改用 full 版）");
    }
    return false;
  }
  // 桥接退出（或崩溃）：清空状态，稍后重试拉起
  proc
    .wait()
    .then((code) => {
      const p = proc;
      proc = null;
      procDead = true;
      linked = false;
      // 进程很快非零退出（例如 lite 版缺 .NET 8 运行时）：给一次明确提示
      try {
        const errText = (p && p.errorOutput && p.errorOutput()) || "";
        if (code !== 0 && /\.NET|hostfxr|You must install|framework/i.test(errText)) {
          host.ui.toast("桥接需要 .NET 8 运行时：请安装 .NET 8，或改用 full 版（无需 .NET）");
        }
      } catch {
        /* 忽略 */
      }
      ensureRetry();
    })
    .catch(() => {});
  return true;
}

async function send(state) {
  // 不在这里去重：桥接端已有去重（同文本不重推），且若在此去重，
  // 一旦 POST 失败或桥接重启，重试/重推会被 lastJson 挡住，永远发不出去。
  // 本机回环 POST 很便宜，交给桥接端去重最稳（与参考插件一致）。
  try {
    const r = await fetch(HTTP, { method: "POST", body: JSON.stringify(state) + "\n" });
    if (!r.ok) throw new Error("http " + r.status);
    linked = true;
    return true;
  } catch (e) {
    linked = false;
    ensureRetry();
    return false;
  }
}

// 拉最新快照（播放 + 歌词），更新本地参考，不发送。
async function refresh() {
  if (!(await ensureProc())) return false;
  try {
    const st = await host.player.current();
    if (st) cur = { track: st.track ?? null, playing: st.playing === true, position: Number(st.position) || 0, at: Date.now() };
    try { setLyrics(await host.player.lyrics()); } catch { /* 无歌词权限/没在放 */ }
  } catch {
    // 没在放、或权限缺失：忽略
  }
  return linked;
}

// 拉起桥接并补发一次当前状态（若正在放歌）
async function pump() {
  const ok = await refresh();
  await sendCurrent();
  return ok;
}

// 按当前播放状态发送到桥接；歌词模式下只在歌词行变化时才发（其余交给桥接端去重）。
async function sendCurrent() {
  const on = lyricMode();
  const key = trackKey();
  if (key !== lastTrackKey) {
    lastTrackKey = key;
    lastLyric = null;
    // 只有"已记录的歌词属于另一首歌"才清空；启动时歌词可能刚被 refresh() 填好
    // （lyricTrackId 已等于当前曲目 id），绝不能清掉，否则 lyricsChanged 不会再触发 → 歌词永远为空
    const curId = cur.track && cur.track.id != null ? String(cur.track.id) : "";
    if (lyricTrackId && lyricTrackId !== curId) lyricLines = [];
  }
  if (on && cur.playing && key) {
    const ly = activeLyric();
    if (ly === lastLyric) return; // 没变（含都为空），不发
    lastLyric = ly;
    await send(toState({ track: cur.track, playing: cur.playing, position: estPos() }, ly));
  } else {
    lastLyric = null;
    await send(toState({ track: cur.track, playing: cur.playing, position: estPos() }));
  }
}

function ensureRetry() {
  if (retryTimer != null) return;
  retryTimer = setInterval(async () => {
    if (linked) {
      clearInterval(retryTimer);
      retryTimer = null;
      return;
    }
    if (procDead) {
      procDead = false;
      spawnTries = 0;
      spawnToastShown = false;
    }
    await pump();
  }, 3000);
}

// ── 登录（插件卡片 ⋯ 菜单 →「登录」会调用 signIn；宿主启动时调用 account）──
// 扫码登录由桥接程序完成（SteamKit2），插件只负责：要二维码 → 交给 host.signInPrompt 渲染 → 轮询状态。

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const err = (code, msg) => {
  const e = new Error(msg);
  e.code = code;
  return e;
};

async function httpJson(method, path, body) {
  const r = await fetch(BASE + path, {
    method,
    body: body === undefined ? undefined : JSON.stringify(body),
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
  });
  if (!r.ok) throw err("failed", "桥接程序返回错误（HTTP " + r.status + "）");
  return r.json();
}

async function loginStatus() {
  try {
    const s = await httpJson("GET", "/login/status");
    // loginError 缺省为空串：老版本桥接可能没有这个字段，统一成字符串避免 undefined
    return { reachable: true, loginError: "", ...s };
  } catch {
    // 桥接还没起来（进程冷启动中 / HTTP 未监听）：标记不可达，调用方据此决定继续等
    return { reachable: false, loggedIn: false, loggingIn: false, accountName: "", loginError: "", qr: { state: "idle", challengeUrl: "", error: "" } };
  }
}

// 让桥接开始一次扫码登录会话；刚被拉起时 HTTP 端口还没就绪，先重试几秒。
async function postLoginQr() {
  for (let i = 0; ; i++) {
    try {
      return await httpJson("POST", "/login/qr", {});
    } catch (e) {
      if (i >= 8) throw e;
      await sleep(1000);
    }
  }
}

// 宿主启动时 / 插件加载时调用：当前是否已有登录会话。
//
// ⚠️ 时序：宿主在插件加载时就调用 account()，但桥接是懒启动的（pump 在 +200ms 才拉起，
// .NET 冷启动 + 连 Steam 还要几秒）。此时 /login/status 可能返回 loggedIn=false——
// 但那只是"还没登录完"，不是"未登录"。这里区分三种情况：
//   · 桥接不可达            → 还在冷启动，继续等；
//   · loggingIn=true        → 正在用令牌自动登录，继续等；
//   · 可达且 !loggedIn && !loggingIn → 确定未登录，立即返回 null。
export async function account() {
  if (!(await ensureProc())) return null; // 拉不起来（未授权本机程序等）→ 按未登录
  // 最长等 45s：桥接冷启动 + WebSocket 连接（v0.3.11 起令牌登录连接窗口为 30s）+ 令牌登录。
  // 之前只等 15s，桥接在 15~30s 之间登录成功时 account() 已提前返回 null，导致界面显示"未登录"
  // 但 Steam 状态栏其实已推上（YPM 的账号状态是一次性缓存的，不会自动刷新）。
  // 只有"正在登录 / 桥接未就绪"才会等这么久；确定未登录时立即返回，不会无故挂起。
  const deadline = Date.now() + 45000;
  for (;;) {
    const s = await loginStatus();
    if (s.loggedIn) {
      loginErrorNotified = false; // 登录成功：之后若再失败可重新提示一次
      return { id: s.accountName || "steam", name: s.accountName || "Steam" };
    }
    if (s.reachable && !s.loggingIn) {
      // 桥接已就绪且明确未登录：把具体原因提示一次，而不是只让用户看到「未登录」。
      // （令牌失效 / 需要邮箱验证码 / 账号被 Steam 限制 / 无法连接 Steam 服务器 等）
      if (s.loginError && !loginErrorNotified) {
        loginErrorNotified = true;
        host.ui.toast("Steam 未登录：" + s.loginError);
      }
      return null;
    }
    if (Date.now() >= deadline) return null;
    await sleep(800);
  }
}

// 界面点「登录」时调用：宿主弹出二维码对话框，轮询直到手机扫码确认。
export async function signIn() {
  if (!(await pump())) {
    throw err("signIn", "无法启动 Steam 桥接程序，请先在插件菜单勾选「允许运行本机程序」后重新加载");
  }
  // 桥接可能已经登录（典型：断网启动 → 网络恢复后令牌自动重登成功），但宿主仍缓存着"未登录"。
  // 此时直接返回，避免白做一遍扫码登录（否则会发起一个多余的 QR 会话）。
  const cur = await loginStatus();
  if (cur.loggedIn) {
    host.ui.toast("Steam 已登录");
    return { id: cur.accountName || "steam", name: cur.accountName || "Steam" };
  }
  const start = await postLoginQr();
  if (!start.ok || !start.challengeUrl) {
    throw err("signIn", start.error || "Steam 没有返回登录二维码");
  }

  let url = start.challengeUrl;
  host.signInPrompt({ qr: url, text: "请用 Steam 手机 App 扫码，并在手机上确认" });

  const deadline = Date.now() + 10 * 60 * 1000;
  try {
    while (Date.now() < deadline) {
      await sleep(1500);
      const s = await loginStatus();
      if (s.loggedIn) {
        host.signInPrompt({ text: "登录成功" });
        return { id: s.accountName || "steam", name: s.accountName || "Steam" };
      }
      const st = (s.qr && s.qr.state) || "idle";
      if (st === "error") throw err("signIn", (s.qr && s.qr.error) || "扫码登录失败");
      if (st === "idle" || st === "connecting") continue; // 会话还没就绪，继续等
      if (st === "waiting") {
        const next = (s.qr && s.qr.challengeUrl) || url;
        if (next !== url) {
          url = next; // Steam 轮换了二维码：重渲染
          host.signInPrompt({ qr: url, text: "二维码已刷新，请重新扫码" });
        } else {
          host.signInPrompt({ qr: url, text: "请用 Steam 手机 App 扫码，并在手机上确认" });
        }
      }
    }
    throw err("signIn", "扫码登录超时，请重新点击登录");
  } finally {
    // 结束（成功/失败/超时）都关闭宿主登录对话框
    host.signInPrompt();
  }
}

// 界面点「退出登录」时调用：让桥接登出并清掉保存的会话。
export async function signOut() {
  try {
    await httpJson("POST", "/login/out", {});
  } catch {
    // 忽略：桥接可能已退出
  }
  host.ui.toast("已退出 Steam 登录");
}

// 播放状态一变就发出去。track 为 null 表示什么都没在放（桥接程序会清除状态）。
export async function playback(state) {
  const st = state ?? {};
  cur = { track: st.track ?? null, playing: st.playing === true, position: Number(st.position) || 0, at: Date.now() };
  await ensureProc();
  await sendCurrent();
}

// 歌词加载/变化时触发：更新歌词行，并立即按当前进度刷新一次状态。
export async function lyricsChanged(snapshot) {
  setLyrics(snapshot);
  await sendCurrent();
}

// 插件加载即启动链路（顶层不做网络请求，放进 setTimeout）。
setTimeout(async () => {
  if (started) return;
  started = true;
  const ok = await pump();
  if (!ok) ensureRetry();
}, 200);

// 歌词模式：每 500ms 估算当前歌词行，变化时推送（仅播放中且桥接连通，避免空转/无谓请求）。
setInterval(async () => {
  if (!lyricMode() || !cur.playing || !linked) return;
  await sendCurrent();
}, 500);

// 设置变更主动推送：YPM 没有"设置已变更"回调，只能轮询。lyricMode / statusFormat / clearOnPause /
// pauseWhenRealGame / updateMode 变了就立刻重推一次当前状态（平时只读一次比较，变化时才真正发）。
// 没有它，播放中把「状态显示歌词」关掉会卡在最后一句歌词——既不退回歌名，也不再推进。
let lastCfgSig = "";
setInterval(async () => {
  if (!linked) return;
  const sig = [host.setting("lyricMode"), host.setting("statusFormat"), host.setting("clearOnPause"), host.setting("pauseWhenRealGame"), host.setting("updateMode")].join("|");
  if (sig === lastCfgSig) return;
  lastCfgSig = sig;
  await sendCurrent();
}, 2000);
