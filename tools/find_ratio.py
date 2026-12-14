# -*- coding: utf-8 -*-
"""定位渲染比例字段：找 float≈0.63 且附近有对应渲染分辨率整数(1613x907)的地址。
FSR 63% 时: 2560*0.63=1612.8, 1440*0.63=907.2
"""
import ctypes, sys, struct, json
import numpy as np

k32 = ctypes.windll.kernel32
k32.VirtualQueryEx.restype = ctypes.c_size_t
k32.ReadProcessMemory.restype = ctypes.c_int
PQI, PVM = 0x0400, 0x0010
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
    RATIO = float(sys.argv[1]) if len(sys.argv)>1 else 0.63
    # 期望的渲染宽高
    ws = [int(2560*RATIO), int(2560*RATIO)+1, int(2560*RATIO)-1, round(2560*RATIO)]
    hs = [int(1440*RATIO), int(1440*RATIO)+1, int(1440*RATIO)-1, round(1440*RATIO)]
    ws = sorted(set(ws)); hs = sorted(set(hs))
    print(f"比例={RATIO}, 期望宽={ws}, 期望高={hs}",flush=True)

    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(PQI|PVM,False,pid)

    # 第一步：找所有 float≈RATIO 的地址
    tol=0.0005
    hits=[]
    a=0; m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(h,ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)): break
        base=int(m.Base or 0); sz=int(m.RegionSize or 0)
        if base==0 and sz==0: break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            sc=min(sz,128*1024*1024)
            buf=(ctypes.c_ubyte*sc)(); got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,sc,ctypes.byref(got)):
                arr=np.frombuffer(bytes(buf[:got.value]),dtype=np.uint8)
                n=(len(arr)//4)*4
                f=np.frombuffer(arr[:n].tobytes(),dtype='<f4')
                mask=(np.abs(f-RATIO)<tol)
                for i in np.nonzero(mask)[0]:
                    hits.append(base+int(i)*4)
        a=base+sz
        if a<=base: break
    print(f"float≈{RATIO} 的地址: {len(hits)}",flush=True)

    # 第二步：对每个命中地址，看 ±0x400 内是否有期望宽高整数
    def nearby_ints(addr, span=0x400):
        d=k32.OpenProcess(PQI|PVM,False,pid)  # re-open per call is slow; reuse h
        b=(ctypes.c_ubyte*(span*2))(); g=ctypes.c_size_t(0)
        if not k32.ReadProcessMemory(h,ctypes.c_void_p(addr-span),b,span*2,ctypes.byref(g)):
            return None
        data=bytes(b[:g.value])
        found={'w':False,'h':False}
        for off in range(0,len(data)-4,4):
            u=struct.unpack_from('<I',data,off)[0]
            if u in ws: found['w']=True
            if u in hs: found['h']=True
        return found

    results=[]
    for addr in hits:
        f=nearby_ints(addr)
        if f and f['w'] and f['h']:
            results.append(addr)
    print(f"\n=== 附近同时有期望宽高整数的地址: {len(results)} ===",flush=True)
    for addr in results[:60]:
        # 读该值确认
        b=(ctypes.c_ubyte*4)(); g=ctypes.c_size_t(0)
        v=None
        if k32.ReadProcessMemory(h,ctypes.c_void_p(addr),b,4,ctypes.byref(g)):
            v=struct.unpack('<f',bytes(b))[0]
        print(f"  0x{addr:X} = {v:.6f}",flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()