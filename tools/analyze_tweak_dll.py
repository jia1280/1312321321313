# -*- coding: utf-8 -*-
"""分析 DLSSTweaks winmm.dll：找出它 hook 后改了哪些 NGX 参数"""
import struct, re

p = r"F:\ffxiv\game\新建文件夹\winmm.dll"
d = open(p, 'rb').read()
e = struct.unpack_from("<I", d, 0x3c)[0]; coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
opt = coff + 20
imgbase = struct.unpack_from("<I", d, opt + 28)[0]
sec = opt + optsz
secs = []
for i in range(nsec):
    s = sec + i * 40
    vs, va, rs, ra = struct.unpack_from("<IIII", d, s + 8)
    name = d[s:s+8].rstrip(b'\0').decode('ascii','replace')
    secs.append((name, va, vs, ra, rs))

def off2va(off):
    for name, va, vs, ra, rs in secs:
        if ra <= off < ra + rs:
            return imgbase + va + (off - ra)
    return None

def va2off(v):
    rva = v - imgbase
    for name, va, vs, ra, rs in secs:
        if va <= rva < va + max(vs, rs):
            return ra + (rva - va)
    return None

print("imagebase=0x%X" % imgbase)
for name, va, vs, ra, rs in secs:
    print("  %-8s va=0x%X vs=0x%X raw=0x%X rs=0x%X" % (name, va, vs, ra, rs))

# 找所有 NGX 参数名字符串（含 subrect / dynamic / Out / Quality）
print("\n=== 相关字符串 ===")
pats = [b"DLSS.Render.Subrect", b"DLSS.Get.Dynamic", b"OutWidth", b"OutHeight",
        b"PerfQualityValue", b"DLSS.Enable.Output.Subrects", b"Width", b"Height",
        b"Subrect.Dimensions", b"Render.Subrect"]
for pat in pats:
    for m in re.finditer(re.escape(pat), d):
        st = m.start()
        # 找完整 C 字符串
        start = st
        while start > 0 and d[start-1] != 0: start -= 1
        end = d.find(b'\0', st)
        s = d[start:end]
        try: ss = s.decode('ascii')
        except: continue
        if 2 <= len(ss) <= 80:
            va = off2va(start)
            print("  0x%X: %s" % (va if va else start, ss))
        break  # 每种只显示第一个，避免刷屏
