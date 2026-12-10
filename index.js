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

let proc = null;        // host.spawn 返回的桥接进程
let procDead = false;   // 桥接退出过（区分"没启动"和"崩了"）
let linked = false;     // HTTP 是否可达
let spawnTries = 0;
let retryTimer = null;
let started = false;

// 把播放状态整理成桥接程序认识的紧凑状态对象
function toState({ track, playing, position } = {}) {
  const state = {
    type: "status",
    playing: playing === true,
    track: null,
    positionMs: Number(position) || 0,
    format: host.setting("statusFormat"),
    // 设置项为 select：「开」= ""（含未设置，即默认开），「关」= "off"（与 taskbar-lyrics 一致）
    clearOnPause: host.setting("clearOnPause") !== "off",
    pauseWhenRealGame: host.setting("pauseWhenRealGame") !== "off",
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

async function ensureProc() {
  // 先探测是否已有桥接在服务（例如上次插件重载后残留的进程）——有就直接复用，
  // 避免重复拉起导致第二个进程因端口冲突而失效。
  try {
    const r = await fetch(BASE, { method: "GET" });
    if (r.ok) {
      linked = true;
      procDead = false;
      return true;
    }
  } catch {
    // 还没有桥接在服务，继续走拉起
  }
  if (proc) return true;
  if (spawnTries >= 3) return false;
  spawnTries++;
  try {
    // --parent-pid：YesPlayMusic 的进程号（host.pid）。桥接发现宿主退出就自己结束，
    //   避免 YPM 崩溃后留下孤儿进程锁住 exe（会挡住更新/卸载）。
    // --data-dir：桥接的令牌/配置存到插件数据目录（卸载插件时 YPM 会自动删掉整个目录，不留残留）。
    proc = await host.spawn(BRIDGE_EXE, [
      "--hidden",
      "--parent-pid", String(host.pid),
      "--data-dir", host.dataDir + "/bridge",
    ]);
  } catch (e) {
    proc = null;
    host.ui.toast("Steam 桥接启动失败：请在插件菜单勾选「允许运行本机程序」后重新加载");
    return false;
  }
  // 桥接退出（或崩溃）：清空状态，稍后重试拉起
  proc
    .wait()
    .then(() => {
      proc = null;
      procDead = true;
      linked = false;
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

// 拉起桥接并补发一次当前播放状态（若正在放歌）
async function pump() {
  if (!(await ensureProc())) return false;
  try {
    const st = await host.player.current();
    await send(toState({ track: st?.track ?? null, playing: st?.playing, position: st?.position }));
  } catch (e) {
    // 没在放、或权限缺失：忽略
  }
  return linked;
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
    return await httpJson("GET", "/login/status");
  } catch {
    // 桥接还没起来：按未登录处理，调用方自己决定重试
    return { loggedIn: false, accountName: "", qr: { state: "idle", challengeUrl: "", error: "" } };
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
export async function account() {
  const s = await loginStatus();
  if (!s.loggedIn) return null;
  return { id: s.accountName || "steam", name: s.accountName || "Steam" };
}

// 界面点「登录」时调用：宿主弹出二维码对话框，轮询直到手机扫码确认。
export async function signIn() {
  if (!(await pump())) {
    throw err("signIn", "无法启动 Steam 桥接程序，请先在插件菜单勾选「允许运行本机程序」后重新加载");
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
  await pump();
  await send(toState(state ?? {}));
}

// 插件加载即启动链路（顶层不做网络请求，放进 setTimeout）。
setTimeout(async () => {
  if (started) return;
  started = true;
  const ok = await pump();
  if (!ok) ensureRetry();
}, 200);
