import struct, sys

p = r"F:\ffxiv\game\ffxiv_dx11.exe"
d = open(p, 'rb').read()

e = struct.unpack_from("<I", d, 0x3c)[0]
assert d[e:e+4] == b"PE\0\0"
coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
magic = struct.unpack_from("<H", d, opt)[0]
is64 = magic == 0x20b
imgbase = struct.unpack_from("<Q", d, opt + 24)[0] if is64 else struct.unpack_from("<I", d, opt + 28)[0]
sec = opt + optsz
sections = []
for i in range(nsec):
    s = sec + i * 40
    name = d[s:s+8].rstrip(b"\0").decode("ascii", "replace")
    vsize, vaddr, rsize, raddr = struct.unpack_from("<IIII", d, s + 8)
    chars = struct.unpack_from("<I", d, s + 36)[0]
    sections.append(dict(name=name, va=vaddr, vs=vsize, rs=rsize, ra=raddr, chars=chars))

def off2va(off):
    for s in sections:
        if s["ra"] <= off < s["ra"] + max(s["rs"], 1):
            return imgbase + s["va"] + (off - s["ra"])
    return None

def va2off(va):
    rva = va - imgbase
    for s in sections:
        if s["va"] <= rva < s["va"] + max(s["vs"], 1):
            return s["ra"] + (rva - s["va"])
    return None

print(f"imagebase=0x{imgbase:X}")
for s in sections:
    print(f"  {s['name']:8s} va=0x{s['va']:08X} vs=0x{s['vs']:08X} raw=0x{s['ra']:08X} rs=0x{s['rs']:08X}")

targets = {}
for kw in ["DynamicRezoType", "DynamicRezoThreshold", "GraphicsRezoScale",
           "DynamicRezoEnableCutScene", "GraphicsRezoUpscaleType", "DynamicRezoType2"]:
    idx = d.find(kw.encode())
    if idx < 0:
        continue
    va = off2va(idx)
    targets[kw] = va
    print(f"{kw}: file=0x{idx:X} va=0x{va:X}" if va else f"{kw}: file=0x{idx:X} va=???")

# 找 RIP-relative lea 引用：48 8D xx disp32  => lea r64, [rip+disp]
# 也找 mov reg, imm64（少见于字符串引用）
import re
print("\n=== 查找引用这些字符串的指令 ===")
for kw, va in targets.items():
    if va is None:
        continue
    hits = []
    # 扫描所有 48 8D / 4C 8D 开头的 LEA
    for m in re.finditer(rb'[\x48\x4c\x8d][\x8d\x8b-\x8f]', d):
        pos = m.start()
        modrm = d[pos+1]
        # RIP-relative: mod=00, rm=101
        if (modrm & 0xC7) != 0x05:
            continue
        disp = struct.unpack_from("<i", d, pos+2)[0]
        insn_va = off2va(pos)
        if insn_va is None:
            continue
        # RIP 指向下一条指令
        target = insn_va + 7 + disp
        if target == va:
            hits.append(insn_va)
    print(f"{kw} (0x{va:X}): refs={[hex(h) for h in hits[:8]]} total={len(hits)}")