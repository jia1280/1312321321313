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

def disasm(rva, length, label):
    va = imgbase + rva
    off = va2off(va)
    print(f"\n===== {label} @ RVA 0x{rva:X} (VA 0x{va:X}) =====")
    md = Cs(CS_ARCH_X86, CS_MODE_64)
    for ins in md.disasm(d[off:off+length], va):
        print(f"  0x{ins.address:X}: {ins.bytes.hex():<20} {ins.mnemonic} {ins.op_str}")

disasm(0x0205E8C0, 60, "NVSDK_NGX_Parameter_GetUI")
disasm(0x0205EBA0, 60, "NVSDK_NGX_Parameter_SetUI")
disasm(0x0205EB40, 60, "NVSDK_NGX_Parameter_SetI")
disasm(0x0205DDD0, 90, "NVSDK_NGX_D3D11_AllocateParameters")
disasm(0x0205E100, 80, "NVSDK_NGX_D3D11_GetParameters")
disasm(0x0205DF10, 110, "NVSDK_NGX_D3D11_EvaluateFeature")