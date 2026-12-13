# -*- coding: utf-8 -*-
import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64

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

TARGET = 0x1403784E0
# 扫描 E8 rel32
print("=== 调用 0x%X 的位置 ===" % TARGET)
hits = []
for va_hdr, vs, ra, rs in secs:
    if rs == 0: continue
    blob = d[ra:ra+rs]
    for pos in range(len(blob) - 5):
        if blob[pos] != 0xE8: continue
        rel = struct.unpack_from("<i", blob, pos+1)[0]
        insn_va = imgbase + va_hdr + pos
        if insn_va + 5 + rel == TARGET:
            hits.append(insn_va)
for h in hits:
    print("  0x%X" % h)

# .pdata 找每个调用者所属函数
print("\n=== 调用者所属函数 ===")
pdrva, pdsize = 0x2F85000, 0x1FB4EC
off = va2off(imgbase + pdrva)
ranges = []
for i in range(0, pdsize, 12):
    b, en, u = struct.unpack_from("<III", d, off+i)
    ranges.append((imgbase+b, imgbase+en))
ranges.sort()
for h in hits:
    for b, en in ranges:
        if b <= h < en:
            print("  0x%X 在函数 0x%X - 0x%X" % (h, b, en))
            break