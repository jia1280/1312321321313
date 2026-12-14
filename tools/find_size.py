# -*- coding: utf-8 -*-
"""找打包渲染宽高整数：低32=宽，高32=高。
特征值极罕见，命中即渲染尺寸字段。
用法:
  python find_size.py low     # 分辨率降到底(1280x720)时
  python find_size.py high    # 满分辨率(2560x1440)时
  python find_size.py pair    # 两次都采完，对比出同一地址两个状态都命中的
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
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe":
            return int(p[1].strip('"'))
    return None

def scan_packed(h, w, ht):
    """扫 int64 == w | (ht<<32)"""
    target = (w & 0xFFFFFFFF) | ((ht & 0xFFFFFFFF) << 32)
    out={}
    a=0; m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(h,ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)): break
        base=int(m.Base or 0); sz=int(m.RegionSize or 0)
        if base==0 and sz==0: break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            sc=min(sz,128*1024*1024)
            buf=(ctypes.c_ubyte*sc)(); got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,sc,ctypes.byref(got)):
                data=bytes(buf[:got.value])
                arr=np.frombuffer(data,dtype=np.uint8)
                n=(len(arr)//8)*8
                v=np.frombuffer(arr[:n].tobytes(),dtype='<u8')
                idx=np.nonzero(v==target)[0]
                for i in idx:
                    out[base+int(i)*8]=int(target)
                # 也扫 32位整数连续两个 (w, ht)
                n4=(len(arr)//4)*4
                v4=np.frombuffer(arr[:n4].tobytes(),dtype='<u4')
                _collect_pair(v4, w, ht, base, out)
        a=base+sz
        if a<=base: break
    return out

def _collect_pair(v4, w, ht, base, out):
    """找相邻两个 u32 = w, ht"""
    if len(v4)<2: return
    m1=(v4[:-1]==w)&(v4[1:]==ht)
    for i in np.nonzero(m1)[0]:
        out[base+int(i)*4]=-1  # 标记 32位对

def main():
    mode=sys.argv[1] if len(sys.argv)>1 else "low"
    p=pid()
    if not p: print("游戏未运行"); return
    h=k32.OpenProcess(PQI|PVM,False,p)
    print(f"PID={p} mode={mode}",flush=True)

    if mode=="low":
        r=scan_packed(h,1280,720)
        print(f"打包1280x720命中: {len(r)}",flush=True)
        for addr in list(r)[:40]: print(f"  0x{addr:X}  {'(32位对)' if r[addr]==-1 else '(64位打包)'}",flush=True)
        json.dump({str(k):v for k,v in r.items()},open('size_low.json','w'))
    elif mode=="high":
        r=scan_packed(h,2560,1440)
        print(f"打包2560x1440命中: {len(r)}",flush=True)
        for addr in list(r)[:40]: print(f"  0x{addr:X}  {'(32位对)' if r[addr]==-1 else '(64位打包)'}",flush=True)
        json.dump({str(k):v for k,v in r.items()},open('size_high.json','w'))
    elif mode=="pair":
        try:
            lo=json.load(open('size_low.json')); hi=json.load(open('size_high.json'))
        except Exception as e: print("缺文件:",e); return
        both=[a for a in lo if a in hi]
        print(f"=== 两个分辨率下同地址命中: {len(both)} ===",flush=True)
        for a in both[:40]: print(f"  0x{int(a):X}",flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()