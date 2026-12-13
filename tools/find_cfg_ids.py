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

# .pdata 函数表
pdrva, pdsize = 0x2F85000, 0x1FB4EC
pd = va2off(imgbase + pdrva)
ranges = []
for i in range(0, pdsize, 12):
    b, en, u = struct.unpack_from("<III", d, pd + i)
    if b and en > b:
        ranges.append((imgbase + b, imgbase + en))
ranges.sort()

def owner(va):
    for b, en in ranges:
        if b <= va < en:
            return b, en
    return None

# 搜 mov edx, 0x87 / mov eax, 0x87 / 以及 0x88 0x89 0x8e（配置ID）
targets = {0x87: "DynamicRezoThreshold", 0x88: "GraphicsRezoScale",
           0x89: "GraphicsRezoUpscaleType", 0x8E: "DynamicRezoEnableCutScene"}

md = Cs(CS_ARCH_X86, CS_MODE_64)
va_hdr, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]
found = {k: [] for k in targets}

addr = imgbase + va_hdr
i = 0
n = len(blob)
while i < n - 5:
    ins = next(md.disasm(blob[i:i+15], addr + i), None)
    if ins is None:
        i += 1
        continue
    # mov r32, imm32 的机器码: B8+r (5字节) 或 C7 /0 (6字节)
    b = blob[i]
    if b in (0xB8, 0xB9, 0xBA, 0xBB):  # mov eax/ecx/edx/ebx, imm32
        imm = struct.unpack_from("<I", blob, i+1)[0]
        if imm in found:
            found[imm].append(ins.address)
    i += ins.size

print("=== 配置 ID 作为立即数出现的位置 ===")
for k, name in targets.items():
    lst = found[k]
    print("\n0x%02X (%s): %d 处" % (k, name, len(lst)))
    funcs = set()
    for a in lst[:40]:
        fn = owner(a)
        if fn: funcs.add(fn)
    for fn in sorted(funcs):
        print("   函数 0x%X - 0x%X" % fn)
    if len(lst) <= 12:
        for a in lst:
            print("      0x%X" % a)