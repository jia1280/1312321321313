# -*- coding: utf-8 -*-
"""扫描 exe 中写入 [reg+0x428] (渲染上下文尺寸) 的指令。"""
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

va, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]
md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

hits = []
addr = base + va
i = 0
while i < len(blob) - 15:
    ins = next(md.disasm(blob[i:i+15], addr + i), None)
    if ins is None:
        i += 1; continue
    for op in ins.operands:
        if op.type == x86_const.X86_OP_MEM and op.mem.disp in (0x428, 0x42c):
            # 只关心写内存：mov [mem], reg
            if ins.mnemonic.startswith('mov') and len(ins.operands) >= 2 and ins.operands[0].type == x86_const.X86_OP_MEM:
                hits.append((ins.address, ins.mnemonic, ins.op_str))
                break
    i += ins.size

print(f"写 +0x428/+0x42c 的指令: {len(hits)}")
for a, m, o in hits[:80]:
    print(f"  RVA 0x{a-base:X}: {m} {o}")
