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

# 所有字符串 VA 映射，便于注释
strmap = {}
for pos in range(len(d) - 8):
    pass  # skip: 用懒加载

import re
cands = {}
for kw in [b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Render.Subrect.Dimensions.Height",
           b"DLSS.Enable.Output.Subrects", b"OutWidth", b"OutHeight", b"Width", b"Height",
           b"PerfQualityValue", b"DLSS.Get.Dynamic.Max.Render.Width", b"DLSS.Get.Dynamic.Min.Render.Width"]:
    for m in re.finditer(re.escape(kw), d):
        st, en = m.start(), m.end()
        if en < len(d) and d[en] == 0 and (st == 0 or d[st-1] == 0):
            rva = None
            for va, vs, ra, rs in secs:
                if ra <= st < ra + rs:
                    rva = imgbase + va + (st - ra); break
            if rva: cands[rva] = kw.decode()

def annot(ins):
    for op in ins.operands:
        if op.type == 3 and ins.reg_name(op.mem.base) == "rip":
            tgt = ins.address + ins.size + op.mem.disp
            if tgt in cands:
                return f"   ; >>> {cands[tgt]} <<<"
    return ""

START = 0x140374d80
END = 0x1403753c0
off = va2off(START)
md = Cs(CS_ARCH_X86, CS_MODE_64)
md.detail = True
for ins in md.disasm(d[off:off+(END-START)], START):
    print(f"0x{ins.address:X}: {ins.bytes.hex():<18} {ins.mnemonic:<7} {ins.op_str}{annot(ins)}")