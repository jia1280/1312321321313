# -*- coding: utf-8 -*-
"""找同时满足：函数内出现 [reg+0x48] 的 64/32 位写 + 浮点乘除 的函数（DRS 计算特征）"""
import struct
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

# .pdata
pdrva, pdsize = 0x2F85000, 0x1FB4EC
pd = va2off(imgbase + pdrva)
ranges = []
for i in range(0, pdsize, 12):
    b, en, u = struct.unpack_from("<III", d, pd + i)
    if b and en > b and (en - b) < 0x8000:   # 排除超大函数
        ranges.append((imgbase + b, imgbase + en))
ranges.sort()

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

# 只看 SetupDlss 附近 0x14037xxxx ~ 0x14039xxxx（渲染参数区）
LO, HI = 0x140374000, 0x1403A0000
cands = []
for b, en in ranges:
    if en < LO or b > HI:
        continue
    if en - b > 0x6000:
        continue
    off = va2off(b)
    if off is None: continue
    code = d[off:off+(en-b)]
    has_48_write = False
    has_float = False
    write_addrs = []
    for ins in md.disasm(code, b):
        try:
            if ins.mnemonic in ("mulss", "divss", "addss", "subss", "cvtsi2ss", "cvttss2si", "cvtss2si"):
                has_float = True
            if len(ins.operands) >= 2 and ins.operands[0].type == x86_const.X86_OP_MEM:
                m = ins.operands[0].mem
                if m.disp == 0x48 and ins.mnemonic.startswith("mov"):
                    has_48_write = True
                    write_addrs.append(ins.address)
        except Exception:
            pass
    if has_48_write and has_float:
        cands.append((b, en, write_addrs))

print("候选函数 %d 个（含 [reg+0x48] 写 + 浮点运算）:" % len(cands))
for b, en, ws in cands:
    print("  0x%X - 0x%X  size=0x%X  写点=%s" % (b, en, en-b, [hex(x) for x in ws[:4]]))