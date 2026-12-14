# -*- coding: utf-8 -*-
"""只读扫描 ffxiv_dx11.exe 进程内存，找"缓慢变化的 float"(DRS 动态系数候选)。
不写任何内存，不影响游戏。间隔采样对比，找出值在 0.3~1.0 且缓慢变化的 float。
用法: python scan_memory.py [sample_interval_sec]
"""
import ctypes, struct, sys, time
from ctypes import wintypes

kernel32 = ctypes.windll.kernel32

PROCESS_QUERY_INFORMATION = 0x0400
PROCESS_VM_READ = 0x0010
MEM_COMMIT = 0x1000
MEM_PRIVATE = 0x20000
PAGE_READABLE = {0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80}  # PAGE_READONLY etc

class MEMORY_BASIC_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BaseAddress", ctypes.c_void_p),
        ("AllocationBase", ctypes.c_void_p),
        ("AllocationProtect", wintypes.DWORD),
        ("RegionSize", ctypes.c_size_t),
        ("State", wintypes.DWORD),
        ("Protect", wintypes.DWORD),
        ("Type", wintypes.DWORD),
    ]

def find_pid(name=b"ffxiv_dx11.exe"):
    import subprocess
    out = subprocess.check_output(["tasklist", "/FO", "CSV", "/NH"], text=True, errors="ignore")
    for line in out.splitlines():
        parts = line.split('","')
        if len(parts) >= 2 and parts[0].strip('"').lower() == name.decode().lower():
            return int(parts[1].strip('"'))
    return None

def regions(hproc):
    addr = 0
    mbi = MEMORY_BASIC_INFORMATION()
    while addr < 0x7FFFFFFFFFFF:
        r = kernel32.VirtualQueryEx(hproc, ctypes.c_void_p(addr), ctypes.byref(mbi), ctypes.sizeof(mbi))
        if not r: break
        if mbi.State == MEM_COMMIT and mbi.Protect in PAGE_READABLE and mbi.RegionSize > 0:
            yield mbi.BaseAddress, mbi.RegionSize
        nxt = mbi.BaseAddress + mbi.RegionSize
        if nxt <= addr: break
        addr = nxt

def read_mem(hproc, base, size):
    buf = (ctypes.c_ubyte * size)()
    got = ctypes.c_size_t(0)
    ok = kernel32.ReadProcessMemory(hproc, ctypes.c_void_p(base), buf, size, ctypes.byref(got))
    if not ok: return None
    return bytes(buf[:got.value])

def main():
    interval = float(sys.argv[1]) if len(sys.argv) > 1 else 2.0
    pid = find_pid()
    if not pid:
        print("游戏未运行"); return
    print(f"PID={pid}")
    hproc = kernel32.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, pid)
    if not hproc:
        print("OpenProcess 失败"); return

    # 第一次采样：记录所有 0.3~1.0 的 float 及其地址
    print("第一次采样...")
    sample1 = {}
    total_regions = 0
    for base, size in regions(hproc):
        total_regions += 1
        # 限制单区域扫描大小，避免过大
        scan_size = min(size, 256*1024*1024)
        data = read_mem(hproc, base, scan_size)
        if not data: continue
        # 按 4 字节对齐扫 float
        for off in range(0, len(data) - 4, 4):
            v = struct.unpack_from('<f', data, off)[0]
            if 0.30 <= v <= 1.0:
                sample1[base + off] = v
    print(f"区域数={total_regions}, 候选float={len(sample1)}")

    print(f"等待 {interval} 秒...")
    time.sleep(interval)

    # 第二次采样：找值变化且仍在此范围的
    print("第二次采样比对...")
    changed = []
    for base, size in regions(hproc):
        scan_size = min(size, 256*1024*1024)
        data = read_mem(hproc, base, scan_size)
        if not data: continue
        for off in range(0, len(data) - 4, 4):
            addr = base + off
            if addr in sample1 and off + 4 <= len(data):
                v = struct.unpack_from('<f', data, off)[0]
                old = sample1[addr]
                if abs(v - old) > 0.0005 and 0.30 <= v <= 1.0:
                    changed.append((addr, old, v, v-old))
    print(f"缓慢变化的 float 候选: {len(changed)}")
    # 按变化幅度从小到大排（DRS 是缓慢变化）
    changed.sort(key=lambda x: abs(x[3]))
    for addr, old, v, d in changed[:80]:
        print(f"  0x{addr:X}  {old:.4f} -> {v:.4f}  (d={d:+.4f})")

    kernel32.CloseHandle(hproc)

if __name__ == "__main__":
    main()
