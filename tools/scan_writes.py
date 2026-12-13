# -*- coding: utf-8 -*-
import struct, sys
from capstone import Cs, CS_ARCH_X86, CS_MODE_64, x86_const

p = r"F:\ffxiv\game\ffxiv_dx11.exe"
d = open(p, 'rb').read()
e = struct.unpack_from("<I", d, 0x3c)[0]; coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
imgbase = struct.unpack_from("<Q", d, opt + 24)[0]
sec = opt + optsz
secs = []
for i in range(nsec):
    s = sec + i * 40
    vs, va, rs, ra = struct.unpack_from("<IIII", d, s + 8)
    secs.append((va, vs, ra, rs))

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in secs:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True
START, END = 0x1403784E0, 0x140378A01
off = va2off(START)
code = d[off:off+(END-START)]

print("=== 本函数内所有写 [rdi+0x30] / [rdi+0x34] / [rbp+..] 的指令 ===")
for ins in md.disasm(code, START):
    try:
        ops = ins.operands
        if len(ops) >= 1 and ops[0].type == x86_const.X86_OP_MEM:
            mem = ops[0].mem
            base = ins.reg_name(mem.base) if mem.base else ""
            if mem.disp in (0x30, 0x34) and base in ("rdi", "rbp", "rbx", "rsi"):
                print("  0x%X: %-18s %-7s %s" % (ins.address, ins.bytes.hex(), ins.mnemonic, ins.op_str))
    except Exception:
        pass

print("\n=== 所有写内存 + disp 0x30/0x34 的（任意基址）===")
for ins in md.disasm(code, START):
    try:
        ops = ins.operands
        if len(ops) >= 2 and ops[0].type == x86_const.X86_OP_MEM and ops[1].type in (
            x86_const.X86_OP_REG, x86_const.X86_OP_IMM):
            mem = ops[0].mem
            if mem.disp in (0x30, 0x34, 0x38, 0x3c):
                base = ins.reg_name(mem.base) if mem.base else "-"
                print("  0x%X: %-18s %-7s %s   [base=%s]" % (ins.address, ins.bytes.hex(), ins.mnemonic, ins.op_str, base))
    except Exception:
        pass

print("\n=== 函数内出现的浮点除法/乘法（可能是比例计算）===")
cnt = 0
for ins in md.disasm(code, START):
    if ins.mnemonic in ("divss", "divps", "mulss", "cvtss2si", "cvttss2si"):
        print("  0x%X: %-18s %-7s %s" % (ins.address, ins.bytes.hex(), ins.mnemonic, ins.op_str))
        cnt += 1
        if cnt > 30: break