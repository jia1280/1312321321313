# -*- coding: utf-8 -*-
"""只读扫描 ffxiv_dx11.exe 内存，定位渲染比例 float。绝不写内存。

用法:
  python scan_scale.py base      # 采集当前所有 0.3~1.0 的 float 作为基线
  python scan_scale.py compare   # 用户切档位后，对比找出变化的 float
"""
import ctypes, sys, json
import numpy as np

k32 = ctypes.windll.kernel32
k32.VirtualQueryEx.restype = ctypes.c_size_t
k32.ReadProcessMemory.restype = ctypes.c_int
PQI, PVM = 0x0400, 0x0010
MEM_COMMIT = 0x1000
READABLE = {0x02,0x04,0x08,0x10,0x20,0x40,0x80}

class MBI(ctypes.Structure):
    _fields_=[("Base",ctypes.c_void_p),("AllocBase",ctypes.c_void_p),("AllocProtect",wintypes.DWORD if False else ctypes.c_ulong),
              ("RegionSize",ctypes.c_size_t),("State",ctypes.c_ulong),("Protect",ctypes.c_ulong),("Type",ctypes.c_ulong)]

def find_pid():
    import subprocess
    out=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
    for line in out.splitlines():
        p=line.split('","')
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe":
            return int(p[1].strip('"'))
    return None

def regions(h):
    addr=0; m=MBI()
    while addr<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(h,ctypes.c_void_p(addr),ctypes.byref(m),ctypes.sizeof(m)): break
        base=int(m.Base or 0); rsize=int(m.RegionSize or 0)
        if base==0 and rsize==0: break
        if m.State==MEM_COMMIT and m.Protect in READABLE and rsize>0:
            yield base, rsize
        nxt=base+rsize
        if nxt<=addr: break
        addr=nxt

def read(h,base,size):
    buf=(ctypes.c_ubyte*size)(); got=ctypes.c_size_t(0)
    if not k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,size,ctypes.byref(got)): return None
    return bytes(buf[:got.value])

def snapshot(h):
    vals={}
    for base,size in regions(h):
        scan=min(size,128*1024*1024)
        data=read(h,base,scan)
        if not data: continue
        a=np.frombuffer(data,dtype=np.uint8)
        n=(len(a)//4)*4
        f=np.frombuffer(a[:n].tobytes(),dtype='<f4')
        mask=(f>=0.30)&(f<=1.0)&np.isfinite(f)
        idx=np.nonzero(mask)[0]
        for i in idx:
            vals[base+int(i)*4]=float(f[i])
    return vals

def main():
    mode=sys.argv[1] if len(sys.argv)>1 else "base"
    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(PQI|PVM,False,pid)
    if not h: print("OpenProcess失败"); return
    print(f"PID={pid} mode={mode}")
    vals=snapshot(h)
    print(f"候选float总数: {len(vals)}")
    if mode=="base":
        json.dump({str(k):v for k,v in vals.items()},open('scale_baseline.json','w'))
        print("基线已保存 scale_baseline.json")
    elif mode=="compare":
        try:
            base=json.load(open('scale_baseline.json'))
            base={int(k):v for k,v in base.items()}
        except Exception as e:
            print("读基线失败:",e); return
        changed=[]
        for addr,v0 in base.items():
            if addr in vals:
                d=vals[addr]-v0
                if abs(d)>0.02:
                    changed.append((addr,v0,vals[addr],d))
        changed.sort(key=lambda x:abs(x[3]),reverse=True)
        print(f"变化>0.02的float: {len(changed)}")
        for addr,v0,v1,d in changed[:60]:
            print(f"  0x{addr:X}  {v0:.4f} -> {v1:.4f}  (d={d:+.4f})")
    k32.CloseHandle(h)

if __name__=="__main__": main()
