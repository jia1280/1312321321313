# -*- coding: utf-8 -*-
"""扫渲染参数结构: addr+0x40=2560, +0x44=1440, +0x38=渲染宽, +0x3c=渲染高
这是游戏 0x140346575 函数用的 rcx 结构。
"""
import ctypes, sys, struct
import numpy as np

k32 = ctypes.windll.kernel32
k32.VirtualQueryEx.restype = ctypes.c_size_t
k32.ReadProcessMemory.restype = ctypes.c_int
k32.OpenProcess.restype = ctypes.c_void_p
k32.ReadProcessMemory.argtypes=[ctypes.c_void_p,ctypes.c_void_p,ctypes.c_char_p,ctypes.c_size_t,ctypes.POINTER(ctypes.c_size_t)]
class MBI(ctypes.Structure):
    _fields_=[("Base",ctypes.c_void_p),("AllocBase",ctypes.c_void_p),("AllocProtect",ctypes.c_ulong),
              ("RegionSize",ctypes.c_size_t),("State",ctypes.c_ulong),("Protect",ctypes.c_ulong),("Type",ctypes.c_ulong)]
READABLE={0x02,0x04,0x08,0x10,0x20,0x40,0x80}

def find_pid():
    import subprocess
    o=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
    for l in o.splitlines():
        p=l.split('","')
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe":
            return int(p[1].strip('"'))
    return None

def main():
    OUTW = int(sys.argv[1]) if len(sys.argv)>1 else 2560
    OUTH = int(sys.argv[2]) if len(sys.argv)>2 else 1440
    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(0x0410,False,pid)
    print(f"PID={pid} 找结构: +0x40={OUTW}, +0x44={OUTH}",flush=True)
    hits=[]
    a=0; m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(ctypes.c_void_p(h),ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)): break
        base=int(m.Base or 0); sz=int(m.RegionSize or 0)
        if base==0 and sz==0: break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            sc=min(sz,128*1024*1024)
            buf=ctypes.create_string_buffer(sc); got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(base),buf,sc,ctypes.byref(got)):
                data=buf.raw[:got.value]
                arr=np.frombuffer(data,dtype=np.uint8)
                n=(len(arr)//4)*4
                u=np.frombuffer(arr[:n].tobytes(),dtype='<u4')
                # 找 u[i]==OUTW 且 u[i+1]==OUTH  (即 +0x40 和 +0x44)
                if len(u)>=2:
                    mask=(u[:-1]==OUTW)&(u[1:]==OUTH)
                    for i in np.nonzero(mask)[0]:
                        struct_addr = base + int(i)*4 - 0x40   # 结构起始
                        hits.append(struct_addr)
        a=base+sz
        if a<=base: break
    print(f"命中结构候选: {len(hits)}",flush=True)
    # 逐个验证 +0x38/+0x3c 合理性
    good=[]
    for sa in hits:
        b=ctypes.create_string_buffer(0x50); g=ctypes.c_size_t(0)
        if not k32.ReadProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(sa),b,0x50,ctypes.byref(g)): continue
        rw,rh = struct.unpack_from('<II',b.raw,0x38)
        if 640<=rw<=OUTW and 360<=rh<=OUTH:
            f10,f14 = struct.unpack_from('<ff',b.raw,0x10)
            good.append((sa,rw,rh,f10,f14))
    print(f"=== 合理结构(+0x38/+0x3c 是合法渲染尺寸): {len(good)} ===",flush=True)
    for sa,rw,rh,f10,f14 in good[:40]:
        print(f"  0x{sa:X}  渲染={rw}x{rh}  (+0x10={f10:.6f}, +0x14={f14:.6f})  比例={rw/OUTW:.6f}",flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()