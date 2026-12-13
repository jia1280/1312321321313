# -*- coding: utf-8 -*-
import struct, re, sys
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

cands = {}
for kw in [b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Render.Subrect.Dimensions.Height",
           b"DLSS.Enable.Output.Subrects", b"DLSS.Output.Subrect.Base.X", b"DLSS.Output.Subrect.Base.Y"]:
    for m in re.finditer(re.escape(kw), d):
        st, en = m.start(), m.end()
        if en < len(d) and d[en] == 0 and (st == 0 or d[st-1] == 0):
            for va, vs, ra, rs in secs:
                if ra <= st < ra + rs:
                    cands[imgbase + va + (st - ra)] = kw.decode(); break

def annot(ins):
    try:
        for op in ins.operands:
            if op.type == 3 and ins.reg_name(op.mem.base) == "rip":
                tgt = ins.address + ins.size + op.mem.disp
                if tgt in cands:
                    return "   ; >>> " + cands[tgt] + " <<<"
    except Exception:
        pass
    return ""

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

start = int(sys.argv[1], 16) if len(sys.argv) > 1 else 0x1403788f0
end = int(sys.argv[2], 16) if len(sys.argv) > 2 else start + 0x100
off = va2off(start)
if off is None:
    print("unmapped")
else:
    for ins in md.disasm(d[off:off+(end-start)], start):
        print("0x%X: %-18s %-7s %s%s" % (ins.address, ins.bytes.hex(), ins.mnemonic, ins.op_str, annot(ins)))