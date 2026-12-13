# -*- coding: utf-8 -*-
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

md = Cs(CS_ARCH_X86, CS_MODE_64); md.detail = True

# 只看 .text
va_hdr, vs, ra, rs = secs[0]
blob = d[ra:ra+rs]
print("扫描 .text，找写 [reg+0x48] 的指令（64位写，可能是打包宽高）...")

hits = []
# 逐指令解码（慢但准确）；只解码到 ret/int3 边界会漏，这里全线性扫
addr = imgbase + va_hdr
i = 0
n = len(blob)
while i < n - 8:
    ins = next(md.disasm(blob[i:i+15], addr + i), None)
    if ins is None:
        i += 1
        continue
    try:
        if len(ins.operands) >= 2:
            op0, op1 = ins.operands[0], ins.operands[1]
            if op0.type == x86_const.X86_OP_MEM and op0.mem.disp == 0x48:
                base = ins.reg_name(op0.mem.base) if op0.mem.base else "-"
                # 只关心 32/64 位整数写入
                if ins.mnemonic.startswith("mov") and op1.type in (x86_const.X86_OP_REG, x86_const.X86_OP_IMM):
                    hits.append((ins.address, ins.mnemonic, ins.op_str, base, ins.size))
    except Exception:
        pass
    i += ins.size

print("命中 %d 处（disp=0x48 的 mov 写入）" % len(hits))
# 只显示基址不是 rsp 的（栈局部不算）
shown = 0
for a, m, o, base, sz in hits:
    if base == "rsp":
        continue
    print("  0x%X: %-10s %s   [base=%s]" % (a, m, o, base))
    shown += 1
    if shown > 60:
        print("  ... (只显示前60)")
        break