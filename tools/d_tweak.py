# -*- coding: utf-8 -*-
import struct
from capstone import Cs, CS_ARCH_X86, CS_MODE_64, x86_const

p = r"F:\ffxiv\game\新建文件夹\winmm.dll"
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
        if va <= rva < va + max(vs, rs):
            return ra + (rva - va)
    return None

# 字符串
strings = {}
for kw in [b"OutWidth", b"OutHeight", b"PerfQualityValue", b"DLSS.Get.Dynamic.",
           b"Width", b"Height"]:
    pos=0
    while True:
        idx=d.find(kw,pos)
        if idx<0: break
        st=idx
        while st>0 and d[st-1]!=0: st-=1
        en=d.find(b'\0',idx)
        va=off2va_safe= None
        rva=None
        for va0,vs0,ra0,rs0 in secs:
            if ra0<=st<ra0+rs0:
                rva=imgbase+va0+(st-ra0);break
        if rva: strings[rva]=d[st:en].decode('ascii','replace')
        pos=idx+1

md=Cs(CS_ARCH_X86,CS_MODE_64); md.detail=True
def annot(ins):
    try:
        for op in ins.operands:
            if op.type==x86_const.X86_OP_MEM and ins.reg_name(op.mem.base)=='rip':
                t=ins.address+ins.size+op.mem.disp
                if t in strings: return "   ; >>> %s <<<"%strings[t]
    except: pass
    return ""

def dump(start,end,label):
    print("\n##### %s 0x%X-0x%X #####"%(label,start,end))
    off=va2off(start)
    if off is None: print(" unmapped");return
    for ins in md.disasm(d[off:off+(end-start)],start):
        print("0x%X: %-20s %-8s %s%s"%(ins.address,ins.bytes.hex(),ins.mnemonic,ins.op_str,annot(ins)))

dump(0x18002f700, 0x18002f8f0, "GetUI hook 比例计算")
