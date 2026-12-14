# -*- coding: utf-8 -*-
"""生成 winmm 动态转发的汇编跳板 + 函数表。
每个导出函数: mov rax, [rip+slotN]; jmp rax   (x64 尾调用，参数原样传递)
slotN 在启动时由 C 代码用 GetProcAddress(系统winmm, 函数名) 填充。
"""
import struct

# 读取系统 winmm 导出函数名
def exports(path):
    d = open(path, 'rb').read()
    e = struct.unpack_from('<I', d, 0x3c)[0]; coff = e + 4
    nsec = struct.unpack_from('<H', d, coff + 2)[0]
    optsz = struct.unpack_from('<H', d, coff + 16)[0]
    opt = coff + 20
    sec = opt + optsz; secs = []
    for i in range(nsec):
        s = sec + i * 40
        vs, va, rs, ra = struct.unpack_from('<IIII', d, s + 8)
        secs.append((va, vs, ra, rs))
    def r2o(r):
        for va, vs, ra, rs in secs:
            if va <= r < va + max(vs, 1): return ra + r - va
    dd = opt + 112
    erva, esz = struct.unpack_from('<II', d, dd)
    eo = r2o(erva)
    _, ob, nf, nn, af, an, ao = struct.unpack_from('<IIIIIII', d, eo + 12)
    nt = r2o(an); names = []
    for i in range(nn):
        nrva = struct.unpack_from('<I', d, nt + i * 4)[0]
        no = r2o(nrva); end = d.find(b'\0', no)
        names.append(d[no:end].decode('latin1'))
    return names

names = exports(r"C:\Windows\System32\winmm.dll")
base = r"E:\文档\deepseek-harness\default-workspace\FF14DLSSPlugin\native"

# 生成 GAS 汇编：每个函数一个全局符号，jmp qword ptr [rip+slot]
asm = [".text", ".intel_syntax noprefix"]
for i, n in enumerate(names):
    asm.append(f".globl fwd_{i}")
    asm.append(f"fwd_{i}:")
    asm.append(f"  jmp qword ptr [rip + slot_{i}]")
asm.append(".data")
for i, n in enumerate(names):
    asm.append(f".globl slot_{i}")
    asm.append(f"slot_{i}:")
    asm.append("  .quad 0")
open(base + r"\forward.s", "w", encoding="ascii").write("\n".join(asm) + "\n")

# 生成 def：导出名 -> fwd_N
lines = ["LIBRARY winmm", "EXPORTS"]
for i, n in enumerate(names):
    lines.append(f"  {n}=fwd_{i}")
open(base + r"\forward.def", "w", encoding="ascii").write("\n".join(lines) + "\n")

# 生成 C 函数表（函数名字符串数组），供启动时 GetProcAddress 填充
c = ["// 自动生成：winmm 函数名表", f'const char* g_names[{len(names)}] = {{']
for i, n in enumerate(names):
    c.append(f'  "{n}", // {i}')
c.append("};")
c.append(f"extern unsigned long long slot_{0};")
c.append(f"unsigned long long* g_slots[{len(names)}] = {{")
for i in range(len(names)):
    c.append(f"  &slot_{i},")
c.append("};")
open(base + r"\forward_table.h", "w", encoding="ascii").write("\n".join(c) + "\n")

print(f"生成 {len(names)} 个转发桩: forward.s / forward.def / forward_table.h")
