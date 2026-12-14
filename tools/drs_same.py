# -*- coding: utf-8 -*-
"""同会话内连续采样，抓 DRS 动态系数。
只记录 0.45~0.98 之间的 float（排除固定 1.0/0.5 边界），
找值在多次采样中单调下降、且覆盖较大范围的地址 = DRS 系数。
"""
import ctypes, sys, json, time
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

def snap(h, lo, hi):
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
                arr=np.frombuffer(bytes(buf[:got.value]),dtype=np.uint8)
                n=(len(arr)//4)*4
                f=np.frombuffer(arr[:n].tobytes(),dtype='<f4')
                mask=(f>=lo)&(f<=hi)&np.isfinite(f)
                for i in np.nonzero(mask)[0]:
                    out[base+int(i)*4]=float(f[i])
        a=base+sz
        if a<=base: break
    return out

def main():
    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(PQI|PVM,False,pid)
    print(f"PID={pid}  等 15 秒让你操作，然后连续采样（只记 0.45~0.98）",flush=True)
    for i in range(15,0,-1):
        print(f"  倒计时 {i}s",flush=True); time.sleep(1)
    N=10
    samples=[]
    for k in range(N):
        s=snap(h,0.45,0.98)
        samples.append({str(a):v for a,v in s.items()})
        print(f"  样本{k+1}/{N}: {len(s)} 个候选",flush=True)
        if k<N-1: time.sleep(2.5)
    json.dump(samples,open('drs_same_session.json','w'))
    print("已保存 drs_same_session.json",flush=True)

    # 分析：找在多样本中存在且值变化明显、单调下降的
    hist={}
    for si,s in enumerate(samples):
        for a,v in s.items():
            hist.setdefault(a,{})[si]=v
    cands=[]
    for a,seq in hist.items():
        if len(seq)<N*0.7: continue
        vals=[seq[i] for i in sorted(seq.keys())]
        vmin,vmax=min(vals),max(vals)
        span=vmax-vmin
        if span<0.08: continue          # 变化太小
        drops=sum(1 for i in range(1,len(vals)) if vals[i]<=vals[i-1]+1e-6)
        if drops>=len(vals)-2:          # 基本单调不增
            cands.append((int(a),vals,span))
    cands.sort(key=lambda x:-x[2])
    print(f"\n=== 单调下降且变化>{0.08}: {len(cands)} ===",flush=True)
    for a,vals,span in cands[:30]:
        print(f"  0x{a:X} span={span:.3f}: "+" ".join(f"{v:.3f}" for v in vals),flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()