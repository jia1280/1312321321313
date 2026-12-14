# -*- coding: utf-8 -*-
"""精准定位 DRS 系数：静止=1.0，移动降到0.5的 float。
base: 静止时记录所有 ≈1.0 的 float 地址（数量少）
moving: 移动降分辨率后，检查这些地址哪些变成了 <0.95
"""
import ctypes, sys, json
import numpy as np

k32=ctypes.windll.kernel32
k32.VirtualQueryEx.restype=ctypes.c_size_t
k32.ReadProcessMemory.restype=ctypes.c_int
PQI,PVM=0x0400,0x0010
class MBI(ctypes.Structure):
    _fields_=[("Base",ctypes.c_void_p),("AllocBase",ctypes.c_void_p),("AllocProtect",ctypes.c_ulong),
              ("RegionSize",ctypes.c_size_t),("State",ctypes.c_ulong),("Protect",ctypes.c_ulong),("Type",ctypes.c_ulong)]
READABLE={0x02,0x04,0x08,0x10,0x20,0x40,0x80}

def pid():
    import subprocess
    o=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
    for l in o.splitlines():
        p=l.split('","')
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe": return int(p[1].strip('"'))
    return None

def addrs_value(h,lo,hi):
    out={};a=0;m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(h,ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)):break
        base=int(m.Base or 0);sz=int(m.RegionSize or 0)
        if base==0 and sz==0:break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            scan=min(sz,128*1024*1024)
            buf=(ctypes.c_ubyte*scan)();got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,scan,ctypes.byref(got)):
                arr=np.frombuffer(bytes(buf[:got.value]),dtype=np.uint8)
                n=(len(arr)//4)*4
                f=np.frombuffer(arr[:n].tobytes(),dtype='<f4')
                mask=(f>=lo)&(f<=hi)&np.isfinite(f)
                for i in np.nonzero(mask)[0]: out[base+int(i)*4]=float(f[i])
        a=base+sz
        if a<=base:break
    return out

def main():
    mode=sys.argv[1] if len(sys.argv)>1 else "base"
    p=pid()
    if not p: print("游戏未运行");return
    h=k32.OpenProcess(PQI|PVM,False,p)
    print(f"PID={p} mode={mode}",flush=True)
    if mode=="base":
        # 静止：记录所有 ≈1.0 的 float（DRS静止基准）
        ones=addrs_value(h,0.999,1.001)
        print(f"静止态≈1.0的float: {len(ones)}",flush=True)
        json.dump({str(k):v for k,v in ones.items()},open('drs_ones.json','w'))
        print("已保存，请移动角色让分辨率降下去后运行: python drs_find.py moving",flush=True)
    elif mode=="moving":
        ones=json.load(open('drs_ones.json'))
        ones={int(k):v for k,v in ones.items()}
        # 读取这些地址当前值
        drops=[]
        items=list(ones.items())
        for i in range(0,len(items),4096):
            chunk=items[i:i+4096]
            for addr,_ in chunk:
                buf=(ctypes.c_ubyte*4)();got=ctypes.c_size_t(0)
                if k32.ReadProcessMemory(h,ctypes.c_void_p(addr),buf,4,ctypes.byref(got)):
                    v=struct.unpack('<f',bytes(buf))[0] if got.value==4 else None
                    if v is not None and 0.4<=v<0.95:
                        drops.append((addr,v))
        print(f"从1.0降到<0.95的地址: {len(drops)}",flush=True)
        for a,v in drops[:60]: print(f"  0x{a:X} -> {v:.4f}",flush=True)
    k32.CloseHandle(h)

import struct
if __name__=="__main__":main()
