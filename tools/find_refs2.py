import struct, re

p = r"F:\ffxiv\game\ffxiv_dx11.exe"
d = open(p, 'rb').read()

e = struct.unpack_from("<I", d, 0x3c)[0]
coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
imgbase = struct.unpack_from("<Q", d, opt + 24)[0]
sec = opt + optsz
sections = []
for i in range(nsec):
    s = sec + i * 40
    vsize, vaddr, rsize, raddr = struct.unpack_from("<IIII", d, s + 8)
    sections.append((vaddr, vsize, raddr, rsize))

def off2va(off):
    for va, vs, ra, rs in sections:
        if ra <= off < ra + max(rs, 1):
            return imgbase + va + (off - ra)
    return None

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in sections:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

text_va, text_vs, text_ra, text_rs = sections[0]
text = d[text_ra:text_ra+text_rs]
print(f".text raw=0x{text_ra:X} len=0x{len(text):X} va=0x{text_va:X}")

targets = {}
for kw in ["DynamicRezoType", "DynamicRezoThreshold", "GraphicsRezoScale",
           "DynamicRezoEnableCutScene", "GraphicsRezoUpscaleType"]:
    idx = d.find(kw.encode())
    if idx >= 0:
        targets[kw] = off2va(idx)

# 正确扫描: REX(48/4C/49/4D) + 8D + modrm(rip-rel: mod=00 rm=101 -> 0x05/0x0D/0x15/0x1D/0x25/0x2D/0x35/0x3D)
print("\n=== LEA rip-relative 引用 ===")
refs = {k: [] for k in targets}
for pos in range(len(text) - 7):
    if text[pos] not in (0x48, 0x4C, 0x49, 0x4D):
        continue
    if text[pos+1] != 0x8D:
        continue
    modrm = text[pos+2]
    if (modrm & 0xC7) != 0x05:
        continue
    disp = struct.unpack_from("<i", text, pos+3)[0]
    insn_va = imgbase + text_va + pos
    tgt = insn_va + 7 + disp
    for kw, va in targets.items():
        if tgt == va:
            refs[kw].append(insn_va)

for kw, lst in refs.items():
    print(f"{kw}: {len(lst)} refs -> {[hex(x) for x in lst[:10]]}")

# 也扫 mov 立即数形式 (48 B8..B F imm64)
print("\n=== mov r64, imm64 直接引用 ===")
b56 = {k: [] for k in targets}
for pos in range(len(text) - 10):
    if text[pos] in (0x48, 0x49, 0x4C, 0x4D) and 0xB8 <= text[pos+1] <= 0xBF:
        imm = struct.unpack_from("<Q", text, pos+2)[0]
        for kw, va in targets.items():
            if imm == va:
                b56[kw].append(imgbase + text_va + pos)
for kw, lst in b56.items():
    if lst:
        print(f"{kw}: {[hex(x) for x in lst[:5]]}")