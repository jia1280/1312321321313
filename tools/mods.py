# -*- coding: utf-8 -*-
"""枚举 ffxiv_dx11.exe 进程模块，查目标地址归属。"""
import ctypes, struct, sys
from ctypes import wintypes

k32 = ctypes.windll.kernel32
TH32CS_SNAPMODULE = 0x00000008
TH32CS_SNAPMODULE32 = 0x00000010
MAX_PATH = 260

class MODULEENTRY32(ctypes.Structure):
    _fields_ = [
        ("dwSize", wintypes.DWORD),
        ("th32ModuleID", wintypes.DWORD),
        ("th32ProcessID", wintypes.DWORD),
        ("GlblcntUsage", wintypes.DWORD),
        ("ProccntUsage", wintypes.DWORD),
        ("modBaseAddr", ctypes.c_void_p),
        ("modBaseSize", wintypes.DWORD),
        ("hModule", ctypes.c_void_p),
        ("szModule", ctypes.c_char * 256),
        ("szExePath", ctypes.c_char * MAX_PATH),
    ]

def find_pid(name="ffxiv_dx11.exe"):
    import subprocess
    o = subprocess.check_output(["tasklist", "/FO", "CSV", "/NH"], text=True, errors="ignore")
    for l in o.splitlines():
        p = l.split('","')
        if len(p) >= 2 and p[0].strip('"').lower() == name.lower():
            return int(p[1].strip('"'))
    return None

def modules(pid):
    snap = k32.CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid)
    if snap == -1:
        return []
    me = MODULEENTRY32()
    me.dwSize = ctypes.sizeof(MODULEENTRY32)
    out = []
    ok = k32.Module32First(snap, ctypes.byref(me))
    while ok:
        base = me.modBaseAddr if isinstance(me.modBaseAddr, int) else (me.modBaseAddr or 0)
        out.append((base, me.modBaseSize, me.szModule.decode('mbcs', 'replace'), me.szExePath.decode('mbcs','replace')))
        ok = k32.Module32Next(snap, ctypes.byref(me))
    k32.CloseHandle(snap)
    return out

def main():
    targets = []
    for a in sys.argv[1:]:
        targets.append(int(a, 16) if not a.lower().startswith('0x') else int(a, 16))
    pid = find_pid()
    if not pid:
        print("游戏未运行"); return
    print(f"PID={pid}")
    mods = modules(pid)
    mods.sort()
    print(f"模块数: {len(mods)}")
    for base, size, name, path in mods:
        hit = ""
        for t in targets:
            if base <= t < base + size:
                off = t - base
                hit = f"   <== 目标 0x{t:X} 命中! RVA=0x{off:X}"
        if hit or name.lower().endswith('.exe') or any(k in name.lower() for k in ('nvngx','dxgi','winmm','reshade')):
            print(f"  0x{base:X} size=0x{size:X} {name}{hit}")
    # 对每个目标单独报告
    for t in targets:
        found = None
        for base, size, name, path in mods:
            if base <= t < base + size:
                found = (name, t - base); break
        if found:
            print(f"\n目标 0x{t:X} => 模块 {found[0]}, RVA 0x{found[1]:X}")
        else:
            print(f"\n目标 0x{t:X} => 不在任何模块内(堆内存)")

if __name__ == "__main__":
    main()