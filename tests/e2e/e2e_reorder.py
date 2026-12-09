# -*- coding: utf-8 -*-
"""E2E：左栏任务列表长按后拖动排序（指针消息后台投递，不碰实体光标、不抢焦点）。
断言：长按 400ms 后拖动 → 列表顺序变 + 数据库落库；快速拖（不到长按时间）→ 顺序不变；
长按后不移动直接松开 → 顺序不变；重启后顺序保持。测试实例按 PID 精确结束，不按映像名杀。"""
import ctypes, os, sqlite3, subprocess, sys, tempfile, time
from ctypes import wintypes

sys.stdout.reconfigure(encoding="utf-8", errors="replace")
from pywinauto.uia_element_info import UIAElementInfo
from pywinauto.controls.uiawrapper import UIAWrapper

BASE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.join(BASE, "..", "..", "src", "FolderSync.App", "bin", "Release", "net8.0", "FolderSync.dll")
fail = []
user32 = ctypes.WinDLL("user32.dll", use_last_error=True)
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(1)
except Exception:
    pass

WM_MOUSEMOVE, WM_LBUTTONDOWN, WM_LBUTTONUP = 0x0200, 0x0201, 0x0202
MK_LBUTTON = 0x0001

TASKS = ["任务甲", "任务乙", "任务丙", "任务丁"]


def check(cond, name, extra=""):
    print(("PASS" if cond else "FAIL") + "  " + name + (f" ({extra})" if extra else ""), flush=True)
    if not cond:
        fail.append(name)


def find_hwnd(pid):
    found = []
    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, lp):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        buf = ctypes.create_unicode_buffer(256)
        user32.InternalGetWindowText(hwnd, buf, 256)
        if owner.value == pid and buf.value.startswith("FolderSync") and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
        return True
    user32.EnumWindows(cb, 0)
    return found[0] if found else None


def start(data_dir, offscreen=True):
    env = dict(os.environ, FS_E2E_SILENT="1", FOLDERSYNC_DATA=data_dir)
    proc = subprocess.Popen(["dotnet", EXE], env=env, creationflags=subprocess.CREATE_NO_WINDOW)
    hwnd = None
    t0 = time.time()
    while time.time() - t0 < 25 and hwnd is None:
        hwnd = find_hwnd(proc.pid)
        if hwnd is None:
            time.sleep(0.25)
    if hwnd and offscreen:
        # 屏幕外映射：布局/渲染/消息照常，桌面上不出现
        user32.SetWindowPos(hwnd, None, -30000, -30000, 0, 0, 0x0001 | 0x0040)  # NOSIZE | NOZORDER
        user32.SetWindowLongPtrW(hwnd, -20, user32.GetWindowLongPtrW(hwnd, -20) | 0x80 | 0x08000000)
    time.sleep(1.5)   # 等任务加载 + 首帧布局
    return proc, hwnd


def stop(proc):
    if proc.poll() is None:
        proc.kill()
        proc.wait(10)


def job_list(hwnd):
    w = UIAWrapper(UIAElementInfo(hwnd))
    return next((l for l in w.descendants(control_type="List") if l.window_text() == "任务列表"), None)


def fg_desc(hwnd):
    buf = ctypes.create_unicode_buffer(256)
    if hwnd:
        user32.InternalGetWindowText(hwnd, buf, 256)
    return f"{hwnd}:{buf.value}"


def is_foreground_of(pid):
    owner = wintypes.DWORD()
    hwnd = user32.GetForegroundWindow()
    if hwnd:
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
    return hwnd != 0 and owner.value == pid


def wait_rows(hwnd):
    """任务加载是异步的（启动补跑后才刷列表）：等到行数够了或超时，返回列表元素。"""
    lst, t0 = None, time.time()
    while time.time() - t0 < 15:
        lst = job_list(hwnd)
        if lst is not None and len(row_names(lst)) == len(TASKS):
            return lst
        time.sleep(0.3)
    if lst is not None:
        print("[dbg] 列表子项 = " + " | ".join(c.window_text() + f"[{c.element_info.control_type}]" for c in lst.children()), flush=True)
    return lst


def rows_by_position(lst):
    """按屏幕上下位置排好的行。无障碍树的子项顺序不随拖动更新，只认坐标。"""
    return sorted(lst.children(control_type="ListItem"), key=lambda i: i.rectangle().top)


def row_names(lst):
    # 行的无障碍名称是「任务名 · 触发方式 · 状态」，只取任务名
    return [i.window_text().split(" · ")[0] for i in rows_by_position(lst)]


def selected_name(lst):
    return next((i.window_text().split(" · ")[0] for i in rows_by_position(lst)
                 if i.iface_selection_item.CurrentIsSelected), None)


def row_centers(hwnd, lst):
    pts = []
    for i in rows_by_position(lst):
        r = i.rectangle()
        x, y = (r.left + r.right) // 2, (r.top + r.bottom) // 2
        p = wintypes.POINT(x, y)
        user32.ScreenToClient(hwnd, ctypes.byref(p))
        pts.append((p.x, p.y))
    return pts


def lp(x, y):
    return ((y & 0xFFFF) << 16) | (x & 0xFFFF)


def drag(hwnd, a, b, hold):
    """按下 a → 等 hold 秒 → 分步滑到 b → 松开。hold=0 即普通快速拖动。"""
    user32.PostMessageW(hwnd, WM_MOUSEMOVE, 0, lp(*a))
    time.sleep(0.1)
    user32.PostMessageW(hwnd, WM_LBUTTONDOWN, MK_LBUTTON, lp(*a))
    time.sleep(hold)
    for k in range(1, 11):
        x = a[0] + (b[0] - a[0]) * k // 10
        y = a[1] + (b[1] - a[1]) * k // 10
        user32.PostMessageW(hwnd, WM_MOUSEMOVE, MK_LBUTTON, lp(x, y))
        time.sleep(0.05)
    time.sleep(0.1)
    user32.PostMessageW(hwnd, WM_LBUTTONUP, 0, lp(*b))
    time.sleep(0.6)


def db_order(data_dir):
    con = sqlite3.connect(os.path.join(data_dir, "foldersync.db"))
    try:
        return [r[0] for r in con.execute("SELECT name FROM jobs ORDER BY sort_order, id")]
    finally:
        con.close()


def main():
    if not os.path.exists(EXE):
        print("E2E-DONE no-exe")
        return 2
    data_dir = tempfile.mkdtemp(prefix="fstest_reorder_")
    con = sqlite3.connect(os.path.join(data_dir, "foldersync.db"))
    # v1.7 形态的库（无 sort_order 列，其余列齐全）：顺带走一遍老库回填路径
    con.execute("CREATE TABLE jobs(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, left_path TEXT NOT NULL, "
                "right_path TEXT NOT NULL, direction INTEGER NOT NULL DEFAULT 0, trigger_type INTEGER NOT NULL DEFAULT 0, "
                "interval_seconds INTEGER NOT NULL DEFAULT 7200, debounce_seconds INTEGER NOT NULL DEFAULT 10, "
                "exclude_patterns TEXT NOT NULL DEFAULT '', auto_start INTEGER NOT NULL DEFAULT 0, "
                "enabled INTEGER NOT NULL DEFAULT 1, delete_to_recycle_bin INTEGER NOT NULL DEFAULT 1, "
                "mirror_delete INTEGER NOT NULL DEFAULT 0, strict_mirror INTEGER NOT NULL DEFAULT 0, "
                "conflict_policy INTEGER NOT NULL DEFAULT 0, version_keep_count INTEGER NOT NULL DEFAULT 0, "
                "delta_sync INTEGER NOT NULL DEFAULT 1, auto_retry INTEGER NOT NULL DEFAULT 1, "
                "move_detect INTEGER NOT NULL DEFAULT 1, copy_verify INTEGER NOT NULL DEFAULT 0, "
                "deep_verify INTEGER NOT NULL DEFAULT 0, schedule_spec TEXT, copy_workers INTEGER NOT NULL DEFAULT 2, "
                "created_at TEXT NOT NULL)")
    for n in TASKS:
        con.execute("INSERT INTO jobs(name,left_path,right_path,created_at) VALUES(?,?,?,?)",
                    (n, os.path.join(data_dir, "L", n), os.path.join(data_dir, "R", n), "2026-01-01"))
    con.commit()
    con.close()

    proc = hwnd = None
    try:
        proc, hwnd = start(data_dir)
        check(hwnd is not None, "测试实例主窗口出现")
        if hwnd is None:
            print("E2E-DONE fail-early")
            return 1
        lst = wait_rows(hwnd)
        check(lst is not None, "UIA 读到任务列表（4 行已加载）")
        if lst is None:
            print("E2E-DONE fail-early")
            return 1
        check(row_names(lst) == TASKS, "初始顺序 = 创建顺序", " ".join(row_names(lst)))
        check(db_order(data_dir) == TASKS, "老库打开时按原顺序回填", " ".join(db_order(data_dir)))

        pts = row_centers(hwnd, lst)
        check(len(pts) == 4, "UIA 读到 4 行坐标", str(pts))

        # ① 长按后拖：第 1 行 → 第 3 行位置
        drag(hwnd, pts[0], pts[2], 0.7)
        got = row_names(job_list(hwnd))
        check(got == ["任务乙", "任务丙", "任务甲", "任务丁"], "长按后拖动：列表顺序已变", " ".join(got))
        check(db_order(data_dir) == got, "长按后拖动：已落库", " ".join(db_order(data_dir)))
        check(selected_name(job_list(hwnd)) == "任务甲", "长按后拖动：选中的仍是刚拖的那项",
              str(selected_name(job_list(hwnd))))

        # ② 快速拖（不到长按时间）：不触发排序
        pts = row_centers(hwnd, job_list(hwnd))
        drag(hwnd, pts[0], pts[2], 0.0)
        got2 = row_names(job_list(hwnd))
        check(got2 == got, "未长按的快速拖动：顺序不变", " ".join(got2))
        check(db_order(data_dir) == got2, "快速拖动未写库")

        # ③ 长按但不移动：只算按住，顺序不变
        drag(hwnd, pts[3], pts[3], 0.7)
        got3 = row_names(job_list(hwnd))
        check(got3 == got, "长按不移动：顺序不变", " ".join(got3))
        check(db_order(data_dir) == got3, "长按不移动未写库")

        # ④ 往上拖：末行 → 首行位置
        drag(hwnd, pts[3], pts[0], 0.7)
        got4 = row_names(job_list(hwnd))
        check(got4 == ["任务丁", "任务乙", "任务丙", "任务甲"], "长按后往上拖：列表顺序已变", " ".join(got4))
        check(db_order(data_dir) == got4, "往上拖已落库")
        check(selected_name(job_list(hwnd)) == "任务丁", "往上拖后：选中的仍是刚拖的那项")

        # ⑤ 长按计时期间滑开（位移超过容差）：不进入拖动
        pts = row_centers(hwnd, job_list(hwnd))
        drag(hwnd, pts[1], (pts[1][0], pts[1][1] + 40), 0.0)
        got5 = row_names(job_list(hwnd))
        check(got5 == got4, "按住后立刻滑开：顺序不变", " ".join(got5))
        check(db_order(data_dir) == got5, "按住后立刻滑开未写库")

        # ⑥ 普通短按：仍是正常的点选
        drag(hwnd, pts[2], pts[2], 0.0)
        check(selected_name(job_list(hwnd)) == "任务丙", "短按仍是正常点选", str(selected_name(job_list(hwnd))))

        # 只判「前台不是测试实例的窗口」：咩咩同时在用电脑时前台本来就会变，前后全等是误报
        check(not is_foreground_of(proc.pid), "全程未抢前台", fg_desc(user32.GetForegroundWindow()))
        stop(proc)
        proc = None

        # ⑦ 重启后保持
        proc, hwnd = start(data_dir)
        got5 = row_names(wait_rows(hwnd))
        check(got5 == got4, "重启后顺序保持", " ".join(got5))
    finally:
        if proc is not None:
            stop(proc)
    print("E2E-DONE " + ("all-pass" if not fail else f"fail:{len(fail)}"), flush=True)
    return 0 if not fail else 1


if __name__ == "__main__":
    sys.exit(main())
