import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64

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

def va2off(v):
    rva = v - imgbase
    for va, vs, ra, rs in sections:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

START = 0x1400b8100
END   = 0x1400b8a00
off = va2off(START)
code = d[off: off + (END - START)]

md = Cs(CS_ARCH_X86, CS_MODE_64)
md.detail = True

# 收集 lea rax,[rip+x] 指向的字符串
def read_cstr(va):
    o = va2off(va)
    if o is None: return None
    end = d.find(b"\0", o)
    try:
        return d[o:end].decode("utf-8", "replace")
    except Exception:
        return None

for ins in md.disasm(code, START):
    extra = ""
    for op in ins.operands:
        if op.type == 3:  # X86_OP_MEM
            mem = op.mem
            if mem.base == 0x29 or (ins.reg_name(mem.base) == "rip"):  # X86_REG_RIP
                target = ins.address + ins.size + mem.disp
                s = read_cstr(target)
                if s and all(32 <= ord(c) < 127 for c in s) and len(s) >= 3:
                    extra = f"   ; \"{s}\""
                else:
                    for sym in ["GraphicsRezoScale","DynamicRezoType","DynamicRezoThreshold",
                                "GraphicsRezoUpscaleType","DynamicRezoEnableCutScene"]:
                        idx = d.find(sym.encode())
                        if idx >= 0:
                            import struct as st
                            tv = None
                            for va, vs, ra, rs in sections:
                                if ra <= idx < ra + rs:
                                    tv = imgbase + va + (idx - ra); break
                            if tv == target:
                                extra = f"   ; >>> {sym} <<<"
    print(f"0x{ins.address:X}: {ins.bytes.hex():<20} {ins.mnemonic} {ins.op_str}{extra}")