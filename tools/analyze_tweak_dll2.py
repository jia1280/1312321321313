# -*- coding: utf-8 -*-
"""修正 imagebase(PE32+)，找 winmm.dll 里引用 NGX 参数字符串的 LEA，反汇编 hook 函数"""
import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64, x86_const

p = r"F:\ffxiv\game\新建文件夹\winmm.dll"
d = open(p, 'rb').read()
e = struct.unpack_from("<I", d, 0x3c)[0]; coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
magic = struct.unpack_from("<H", d, opt)[0]
is64 = magic == 0x20b
imgbase = struct.unpack_from("<Q", d, opt + 24)[0] if is64 else struct.unpack_from("<I", d, opt + 28)[0]
sec = opt + optsz
secs = []
for i in range(nsec):
    s = sec + i * 40
    vs, va, rs, ra = struct.unpack_from("<IIII", d, s + 8)
    secs.append((va, vs, ra, rs))

def off2va(off):
    for va, vs, ra, rs in secs:
        if ra <= off < ra + rs:
            return imgbase + va + (off - ra)
    return None

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in secs:
        if va <= rva < va + max(vs, rs):
            return ra + (rva - va)
    return None

print("magic=0x%X is64=%s imagebase=0x%X" % (magic, is64, imgbase))

# 精确定位每个参数名字符串的 VA（完整 C 串）
strings = {}
for kw in [b"OutWidth", b"OutHeight", b"PerfQualityValue", b"DLSS.Get.Dynamic.",
           b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Render.Subrect.Dimensions.Height"]:
    pos = 0
    while True:
        idx = d.find(kw, pos)
        if idx < 0: break
        # 完整串起点
        st = idx
        while st > 0 and d[st-1] != 0: st -= 1
        en = d.find(b'\0', idx)
        s = d[st:en]
        va = off2va(st)
        if va:
            strings.setdefault(kw.decode(), []).append(va)
        pos = idx + 1

print("\n=== 字符串 VA ===")
for k, vs in strings.items():
    print("  %-42s %s" % (k, [hex(x) for x in vs[:5]]))

# 找所有 LEA rip-relative 引用这些 VA
targets = {}
for k, vs in strings.items():
    for v in vs: targets[v] = k

print("\n=== 代码引用 ===")
refs = {k: [] for k in strings}
for va_hdr, vs_, ra, rs in secs:
    if rs == 0: continue
    blob = d[ra:ra+rs]
    for pos in range(len(blob) - 7):
        if blob[pos] not in (0x48, 0x4C, 0x49, 0x4D): continue
        if blob[pos+1] != 0x8D: continue
        modrm = blob[pos+2]
        if (modrm & 0xC7) != 0x05: continue
        disp = struct.unpack_from("<i", blob, pos+3)[0]
        insn_va = imgbase + va_hdr + pos
        tgt = insn_va + 7 + disp
        if tgt in targets:
            refs[targets[tgt]].append(insn_va)

for k, lst in refs.items():
    print("  %-42s %d refs %s" % (k, len(lst), [hex(x) for x in lst[:6]]))
