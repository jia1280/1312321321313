# -*- coding: utf-8 -*-
"""搜索 exe 中所有引用结构偏移 +0x180 / +0x181 的指令，理解这个标志字节的位定义。"""
import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64, x86_const

p = r"F:\ffxiv\game\ffxiv_dx11.exe"
d = open(p, 'rb').read()
e = struct.unpack_from("<I", d, 0x3c)[0]; coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
base = struct.unpack_from("<Q", d, opt + 24)[0]
sec = opt + optsz
secs = []
for i in range(nsec):
    s = sec + i * 40
    vs, va, rs, ra = struct.unpack_from("<IIII", d, s + 8)
    secs.append((va, vs, ra, rs))

# 只扫描 .text 段
va, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]
md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

hits = []
addr = base + va
i = 0
while i < len(blob) - 15:
    # 仅当指令附近含 0x180/0x181 立即数才全解
    chunk = blob[i:i+15]
    ins = next(md.disasm(chunk, addr + i), None)
    if ins is None:
        i += 1; continue
    hit = False
    for op in ins.operands:
        if op.type == x86_const.X86_OP_MEM and op.mem.disp in (0x180, 0x181):
            hit = True
        elif op.type == x86_const.X86_OP_IMM and op.imm in (0x180, 0x181):
            hit = True
    if hit:
        hits.append((ins.address, ins.mnemonic, ins.op_str))
    i += ins.size

print(f"引用 +0x180/+0x181 的指令: {len(hits)}")
# 按函数聚合 / 只看 test / movzx / and / or 这类位操作
for a, m, o in hits:
    if any(k in m for k in ('test', 'and', 'or', 'movzx', 'cmp', 'mov')):
        print(f"  0x{a:X} (RVA 0x{a-base:X}): {m} {o}")
