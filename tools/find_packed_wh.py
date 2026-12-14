# -*- coding: utf-8 -*-
"""找 64位打包宽高 [reg+0x48] 的写入点：shl 32 + or (打包) 或 mov qword [reg+0x48]"""
import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64, x86_const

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

# .pdata
pdrva, pdsize = 0x2F85000, 0x1FB4EC
pd = va2off(imgbase + pdrva)
ranges = []
for i in range(0, pdsize, 12):
    b, en, u = struct.unpack_from("<III", d, pd + i)
    if b and en > b and (en - b) < 0x6000:
        ranges.append((imgbase + b, imgbase + en))
ranges.sort()

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True
va_hdr, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]

# 只找写 [reg+0x48] 且是 qword（64位）或 附近有 shl 32
print("=== qword 写 [reg+0x48] 或 打包宽高特征 ===")
addr = imgbase + va_hdr
i = 0
found = []
while i < len(blob) - 12:
    ins = next(md.disasm(blob[i:i+15], addr+i), None)
    if ins is None: i += 1; continue
    try:
        if len(ins.operands) >= 1 and ins.operands[0].type == x86_const.X86_OP_MEM:
            m = ins.operands[0].mem
            if m.disp == 0x48 and ins.mnemonic in ("mov", "movq"):
                op1 = ins.operands[1] if len(ins.operands) >= 2 else None
                # qword 写：看修饰或源是 64位寄存器
                src = ins.op_str
                base = ins.reg_name(m.base) if m.base else "-"
                # 找 shl reg, 0x20 在附近（打包标志）
                near = blob[i:i+40]
                has_shl32 = any(near[j]==0xC1 and near[j+2]==0x20 for j in range(len(near)-2))
                found.append((ins.address, ins.mnemonic, src, base, has_shl32, ins.size))
    except Exception:
        pass
    i += ins.size

print("命中 %d 处 [reg+0x48] 写" % len(found))
# 只显示 qword 源（64位寄存器 rxx）或 has_shl32
for a,m,o,base,shl,sz in found:
    is64 = any(o.strip().startswith(r) for r in ['rax','rbx','rcx','rdx','rsi','rdi','rbp','rsp','r8','r9','r10','r11','r12','r13','r14','r15']) and 'dword' not in o and 'word ptr' not in o
    if is64 or shl:
        print("  0x%X: %-6s %-28s base=%-4s shl32=%s" % (a,m,o,base,shl))
