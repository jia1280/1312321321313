# -*- coding: utf-8 -*-
"""只读扫描：定位 DLSS 动态分辨率(DRS)的连续变化 scale。
特征：随移动/转视角从高处连续下降，最终收敛到 0.5 (=1280/2560)。
用法:
  python scan_drs.py start   # 静止状态开始，后台连续采样N次
  python scan_drs.py result  # 分析：找连续渐变且收敛0.5的float
"""
import ctypes, sys, json, time
import numpy as np

k32 = ctypes.windll.kernel32
k32.VirtualQueryEx.restype = ctypes.c_size_t
k32.ReadProcessMemory.restype = ctypes.c_int
PQI, PVM = 0x0400, 0x0010
MEM_COMMIT = 0x1000
READABLE = {0x02,0x04,0x08,0x10,0x20,0x40,0x80}

class MBI(ctypes.Structure):
    _fields_=[("Base",ctypes.c_void_p),("AllocBase",ctypes.c_void_p),("AllocProtect",ctypes.c_ulong),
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

def snapshot(h):
    """只取 0.45~1.01 之间、非精确边界的 float（DRS连续值候选）"""
    vals={}
    for base,size in regions(h):
        scan=min(size,128*1024*1024)
        buf=(ctypes.c_ubyte*scan)(); got=ctypes.c_size_t(0)
        if not k32.ReadProcessMemory(h,ctypes.c_void_p(base),buf,scan,ctypes.byref(got)): continue
        a=np.frombuffer(bytes(buf[:got.value]),dtype=np.uint8)
        n=(len(a)//4)*4
        f=np.frombuffer(a[:n].tobytes(),dtype='<f4')
        mask=(f>0.45)&(f<1.01)&np.isfinite(f)
        # 排除精确 0.5/1.0（画质bool/固定值），DRS 是连续值
        for i in np.nonzero(mask)[0]:
            v=float(f[i])
            vals[base+int(i)*4]=v
    return vals

def main():
    mode=sys.argv[1] if len(sys.argv)>1 else "start"
    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(PQI|PVM,False,pid)
    if not h: print("OpenProcess失败"); return
    print(f"PID={pid} mode={mode}",flush=True)

    if mode=="start":
        samples=[]
        N=24
        for k in range(N):
            s=snapshot(h)
            samples.append({str(a):v for a,v in s.items()})
            print(f"样本 {k+1}/{N}: {len(s)} 候选",flush=True)
            if k<N-1: time.sleep(2.5)
        json.dump(samples,open('drs_samples.json','w'))
        print("已保存 drs_samples.json（采样期间请从静止→移动→静止）",flush=True)

    elif mode=="result":
        samples=json.load(open('drs_samples.json'))
        # 找在多个样本中都存在、且值连续变化的地址
        # 用第一个样本做地址集合，过滤掉样本数不足的
        addr_values={}
        for si,s in enumerate(samples):
            for astr,v in s.items():
                addr_values.setdefault(astr,{})[si]=v
        results=[]
        for astr,seq in addr_values.items():
            if len(seq)<len(samples)*0.7: continue  # 必须大部分样本都在
            vals=[seq[i] for i in sorted(seq.keys())]
            lo,hi=min(vals),max(vals)
            span=hi-lo
            if span<0.05: continue  # 变化太小
            if span>0.55: continue  # 排除0/1跳变
            # 是否单调（连续变化）：统计方向一致性
            diffs=np.diff(vals)
            same=sum(1 for d in diffs if d<=-0.001)  # DRS下降为主
            if same>=len(diffs)*0.6 and lo<=0.55 and hi>=0.85:
                results.append((int(astr),vals))
        results.sort(key=lambda x:x[1][0]-x[1][-1],reverse=True)
        print(f"=== 连续下降且收敛0.5的候选: {len(results)} ===",flush=True)
        for addr,vals in results[:40]:
            print(f"  0x{addr:X}: " + " -> ".join(f"{v:.4f}" for v in vals),flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()
