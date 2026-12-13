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

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in secs:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

cands = {}
for kw in [b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Render.Subrect.Dimensions.Height",
           b"DLSS.Render.Subrect.Dimensions.Width", b"DLSS.Enable.Output.Subrects",
           b"DLSS.Output.Subrect.Base.X", b"DLSS.Output.Subrect.Base.Y",
           b"DLSS.Input.Color.Subrect.Base.X"]:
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
                if tgt in cands: return f"   ; >>> {cands[tgt]} <<<"
    except Exception:
        pass
    return ""

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

def dump(start, end, label):
    print(f"\n########## {label}: 0x{start:X} - 0x{end:X} ##########")
    off = va2off(start)
    if off is None:
        print("  <unmapped>"); return
    for ins in md.disasm(d[off:off+(end-start)], start):
        print(f"0x{ins.address:X}: {ins.bytes.hex():<18} {ins.mnemonic:<7} {ins.op_str}{annot(ins)}")

# 每帧设置 subrect 的位置（另一处引用）
dump(0x140378880, 0x1403789c0, "subrect setter (0x14037893f ref)")