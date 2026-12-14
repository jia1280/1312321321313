# -*- coding: utf-8 -*-
"""dump 指定地址附近内存，解释为 int32/float，找渲染状态结构。"""
import ctypes, struct, sys

k32 = ctypes.windll.kernel32
k32.ReadProcessMemory.restype = ctypes.c_int
PVM = 0x0010
PQI = 0x0400

def find_pid():
    import subprocess
    o = subprocess.check_output(["tasklist", "/FO", "CSV", "/NH"], text=True, errors="ignore")
    for l in o.splitlines():
        p = l.split('","')
        if len(p) >= 2 and p[0].strip('"').lower() == "ffxiv_dx11.exe":
            return int(p[1].strip('"'))
    return None

def rd(h, addr, n):
    buf = (ctypes.c_ubyte * n)(); got = ctypes.c_size_t(0)
    if not k32.ReadProcessMemory(h, ctypes.c_void_p(addr), buf, n, ctypes.byref(got)):
        return None
    return bytes(buf[:got.value])

def dump(h, addr, before=0x40, size=0x100):
    start = addr - before
    data = rd(h, start, size)
    if not data:
        print(f"  0x{addr:X}: 读取失败")
        return
    print(f"\n=== dump 0x{start:X} (+{before:#x} 处是命中地址) ===")
    print("  addr        hex                    u32a u32b        f32a      f32b")
    for off in range(0, len(data) - 7, 4):
        chunk = data[off:off+8]
        u1, u2 = struct.unpack_from('<II', chunk)
        f1, f2 = struct.unpack_from('<ff', chunk)
        mark = " <<<" if start + off == addr else ""
        # 只显示可能有意义的
        print(f"  0x{start+off:011X} {chunk.hex()}  {u1:10d} {u2:10d}  {f1:9.3f} {f2:9.3f}{mark}")

def main():
    pid = find_pid()
    if not pid: print("游戏未运行"); return
    h = k32.OpenProcess(PQI | PVM, False, pid)
    targets = [int(a, 16) for a in sys.argv[1:]]
    if not targets:
        targets = [0xCFF851E810, 0xCFF851EFF8, 0x26E2C94A798]
    print(f"PID={pid}")
    for t in targets:
        dump(h, t)
    k32.CloseHandle(h)

if __name__ == "__main__":
    main()