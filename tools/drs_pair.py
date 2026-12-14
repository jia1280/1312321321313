# -*- coding: utf-8 -*-
"""精准定位 DRS 系数：
low状态(移动到底,scale=0.5): 记录所有 ≈0.5 的float地址
high状态(静止,scale=1.0): 检查这些地址哪些变成 ≈1.0
这些就是从1.0->0.5连续变化的 DRS 渲染比例系数。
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

def scan(h,lo,hi):
    out={};a=0;m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(h,ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)):break
        base=int(m.Base or 0);sz=int(m.RegionSize or 0)
        if base==0 and sz==0:break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            scan_sz=min(sz,128*1024*1024)
            buf=(ctypes.c_ubyte*scan_sz)();got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,scan_sz,ctypes.byref(got)):
                arr=np.frombuffer(bytes(buf[:got.value]),dtype=np.uint8)
                n=(len(arr)//4)*4
                f=np.frombuffer(arr[:n].tobytes(),dtype='<f4')
                mask=(f>=lo)&(f<=hi)&np.isfinite(f)
                for i in np.nonzero(mask)[0]: out[base+int(i)*4]=float(f[i])
        a=base+sz
        if a<=base:break
    return out

def main():
    mode=sys.argv[1] if len(sys.argv)>1 else "low"
    p=pid()
    if not p: print("游戏未运行");return
    h=k32.OpenProcess(PQI|PVM,False,p)
    print(f"PID={p} mode={mode}",flush=True)
    if mode=="low":
        # 降到底: 记录≈0.5的地址（0.48~0.52）
        lows=scan(h,0.48,0.52)
        print(f"≈0.5的float: {len(lows)}",flush=True)
        json.dump({str(k):v for k,v in lows.items()},open('drs_low.json','w'))
        print("已保存。现在让角色【静止】等分辨率回到2560x1440,再运行: python drs_pair.py high",flush=True)
    elif mode=="high":
        lows=json.load(open('drs_low.json')); lows={int(k):v for k,v in lows.items()}
        # 批量扫≈1.0的地址
        highs=scan(h,0.999,1.001)
        print(f"≈1.0的float: {len(highs)}",flush=True)
        # 交集：之前0.5现在1.0
        both=[(a,lows[a]) for a in lows if a in highs]
        print(f"=== 从0.5升回1.0的地址: {len(both)} ===",flush=True)
        # 按地址排序，找成组连续的（渲染对象数组）
        both.sort()
        for a,v in both[:80]:
            print(f"  0x{a:X}  was {v:.4f}",flush=True)
    k32.CloseHandle(h)

if __name__=="__main__":main()
