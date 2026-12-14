# -*- coding: utf-8 -*-
"""持续观察一组候选地址的值变化，找出真正的 DRS 系数（收敛0.5，稳定）。"""
import ctypes, sys, time, json, struct
k32=ctypes.windll.kernel32
k32.ReadProcessMemory.restype=ctypes.c_int
PVM=0x0010

def pid():
    import subprocess
    o=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
    for l in o.splitlines():
        p=l.split('","')
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe": return int(p[1].strip('"'))
    return None

def main():
    p=pid(); h=k32.OpenProcess(PVM,False,p)
    # 从 drs_ones.json 里挑出“成对、间隔0x28”的地址组 + 当前<0.6的
    drops=[]
    ones=json.load(open('drs_ones.json'))
    # 直接读当前值，挑 0.45~0.6 的（接近最终0.5）
    cand=[]
    for astr in ones:
        a=int(astr)
        buf=(ctypes.c_ubyte*4)();got=ctypes.c_size_t(0)
        if k32.ReadProcessMemory(h,ctypes.c_void_p(a),buf,4,ctypes.byref(got)) and got.value==4:
            v=struct.unpack('<f',bytes(buf))[0]
            if 0.45<=v<=0.62: cand.append(a)
    print(f"当前0.45~0.62的候选: {len(cand)}",flush=True)
    # 每1秒采一次，共6次，看谁稳定
    hist={a:[] for a in cand}
    for k in range(6):
        for a in cand:
            buf=(ctypes.c_ubyte*4)();got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(h,ctypes.c_void_p(a),buf,4,ctypes.byref(got)) and got.value==4:
                hist[a].append(struct.unpack('<f',bytes(buf))[0])
        print(f"样本{k+1}/6",flush=True)
        if k<5: time.sleep(1)
    # 找稳定收敛到0.5附近的（变化小 且 值≈0.5）
    stable=[]
    for a,vals in hist.items():
        if len(vals)<6: continue
        span=max(vals)-min(vals)
        avg=sum(vals)/len(vals)
        if span<0.02 and 0.48<=avg<=0.55:
            stable.append((a,vals))
    print(f"=== 稳定收敛≈0.5的地址: {len(stable)} ===",flush=True)
    for a,v in stable[:40]:
        print(f"  0x{a:X}: "+" ".join(f"{x:.4f}" for x in v),flush=True)
    k32.CloseHandle(h)

if __name__=="__main__":main()
