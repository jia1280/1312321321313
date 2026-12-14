# -*- coding: utf-8 -*-
"""定位 DRS 运行时函数：同时引用配置 ID 0x87(阈值)/0x88(scale)/0x8e(过场)，且含浮点运算(scale 计算)"""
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
        if va <= rva < va + max(vs, rs):
            return ra + (rva - va)
    return None

pdrva, pdsize = 0x2F85000, 0x1FB4EC
pd = va2off(imgbase + pdrva)
ranges = []
for i in range(0, pdsize, 12):
    b, en, u = struct.unpack_from("<III", d, pd + i)
    if b and en > b and 0x100 < (en - b) < 0x5000:
        ranges.append((imgbase + b, imgbase + en))
ranges.sort()

md = Cs(CS_ARCH_X86, CS_MODE_64)
va_hdr, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]

# 对每个函数统计：引用了哪些配置ID + 是否有浮点乘除
results = []
for b, en in ranges:
    off = va2off(b)
    if off is None: continue
    code = d[off:off+(en-b)]
    ids = set()
    floatops = 0
    addr = b
    i = 0
    while i < len(code) - 8:
        bb = code[i]
        if bb in (0xB8, 0xB9, 0xBA, 0xBB):
            imm = struct.unpack_from("<I", code, i+1)[0]
            if imm in (0x87, 0x88, 0x8e, 0x89):
                ids.add(hex(imm))
        ins = next(md.disasm(code[i:i+15], addr+i), None)
        if ins is None: i += 1; continue
        if ins.mnemonic in ("mulss", "divss", "addss", "subss", "minss", "maxss", "cvtsi2ss", "cvtss2si", "cvttss2si"):
            floatops += 1
        i += ins.size
    # 至少 2 个配置ID 且有浮点运算
    if len(ids) >= 2 and floatops >= 2:
        results.append((b, en, sorted(ids), floatops))

print("=== 候选 DRS 运行时函数 (多配置ID + 浮点) ===")
for b, en, ids, fo in results:
    print("  0x%X-0x%X size=0x%X ids=%s float=%d" % (b, en, en-b, ids, fo))
