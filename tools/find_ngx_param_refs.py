import struct, re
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

def off2va(off):
    for va, vs, ra, rs in secs:
        if ra <= off < ra + max(rs, 1):
            return imgbase + va + (off - ra)
    return None

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in secs:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

def cstr(off):
    end = d.find(b"\0", off)
    return d[off:end].decode("latin1", "replace")

# 目标字符串
want = []
for kw in [b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Render.Subrect.Dimensions.Height",
           b"DLSS.Enable.Output.Subrects", b"OutWidth", b"OutHeight", b"Width", b"Height",
           b"PerfQualityValue", b"DLSS.Get.Dynamic"]:
    for m in re.finditer(re.escape(kw), d):
        # 必须是完整 C 字符串（前面是 \0 或非字母数字，后面是 \0）
        st, en = m.start(), m.end()
        if en < len(d) and d[en] == 0 and (st == 0 or d[st-1] == 0):
            want.append((kw.decode(), st, off2va(st)))

print("=== 字符串位置 ===")
seen = set()
uniq = []
for name, off, va in want:
    k = (name, va)
    if k in seen: continue
    seen.add(k)
    uniq.append((name, off, va))
    print(f"{name:42s} file=0x{off:X} va=0x{va:X}")

# 在所有 section 里找 lea rip-relative 引用
print("\n=== LEA 引用（按目标字符串）===")
targets = {va: name for name, off, va in uniq}
found = {}
for va_hdr, vs, ra, rs in secs:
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
            found.setdefault(targets[tgt], []).append(insn_va)

for name in dict.fromkeys([u[0] for u in uniq]):
    lst = found.get(name, [])
    print(f"{name:42s} refs={len(lst)} {[hex(x) for x in lst[:12]]}")