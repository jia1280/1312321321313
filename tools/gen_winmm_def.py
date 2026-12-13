# -*- coding: utf-8 -*-
"""从系统 winmm.dll 导出表生成 DLL 转发 .def（转发到 winmmorig.dll）"""
import struct

def exports(path):
    d = open(path, 'rb').read()
    e = struct.unpack_from('<I', d, 0x3c)[0]; coff = e + 4
    nsec = struct.unpack_from('<H', d, coff + 2)[0]
    optsz = struct.unpack_from('<H', d, coff + 16)[0]
    opt = coff + 20
    base = struct.unpack_from('<Q', d, opt + 24)[0]
    sec = opt + optsz; secs = []
    for i in range(nsec):
        s = sec + i * 40
        vs, va, rs, ra = struct.unpack_from('<IIII', d, s + 8)
        secs.append((va, vs, ra, rs))
    def r2o(r):
        for va, vs, ra, rs in secs:
            if va <= r < va + max(vs, 1):
                return ra + r - va
        return None
    dd = opt + 112
    erva, esz = struct.unpack_from('<II', d, dd)
    eo = r2o(erva)
    _, ob, nf, nn, af, an, ao = struct.unpack_from('<IIIIIII', d, eo + 12)
    nt = r2o(an)
    names = []
    for i in range(nn):
        nrva = struct.unpack_from('<I', d, nt + i * 4)[0]
        no = r2o(nrva)
        end = d.find(b'\0', no)
        names.append(d[no:end].decode('latin1'))
    return names

names = exports(r"C:\Windows\System32\winmm.dll")
lines = ["LIBRARY winmm", "EXPORTS"]
for n in names:
    lines.append(f"  {n}=winmmorig.{n}")
out = "\n".join(lines) + "\n"
open(r"E:\文档\deepseek-harness\default-workspace\FF14DLSSPlugin\native\winmm.def", "w", encoding="ascii").write(out)
print("生成转发导出:", len(names))
print(out[:400])
